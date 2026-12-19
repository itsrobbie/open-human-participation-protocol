import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:ohpp_client/core/theme/brand.dart';
import 'package:ohpp_client/shared/providers/auth_provider.dart';

class PhoneSetup extends ConsumerWidget {
  const PhoneSetup({super.key});

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final session = ref.watch(authProvider);
    final actions = ref.read(authProvider.notifier);
    final busy = session.state == AuthState.activating;
    final repair = session.state == AuthState.repair;
    final theme = Theme.of(context);
    final phone = theme.platform == TargetPlatform.iOS ? 'iPhone' : 'phone';
    final checking = session.state == AuthState.checking;
    final activationFailed = session.state == AuthState.activationFailed;
    final failed = activationFailed || session.state == AuthState.checkFailed;
    final reason = switch (session.state) {
      AuthState.revoked => 'Access for this $phone was revoked.',
      AuthState.changed =>
        'The signing key for this $phone is missing or has changed.',
      _ => null,
    };
    return Scaffold(
      body: SafeArea(
        child: Center(
          child: SingleChildScrollView(
            padding: const EdgeInsets.all(24),
            child: ConstrainedBox(
              constraints: const BoxConstraints(maxWidth: 460),
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  const Brand(),
                  const SizedBox(height: 24),
                  if (session.state == AuthState.signingOut) ...[
                    const Text('Signing out…'),
                    const LinearProgressIndicator(),
                  ] else if (session.state == AuthState.signOutFailed) ...[
                    Text(
                      'Couldn’t clear sign-in details from this $phone. Retry to finish signing out.',
                      style: theme.textTheme.headlineMedium,
                    ),
                    ElevatedButton(
                      key: const Key('ohpp.setup.retry-sign-out'),
                      onPressed: actions.logout,
                      child: const Text('Retry sign-out'),
                    ),
                  ] else ...[
                    Text(
                      'Signed in as ${session.email ?? ''} · $providerOrigin',
                    ),
                    const SizedBox(height: 12),
                    if (checking || failed) ...[
                      Text(
                        checking
                            ? 'Checking this $phone…'
                            : activationFailed
                            ? 'Setup didn’t finish. Check this $phone before trying again.'
                            : 'Couldn’t check this $phone. Check your connection and try again.',
                        style: theme.textTheme.headlineMedium,
                      ),
                      const SizedBox(height: 18),
                      if (checking)
                        const LinearProgressIndicator()
                      else
                        ElevatedButton(
                          key: const Key('ohpp.setup.retry-check'),
                          onPressed: actions.retryCheck,
                          child: const Text('Retry check'),
                        ),
                    ] else ...[
                      Semantics(
                        header: true,
                        liveRegion: true,
                        child: Text(
                          reason ??
                              (repair
                                  ? 'This $phone isn’t ready to answer.'
                                  : 'Add this $phone to answer here'),
                          style: theme.textTheme.headlineMedium,
                        ),
                      ),
                      const SizedBox(height: 18),
                      SurfaceCard(
                        child: Column(
                          crossAxisAlignment: CrossAxisAlignment.start,
                          children: [
                            Text(
                              'What changes on the web',
                              style: theme.textTheme.titleMedium,
                            ),
                            const SizedBox(height: 8),
                            const Text(
                              'While a phone with a signing key is linked to this account, you can manage it in your browser, but you can’t reply or assign questions on the web. Signing out here won’t remove a linked phone.',
                            ),
                            const SizedBox(height: 12),
                            const Text(
                              'Questions tied to another device still need that device. If you lost it, review Devices on the web and ask the service for a new question.',
                            ),
                          ],
                        ),
                      ),
                      const SizedBox(height: 18),
                      if (repair)
                        Padding(
                          padding: const EdgeInsets.only(bottom: 16),
                          child: Text(
                            'Check your connection and retry setup. If it still fails, sign out and sign in again or contact your provider. Check Devices on the web before assuming browser replies are available.',
                            style: TextStyle(color: theme.colorScheme.error),
                          ),
                        ),
                      ElevatedButton(
                        key: const Key('setup-activate'),
                        onPressed: busy ? null : actions.activate,
                        child: Text(
                          busy
                              ? 'Setting up…'
                              : repair
                              ? 'Retry setup'
                              : reason != null
                              ? 'Relink $phone'
                              : 'Add $phone',
                        ),
                      ),
                    ],
                    TextButton(
                      key: const Key('setup-cancel'),
                      onPressed: busy ? null : actions.logout,
                      child: Text(
                        repair || failed || checking
                            ? 'Sign out'
                            : 'Not now · Sign out',
                      ),
                    ),
                  ],
                ],
              ),
            ),
          ),
        ),
      ),
    );
  }
}
