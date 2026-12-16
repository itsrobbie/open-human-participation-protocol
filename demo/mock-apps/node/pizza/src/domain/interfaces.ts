import type { MenuItem, Order, Topping, OhppPizzaFlow } from './types.js';

export interface IMenuStore {
  getAll(): Promise<MenuItem[]>;
  getById(id: string): Promise<MenuItem | null>;
  getByCategory(category: string): Promise<MenuItem[]>;
  getToppings(): Promise<Topping[]>;
}

export interface IOrderStore {
  save(order: Order): Promise<void>;
  getById(id: string, userId: string): Promise<Order | null>;
  getByUserId(userId: string): Promise<Order[]>;
  getByParticipationRequestId(requestId: string): Promise<Order | null>;
  updateStatus(id: string, status: Order['status'], updatedAt: string): Promise<void>;
  /**
   * Atomically move an order from `expectedStatus` to `newStatus`, writing
   * the participation outcome in the same update. Returns the updated order,
   * or null if the order is not currently in `expectedStatus` (another
   * transition won) — the caller re-reads to return the winning state.
   */
  transitionIfStatus(
    id: string,
    userId: string,
    expectedStatus: Order['status'],
    newStatus: Order['status'],
    participationStatus: Order['participationStatus'],
    updatedAt: string,
    resolutionMethod?: string,
  ): Promise<Order | null>;
}

export interface IOhppPizzaFlowStore {
  save(flow: OhppPizzaFlow): Promise<void>;
  /**
   * Atomically complete the flow and insert its single confirmed order.
   * Guarded on owner + in_progress + current active request. Returns false
   * if that request is no longer active for the flow.
   */
  completeWithOrder(flow: OhppPizzaFlow, order: Order): Promise<boolean>;
  getById(id: string, userId: string): Promise<OhppPizzaFlow | null>;
  getActiveByUserId(userId: string): Promise<OhppPizzaFlow | null>;
  getByTransactionId(transactionId: string): Promise<OhppPizzaFlow | null>;
  /** All in_progress flows across all users, for the background sequencer. */
  getAllActive(): Promise<OhppPizzaFlow[]>;
}

export interface IClock {
  now(): Date;
  isoNow(): string;
}
