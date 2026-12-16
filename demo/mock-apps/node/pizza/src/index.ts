// Telemetry must be imported and started first so auto-instrumentation can
// patch express/pg/http before they are loaded below.
import { startTelemetry } from './telemetry.js';
startTelemetry();

import express from 'express';
import pg from 'pg';
import { createServer } from 'node:https';
import { readFileSync } from 'node:fs';
import { InvalidRegistration } from './infrastructure/postgres-registration-store.js';
import { clientFactory, resolverOrigins } from './infrastructure/provider.js';
import { checkoutServices } from './infrastructure/checkout.js';
import { ChallengeGenerator } from '@ohpp/sdk';
import { ohppCallbackMiddleware, ohppAppMetadataMiddleware } from '@ohpp/sdk/express';
import {
  SystemClock,
  PostgresMenuStore,
  PostgresOrderStore,
  PostgresFlowStore,
  PostgresRegistrationStore,
  bootstrapDatabase,
  authMiddleware,
  type AuthConfig,
} from './infrastructure/index.js';
import { OrderService, FlowSequencer } from './services/index.js';
import { createApiRoutes } from './presentation/index.js';

const PORT = parseInt(process.env.PORT ?? '5030', 10);
const APP_ID = process.env.PIZZA_APP_ID ?? 'pizza.demo.test';
const APP_NAME = 'Slice & Dice Pizza';
const BASE_URL = process.env.PIZZA_BASE_URL ?? `http://localhost:${PORT}`;
const origins = resolverOrigins(
  process.env.PIZZA_RESOLVER_ORIGINS ?? process.env.PIZZA_RESOLVER_URL ?? 'https://resolver:8443',
);
const CALLBACK_PATH = '/ohpp/callback';

const authConfig: AuthConfig = {
  authority: process.env.AUTH_KEYCLOAK_AUTHORITY ?? 'http://keycloak:8080/realms/ohpp-pizza',
  audience: process.env.AUTH_KEYCLOAK_AUDIENCE ?? 'ohpp-pizza-app',
  publicAuthority: process.env.AUTH_PUBLIC_AUTHORITY ?? 'http://localhost:8080/realms/ohpp-pizza',
};

const dbConnectionString =
  process.env.WORLD_DATABASE_CONNECTION_STRING ??
  'postgresql://pizza_app:ohpp_pizza_demo_password@postgres:5432/ohpp';

async function main() {
  // Database
  const pool = new pg.Pool({ connectionString: dbConnectionString });

  if (process.env.WORLD_DATABASE_RUN_BOOTSTRAP !== 'false') {
    await bootstrapDatabase(pool);
  }

  // Infrastructure
  const clock = new SystemClock();
  const menuStore = new PostgresMenuStore(pool);
  const orderStore = new PostgresOrderStore(pool);
  const flowStore = new PostgresFlowStore(pool);
  const registrationStore = new PostgresRegistrationStore(pool, origins);
  const options = {
    appId: APP_ID, appName: APP_NAME, baseUrl: BASE_URL, callbackPath: CALLBACK_PATH,
    resolverUrl: [...origins][0], credentialStore: registrationStore,
  };
  const challengeGenerator = new ChallengeGenerator({ appId: APP_ID });
  const orderService = new OrderService(orderStore, clock);
  const { standardOrderService, flowController } = checkoutServices(pool, clock, clientFactory(options, origins));

  // Background sequencer: keeps multi-step OHPP flows advancing device-to-device
  // without the user parked on the ordering screen (the protocol has no
  // resolver->requester push, so the requester must poll-and-advance). Interval
  // configurable via PIZZA_FLOW_SEQUENCER_INTERVAL_MS.
  const flowSequencer = new FlowSequencer(flowStore, flowController, {
    intervalMs: parseInt(process.env.PIZZA_FLOW_SEQUENCER_INTERVAL_MS ?? '3000', 10),
  });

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

  // OHPP protocol endpoints (no auth required)
  app.use(ohppAppMetadataMiddleware(options));
  const callback = ohppCallbackMiddleware(options);
  app.use((req, res, next) => {
    callback(req, res, next).catch(err => {
      res.status(err instanceof InvalidRegistration ? 400 : 500).json({ error: 'Registration failed' });
    });
  });

  // Protected API routes
  const apiRouter = createApiRoutes({
    menuStore,
    orderService,
    standardOrderService,
    flowController,
    registrationStore,
    challengeGenerator,
  });
  app.use('/api', authMiddleware(authConfig), apiRouter);

  // Static files (React frontend) - served after API routes
  app.use(express.static('public'));
  app.get('*', (_req, res) => {
    res.sendFile('index.html', { root: 'public' });
  });

  const { OHPP_TLS_CERT_PATH: cert, OHPP_TLS_KEY_PATH: key } = process.env;
  if (cert !== undefined || key !== undefined) {
    if (!cert || !key) throw new Error('Both OHPP TLS certificate and key paths are required');
    createServer({ cert: readFileSync(cert), key: readFileSync(key) }, app).listen(8443);
  }

  app.listen(PORT, () => {
    console.log(`${APP_NAME} running on port ${PORT}`);
    console.log(`  App ID: ${APP_ID}`);
    console.log(`  Resolvers: ${[...origins].join(', ')}`);
    // Start advancing in-progress OHPP flows in the background.
    flowSequencer.start();
    console.log('  Flow sequencer: started');
  });
}

main().catch((err) => {
  console.error('Failed to start Pizza app:', err);
  process.exit(1);
});
