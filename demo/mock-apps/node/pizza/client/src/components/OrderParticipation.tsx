import type { Order } from '../../../src/domain/types.ts';

type Participation = Pick<Order, 'id' | 'participationRequestId' | 'resolverBaseUrl' | 'resolutionMethod'>;

export function OrderParticipation({ order }: { order: Participation }) {
  const provider = order.resolverBaseUrl ?? (order.participationRequestId ? 'Provider not recorded' : 'Ordered without OHPP');
  return (
    <p className="break-all text-sm text-stone-500 dark:text-stone-400" data-testid={`ohpp.pizza.provider.${order.id}`}>
      {provider}{order.resolutionMethod && ` · ${order.resolutionMethod}`}
    </p>
  );
}
