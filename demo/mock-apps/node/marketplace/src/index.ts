// Telemetry must be imported and started first so auto-instrumentation can
// patch express/pg/http before they are loaded below.
import { startTelemetry } from './telemetry.js';
startTelemetry();

import express from 'express';
import { readFileSync } from 'node:fs';
import { createServer } from 'node:https';
import pg from 'pg';
import { CallbackHandler, ChallengeGenerator } from '@ohpp/sdk';
import { ohppAppMetadataMiddleware } from '@ohpp/sdk/express';
import {
  SystemClock,
  PostgresProductStore,
  PostgresPurchaseStore,
  PostgresRefundStore,
  PostgresRegistrationStore,
  bootstrapDatabase,
  authMiddleware,
  type AuthConfig,
} from './infrastructure/index.js';
import { PurchaseService, ProductService, RefundService } from './services/index.js';
import { configuredOrigins, transaction } from './infrastructure/postgres-registration-store.js';
import { providerClient } from './infrastructure/provider-client.js';
import { createApiRoutes } from './presentation/index.js';

const PORT = parseInt(process.env.PORT ?? '5040', 10);
const APP_ID = process.env.MARKETPLACE_APP_ID ?? 'marketplace.demo.test';
const APP_NAME = 'NeonMarket';
const BASE_URL = process.env.MARKETPLACE_BASE_URL ?? `http://localhost:${PORT}`;
const RESOLVER_URL = process.env.MARKETPLACE_RESOLVER_URL ?? 'http://resolver:8080';
const CALLBACK_PATH = '/ohpp/callback';

const authConfig: AuthConfig = {
  authority: process.env.AUTH_KEYCLOAK_AUTHORITY ?? 'http://keycloak:8080/realms/ohpp-marketplace',
  audience: process.env.AUTH_KEYCLOAK_AUDIENCE ?? 'ohpp-marketplace-app',
  publicAuthority: process.env.AUTH_PUBLIC_AUTHORITY ?? 'http://localhost:8080/realms/ohpp-marketplace',
};

const dbConnectionString =
  process.env.WORLD_DATABASE_CONNECTION_STRING ??
  'postgresql://marketplace_app:ohpp_marketplace_demo_password@postgres:5432/ohpp';

async function main() {
  // Database
  const pool = new pg.Pool({ connectionString: dbConnectionString });

  if (process.env.WORLD_DATABASE_RUN_BOOTSTRAP !== 'false') {
    await bootstrapDatabase(pool);
  }

  const origins = configuredOrigins(process.env.MARKETPLACE_RESOLVER_ORIGINS, RESOLVER_URL);
  const legacy = process.env.MARKETPLACE_RESOLVER_ORIGINS === undefined;
  const clock = new SystemClock();
  const challengeGenerator = new ChallengeGenerator({ appId: APP_ID });
  const requester = { appId: APP_ID, appName: APP_NAME, baseUrl: BASE_URL, callbackPath: CALLBACK_PATH };

  // Express app
  const app = express();
  app.use(express.json());

  // Health
  app.get('/health', (_req, res) => {
    res.json({ status: 'healthy', app: APP_NAME });
  });

  // Auth config (for frontend)
  app.get('/.well-known/ohpp/auth-config', (_req, res) => {
    res.json({ authority: authConfig.publicAuthority, clientId: authConfig.audience });
  });

  app.use(ohppAppMetadataMiddleware({
    ...requester, resolverUrl: origins[0], credentialStore: new PostgresRegistrationStore(pool, origins),
  }));
  app.post(CALLBACK_PATH, async (req, res) => {
    try {
      const accepted = await transaction(pool, null, db => {
        const store = new PostgresRegistrationStore(db, origins, undefined, legacy);
        return new CallbackHandler(store).handleCallback(JSON.stringify(req.body));
      });
      if (!accepted) throw new Error('Invalid registration');
      res.json({ status: 'ok' });
    } catch {
      res.status(400).json({ error: 'Registration did not match an active challenge' });
    }
  });

  const apiRouter = createApiRoutes((buyer, run) => transaction(pool, buyer, async db => {
    const registrationStore = new PostgresRegistrationStore(db, origins, buyer);
    const link = await registrationStore.getForAppUser(buyer);
    const client = providerClient(requester, registrationStore, link);
    const forwardTo = link && link.resolverBaseUrl === origins[1] ? origins[0] : undefined;
    const products = new PostgresProductStore(db);
    const purchases = new PostgresPurchaseStore(db);
    return run({
      productService: new ProductService(products),
      purchaseService: new PurchaseService(purchases, products, client, registrationStore, clock, forwardTo),
      refundService: new RefundService(new PostgresRefundStore(db), purchases, client, registrationStore, clock),
      registrationStore,
      challengeGenerator,
    });
  }));
  app.use('/api', authMiddleware(authConfig), apiRouter);

  // Static files (React frontend) - served after API routes
  app.use(express.static('public'));
  app.get('*', (_req, res) => {
    res.sendFile('index.html', { root: 'public' });
  });

  const { OHPP_TLS_CERT_PATH: cert, OHPP_TLS_KEY_PATH: key } = process.env;
  if (cert || key) {
    if (!cert || !key) throw new Error('Both OHPP TLS paths are required');
    createServer({ cert: readFileSync(cert), key: readFileSync(key) }, app).listen(8443);
  }

  app.listen(PORT, () => {
    console.log(`${APP_NAME} running on port ${PORT}`);
    console.log(`  App ID: ${APP_ID}`);
    console.log(`  Resolvers: ${origins.join(', ')}`);
  });
}

main().catch((err) => {
  console.error('Failed to start Marketplace app:', err);
  process.exit(1);
});
