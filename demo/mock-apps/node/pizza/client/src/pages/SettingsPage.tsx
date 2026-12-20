import { renderSVG } from 'uqr';
import { useEffect } from 'react';
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query';
import { toast } from 'sonner';
import { Shield, ShieldCheck, Unlink } from 'lucide-react';
import { api } from '../lib/api.ts';
import type { OhppStatus } from '../../../src/domain/types.ts';

interface ChallengeResponse { uri: string; challengeId: string; expiresAt: string }

export function SettingsPage() {
  const queryClient = useQueryClient();

  const { data: ohppStatus, isLoading } = useQuery({
    queryKey: ['ohpp-status'],
    queryFn: () => api.get<OhppStatus>('/api/ohpp/status'),
    refetchInterval: 5000,
  });

  const generateChallenge = useMutation({
    onError: (error: Error) => toast.error(error.message),
    mutationFn: () => api.post<ChallengeResponse>('/api/ohpp/generate-challenge'),
  });

  const disconnect = useMutation({
    mutationFn: () => api.delete<OhppStatus>('/api/ohpp/disconnect'),
    onError: (error: Error) => toast.error(error.message),
    onSuccess: () => {
      generateChallenge.reset();
      queryClient.invalidateQueries({ queryKey: ['ohpp-status'] });
      toast.success('OHPP disconnected');
    },
  });

  const isConnected = ohppStatus?.connected ?? false;
  const { data: invitation, reset } = generateChallenge;
  const expiresAt = Date.parse(invitation?.expiresAt ?? '');
  const challenge = expiresAt > Date.now() ? invitation : undefined;

  useEffect(() => {
    if (!invitation) return;
    if (isConnected || !(expiresAt > Date.now())) {
      reset();
      return;
    }
    const timer = window.setTimeout(reset, expiresAt - Date.now());
    return () => window.clearTimeout(timer);
  }, [invitation, expiresAt, isConnected, reset]);

  if (isLoading) return <div className="animate-pulse h-40 bg-stone-100 dark:bg-stone-800 rounded-lg" />;

  return (
    <div className="max-w-lg">
      <h1 className="text-2xl font-bold mb-6" data-testid="ohpp.pizza.settings.heading">Settings</h1>

      <div className="bg-white dark:bg-stone-800 border border-stone-200 dark:border-stone-700 rounded-xl p-6">
        <div className="flex items-center gap-3 mb-4">
          {isConnected ? (
            <ShieldCheck size={24} className="text-green-600" />
          ) : (
            <Shield size={24} className="text-stone-400" />
          )}
          <div>
            <h2 className="font-semibold">OHPP Connection</h2>
            <p className="text-sm text-stone-500 dark:text-stone-400">
              {isConnected ? <span data-testid="ohpp.pizza.settings.origin">{ohppStatus?.resolverBaseUrl}</span> : 'Not connected'}
            </p>
          </div>
          <span
            className={`ml-auto text-xs font-medium px-2 py-1 rounded ${
              isConnected ? 'bg-green-100 dark:bg-green-900/30 text-green-700 dark:text-green-300' : 'bg-stone-100 dark:bg-stone-700 text-stone-500'
            }`}
            data-testid="ohpp-connection-status"
          >
            {isConnected ? 'Connected' : 'Disconnected'}
          </span>
        </div>

        {!isConnected ? (
          <div>
            <p className="text-sm text-stone-600 dark:text-stone-400 mb-4">
              Use the link with your chosen provider to require direct confirmation for standard orders.
            </p>

            {!challenge ? (
              <button
                onClick={() => generateChallenge.mutate()}
                disabled={generateChallenge.isPending}
                className="bg-red-600 hover:bg-red-700 text-white font-medium py-2.5 px-5 rounded-lg transition-colors"
                data-testid="connect-ohpp-button"
              >
                {generateChallenge.isPending ? 'Generating...' : 'Connect OHPP'}
              </button>
            ) : (
              <div className="space-y-3" data-testid="challenge-display">
                <p className="text-sm text-stone-600 dark:text-stone-400">
                  Scan with your OHPP app or paste the private link below. Check that the service is pizza.demo.test before connecting.
                </p>
                <img
                  data-testid="challenge-qr"
                  className="mx-auto mb-3 w-72 max-w-full"
                  alt="Scan this code with your OHPP app to connect"
                  src={'data:image/svg+xml,' + encodeURIComponent(renderSVG(challenge.uri, { border: 4, ecc: 'M' }))}
                />
                <button
                  type="button"
                  className="rounded-lg bg-red-600 px-4 py-3 font-medium text-white hover:bg-red-700"
                  data-testid="ohpp.pizza.settings.copy-link"
                  onClick={async () => {
                    try {
                      await navigator.clipboard.writeText(challenge.uri);
                      toast.success('Connection link copied');
                    } catch {
                      toast.error('Select the link below and copy it manually.');
                    }
                  }}
                >
                  Copy connection link
                </button>
                <div className="bg-stone-50 dark:bg-stone-900 border border-stone-200 dark:border-stone-700 rounded-lg p-3">
                  <code className="text-xs break-all" data-testid="challenge-uri">
                    {challenge.uri}
                  </code>
                </div>
                <button
                  type="button"
                  onClick={() => generateChallenge.mutate()}
                  data-testid="ohpp.pizza.settings.new-link"
                  className="text-sm font-medium text-red-600"
                >
                  Replace this link
                </button>
                <p className="text-xs text-stone-400">
                  Expires: {new Date(challenge.expiresAt).toLocaleTimeString()}
                </p>
                <div className="flex items-center gap-2 text-sm text-amber-600 dark:text-amber-400">
                  <div className="w-2 h-2 bg-amber-500 rounded-full animate-pulse" />
                  Waiting for connection...
                </div>
              </div>
            )}

            <div className="mt-6 pt-4 border-t border-stone-200 dark:border-stone-700">
              <h3 className="font-medium text-sm mb-2">How it works</h3>
              <ol className="text-sm text-stone-500 dark:text-stone-400 space-y-1 list-decimal list-inside">
                <li>Choose Connect OHPP to get a private link</li>
                <li>Scan the code or paste the link in your chosen OHPP app</li>
                <li>Review the service and decide whether to connect</li>
                <li>Check the connected provider here before ordering</li>
              </ol>
            </div>
          </div>
        ) : (
          <div>
            <p className="text-sm text-stone-600 dark:text-stone-400 mb-4">
              Standard orders require a direct confirmation. To switch providers, finish or cancel pending orders, disconnect and create a new link. Your order history stays here.
            </p>
            <button
              onClick={() => disconnect.mutate()}
              disabled={disconnect.isPending}
              className="flex items-center gap-2 text-red-600 hover:text-red-700 text-sm font-medium"
              data-testid="disconnect-ohpp-button"
            >
              <Unlink size={16} />
              {disconnect.isPending ? 'Disconnecting...' : 'Disconnect OHPP'}
            </button>
          </div>
        )}
      </div>
    </div>
  );
}
