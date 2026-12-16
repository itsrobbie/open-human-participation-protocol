import type { Pool, PoolClient } from 'pg';
import type { IClock } from '../domain/interfaces.js';
import { OrderService, StandardOrderService, OhppPizzaFlowController } from '../services/index.js';
import type { RoutesDeps } from '../presentation/routes.js';
import { withAccount } from './account.js';
import { accountLinks } from './postgres-registration-store.js';
import { PostgresOrderStore } from './postgres-order-store.js';
import { PostgresFlowStore } from './postgres-flow-store.js';
import type { ClientFor } from './provider.js';

// Both HTTP handlers and the background sequencer enter through these
// account-scoped operations. All stores share the lock's database connection.
export function checkoutServices(pool: Pool, clock: IClock, clientFor: ClientFor):
  Pick<RoutesDeps, 'standardOrderService' | 'flowController'> {
  function standard(db: PoolClient) {
    const orders = new OrderService(new PostgresOrderStore(db), clock);
    return new StandardOrderService(orders, clientFor, accountLinks(db));
  }

  function flow(db: PoolClient) {
    return new OhppPizzaFlowController(
      new PostgresFlowStore(db), new PostgresOrderStore(db), clientFor, accountLinks(db), clock,
    );
  }

  return {
    standardOrderService: {
      checkout: params => withAccount(pool, params.userId, db => standard(db).checkout(params)),
      resolveOrder: (id, user) => withAccount(pool, user, db => standard(db).resolveOrder(id, user)),
      cancel: (id, user) => withAccount(pool, user, db => standard(db).cancel(id, user)),
      reconcilePendingOhppOrders: user => withAccount(pool, user, db => standard(db).reconcilePendingOhppOrders(user)),
    },
    flowController: {
      startFlow: user => withAccount(pool, user, db => flow(db).startFlow(user)),
      advanceFlow: (id, user) => withAccount(pool, user, db => flow(db).advanceFlow(id, user)),
      cancelFlow: (id, user) => withAccount(pool, user, db => flow(db).cancelFlow(id, user)),
      getFlowStatus: (user, id) => withAccount(pool, user, db => flow(db).getFlowStatus(user, id)),
    },
  };
}
