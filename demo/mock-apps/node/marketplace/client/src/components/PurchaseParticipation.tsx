import { useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { toast } from 'sonner';
import { api } from '../lib/api.ts';
import type { Purchase } from '../../../src/domain/types.ts';

export function PurchaseParticipation({ purchase }: { purchase: Purchase & { verificationPending?: boolean } }) {
  const { id, evidence } = purchase;
  const [receipt, setReceipt] = useState('');
  const queryClient = useQueryClient();
  const endpoint = `/api/purchases/${id}`;
  const pending = purchase.status === 'pending_confirmation';
  const change = useMutation({
    mutationFn: async (action: 'grant' | 'withdraw' | 'cancel') => {
      if (action === 'cancel') return api.post<Purchase>(endpoint + '/cancel');
      if (action === 'withdraw') {
        return api.delete<Purchase>(endpoint + '/grant?child=' + encodeURIComponent(evidence!.grant!.requestId));
      }
      let parsed: unknown;
      try {
        parsed = JSON.parse(receipt);
      } catch {
        throw new Error('Paste the JSON receipt from your provider.');
      }
      return api.post<Purchase>(endpoint + '/grant', { parent: evidence?.requestId, receipt: parsed });
    },
    onSuccess: async updated => {
      setReceipt('');
      await queryClient.cancelQueries({ queryKey: ['purchase', id] });
      queryClient.setQueryData(['purchase', id], updated);
      queryClient.invalidateQueries({ queryKey: ['purchases'] });
    },
    onError: (error: Error) => toast.error(error.message),
  });

  if (!evidence) return null;
  const { grant, forwardTo, withdrawn } = evidence;
  return (
    <section className="mb-6 rounded-xl border border-slate-200 dark:border-slate-700 p-5 text-sm space-y-2 break-words"
      data-testid="ohpp.marketplace.purchase.participation">
      <h2 className="font-semibold">Purchase participation</h2>
      <p>Provider <strong>{evidence.resolverBaseUrl}</strong></p>
      <p>Request <code>{evidence.requestId}</code></p>
      {evidence.resolutionMethod && <p>Reported method <strong>{evidence.resolutionMethod}</strong></p>}
      {evidence.autoApproveRule && <p>Rule {evidence.autoApproveRule}</p>}
      {evidence.delegatedTo && <p>Delegate {evidence.delegatedTo}</p>}
      {evidence.signerKeyId && <p>Signing key ID <code>{evidence.signerKeyId}</code></p>}
      {grant && <p>Forwarding receipt for {grant.delegatedTo} at {grant.resolverUrl}, child <code>{grant.requestId}</code></p>}
      {pending && purchase.verificationPending && <p role="status">Waiting for a verifiable answer. Check your provider and any forwarding receipt.</p>}
      {pending && forwardTo && (
        <div className="space-y-3 border-t pt-3 dark:border-slate-700">
          <h3 className="font-semibold">Forward to {forwardTo}</h3>
          {grant ? (
            <>
              <p>Only this delegate’s forwarded answer can complete the purchase. Withdraw here first, then withdraw at your provider.</p>
              <button data-testid="ohpp.marketplace.grant.withdraw" className="font-medium underline"
                disabled={change.isPending} onClick={() => change.mutate('withdraw')}>Withdraw forwarding</button>
            </>
          ) : (
            <>
              {!!withdrawn?.length && <p role="status">Forwarding withdrawn here. Withdraw at your provider too. This purchase needs a fresh grant or cancellation.</p>}
              <p>Forward this request at your provider. Before the delegate answers, paste the receipt for this request here.</p>
              <label className="block">Grant receipt (JSON)
                <textarea data-testid="ohpp.marketplace.grant.receipt" value={receipt} onChange={event => setReceipt(event.target.value)}
                  className="block mt-2 w-full rounded-lg p-3 border bg-transparent font-mono" rows={3} />
              </label>
              <button data-testid="ohpp.marketplace.grant.apply" disabled={change.isPending || !receipt.trim()}
                className="rounded-lg bg-cyan-700 px-4 py-2 font-medium text-white disabled:opacity-50"
                onClick={() => change.mutate('grant')}>{withdrawn?.length ? 'Apply fresh grant' : 'Apply grant'}</button>
            </>
          )}
        </div>
      )}
      {pending && <button data-testid="ohpp.marketplace.purchase.cancel" className="block pt-2 text-red-600 font-medium"
        onClick={() => change.mutate('cancel')} disabled={change.isPending}>Cancel purchase</button>}
    </section>
  );
}
