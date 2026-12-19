import 'package:flutter/foundation.dart';
import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:ohpp_client/shared/providers/apps_provider.dart';

import 'connection_dialog.dart';
import 'qr_scanner_screen.dart';

class AppsScreen extends ConsumerStatefulWidget {
  const AppsScreen({super.key, this.testScanValue});

  final String? Function()? testScanValue;

  @override
  ConsumerState<AppsScreen> createState() => _AppsScreenState();
}

class _AppsScreenState extends ConsumerState<AppsScreen> {
  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (mounted) _refresh();
    });
  }

  Future<void> _refresh() => ref.read(appsProvider.notifier).fetchApps();

  @override
  Widget build(BuildContext context) {
    final state = ref.watch(appsProvider);
    final theme = Theme.of(context);
    return Scaffold(
      appBar: AppBar(
        title: const Text('Connected services'),
        actions: [
          IconButton(
            key: const Key('apps-refresh'),
            tooltip: 'Refresh services',
            icon: const Icon(Icons.refresh),
            onPressed: state.isLoading ? null : _refresh,
          ),
        ],
      ),
      floatingActionButton: FloatingActionButton.extended(
        key: const Key('apps-fab'),
        onPressed: _connect,
        icon: const Icon(Icons.add),
        label: const Text('Connect'),
      ),
      body: RefreshIndicator(
        onRefresh: _refresh,
        child: ListView(
          key: const Key('apps-list'),
          physics: const AlwaysScrollableScrollPhysics(),
          padding: const EdgeInsets.fromLTRB(16, 12, 16, 100),
          children: [
            if (state.isLoading) const LinearProgressIndicator(),
            if (state.error != null)
              Card(
                child: Padding(
                  padding: const EdgeInsets.all(16),
                  child: Column(
                    children: [
                      const Text(
                        'Couldn’t confirm your connections. Refresh before trying again.',
                      ),
                      TextButton(
                        onPressed: _refresh,
                        child: const Text('Retry'),
                      ),
                    ],
                  ),
                ),
              ),
            if (!state.isLoading && state.error == null && state.apps.isEmpty)
              Padding(
                key: const Key('apps-empty'),
                padding: const EdgeInsets.fromLTRB(16, 72, 16, 16),
                child: Column(
                  children: [
                    Icon(
                      Icons.link_rounded,
                      size: 56,
                      color: theme.colorScheme.primary,
                    ),
                    const SizedBox(height: 20),
                    Text(
                      'No services connected',
                      style: theme.textTheme.titleLarge,
                      textAlign: TextAlign.center,
                    ),
                    const SizedBox(height: 8),
                    Text(
                      _canScan
                          ? 'Choose Connect to scan a QR code or paste a link. Check the service’s domain before you let it send questions.'
                          : 'Choose Connect to paste a link from a service. Check its domain before you let it send questions.',
                      textAlign: TextAlign.center,
                    ),
                  ],
                ),
              ),
            for (final (index, app) in state.apps.indexed)
              Card(
                key: Key('app-card-$index'),
                child: ListTile(
                  contentPadding: const EdgeInsets.symmetric(
                    horizontal: 16,
                    vertical: 6,
                  ),
                  leading: const Icon(Icons.language),
                  title: Text(app['appName'] ?? app['appId']),
                  subtitle:
                      app['appName'] == null || app['appName'] == app['appId']
                          ? null
                          : Text(app['appId']),
                  trailing: const Icon(Icons.chevron_right),
                  onTap: () => _detail(app),
                ),
              ),
          ],
        ),
      ),
    );
  }

  bool get _canScan =>
      !kIsWeb &&
      (defaultTargetPlatform == TargetPlatform.iOS ||
          defaultTargetPlatform == TargetPlatform.android);

  Future<void> _connect() async {
    final scan = await showModalBottomSheet<bool>(
      context: context,
      isScrollControlled: true,
      useSafeArea: true,
      builder:
          (ctx) => SingleChildScrollView(
            padding: const EdgeInsets.fromLTRB(16, 20, 16, 32),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Text(
                  'Connect a service',
                  style: Theme.of(ctx).textTheme.titleLarge,
                ),
                const SizedBox(height: 12),
                if (_canScan)
                  ListTile(
                    key: const Key('connect-option-qr'),
                    leading: const Icon(Icons.qr_code_scanner),
                    title: const Text('Scan QR code'),
                    subtitle: const Text(
                      'Use your camera to scan a code from the service.',
                    ),
                    onTap: () => Navigator.pop(ctx, true),
                  ),
                ListTile(
                  key: const Key('connect-option-paste'),
                  leading: const Icon(Icons.content_paste),
                  title: const Text('Paste link'),
                  subtitle: const Text(
                    'Copy the OHPP link from your service on this phone.',
                  ),
                  onTap: () => Navigator.pop(ctx, false),
                ),
              ],
            ),
          ),
    );
    if (!mounted || scan == null) return;
    String? link;
    if (scan) {
      // Only a tap can open the camera. There is no deep-linkable scan route.
      final simulated = widget.testScanValue?.call();
      final result = await Navigator.of(
        context,
        rootNavigator: true,
      ).push<ScanResult>(
        MaterialPageRoute(
          builder:
              (_) =>
                  simulated == null
                      ? const QrScannerScreen()
                      : QrScannerScreen.simulated(simulated),
        ),
      );
      if (!mounted || result == null) return;
      link = result.link;
    }
    await reviewConnection(context, initialLink: link);
  }

  Future<void> _detail(Map<String, dynamic> app) async {
    final domain = app['appId'] as String;
    final registration = app['id'] as String? ?? domain;
    final date = DateTime.tryParse(app['registeredAt'] ?? '')?.toLocal();
    bool saving = false;
    final disconnect = await showModalBottomSheet<bool>(
      context: context,
      isScrollControlled: true,
      useSafeArea: true,
      builder:
          (ctx) => StatefulBuilder(
            builder:
                (ctx, update) => Consumer(
                  builder: (ctx, ref, _) {
                    final current =
                        ref
                            .watch(appsProvider)
                            .apps
                            .where(
                              (a) => (a['id'] ?? a['appId']) == registration,
                            )
                            .firstOrNull;
                    return SingleChildScrollView(
                      key: const Key('app-detail-sheet'),
                      padding: const EdgeInsets.all(24),
                      child: Column(
                        crossAxisAlignment: CrossAxisAlignment.stretch,
                        children: [
                          Text(
                            app['appName'] ?? domain,
                            style: Theme.of(ctx).textTheme.titleLarge,
                          ),
                          if (app['appName'] != domain) Text(domain),
                          if (date != null)
                            Text(
                              'Connected ${MaterialLocalizations.of(ctx).formatMediumDate(date)}',
                            ),
                          const Divider(height: 32),
                          Row(
                            children: [
                              Expanded(
                                child: Text(
                                  current?['pushEnabled'] == null
                                      ? 'Push notifications (default shown, saved setting unavailable)'
                                      : 'Push notifications',
                                ),
                              ),
                              Semantics(
                                label: 'Push notifications',
                                child: Switch(
                                  key: const Key('app-notification-toggle'),

                                  value: current?['pushEnabled'] ?? true,
                                  onChanged:
                                      saving || current == null
                                          ? null
                                          : (enabled) async {
                                            update(() => saving = true);
                                            final ok = await ref
                                                .read(appsProvider.notifier)
                                                .setNotificationPreference(
                                                  domain,
                                                  enabled,
                                                );
                                            if (ctx.mounted) {
                                              update(() => saving = false);
                                            }
                                            if (!ok && mounted) {
                                              _error(
                                                'Couldn’t save your notification preference.',
                                              );
                                            }
                                          },
                                ),
                              ),
                            ],
                          ),
                          const SizedBox(height: 16),
                          OutlinedButton.icon(
                            key: const Key('app-revoke-button'),
                            icon: const Icon(Icons.link_off),
                            style: OutlinedButton.styleFrom(
                              foregroundColor: Theme.of(ctx).colorScheme.error,
                            ),
                            onPressed:
                                current == null || saving
                                    ? null
                                    : () => Navigator.pop(ctx, true),
                            label: const Text('Disconnect'),
                          ),
                        ],
                      ),
                    );
                  },
                ),
          ),
    );
    if (!mounted || disconnect != true) return;
    final confirmed = await showDialog<bool>(
      context: context,
      builder:
          (ctx) => AlertDialog(
            key: const Key('revoke-confirm-dialog'),
            scrollable: true,
            title: Text('Disconnect $domain?'),
            content: const Text(
              'This stops new questions and cancels outstanding questions from this service. It won’t erase answers already shared. Review saved choices before reconnecting.',
            ),
            actions: [
              TextButton(
                onPressed: () => Navigator.pop(ctx),
                child: const Text('Cancel'),
              ),
              FilledButton(
                key: const Key('revoke-confirm-yes'),
                onPressed: () => Navigator.pop(ctx, true),
                child: const Text('Disconnect'),
              ),
            ],
          ),
    );
    if (!mounted || confirmed != true) return;
    final ok = await ref.read(appsProvider.notifier).revokeApp(registration);
    if (!ok && mounted) {
      _error('Couldn’t disconnect $domain. Refresh and try again.');
    }
  }

  void _error(String message) {
    ScaffoldMessenger.of(
      context,
    ).showSnackBar(SnackBar(content: Text(message)));
  }
}
