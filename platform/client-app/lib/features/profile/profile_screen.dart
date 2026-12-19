import 'package:flutter/material.dart';
import 'package:ohpp_client/core/theme/brand.dart';

class ProfileScreen extends StatelessWidget {
  final Map<String, dynamic> user;
  final List<Map<String, dynamic>> devices;
  final VoidCallback? onOpenSettings;
  final VoidCallback? onSignOut;
  final VoidCallback? onRetry;
  final bool loading;

  const ProfileScreen({
    super.key,
    required this.user,
    required this.devices,
    this.onOpenSettings,
    this.onSignOut,
    this.onRetry,
    this.loading = false,
  });

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final email = user['email'] as String?;
    final origin = user['resolverUrl'] as String?;
    return Scaffold(
      appBar: AppBar(
        title: const Text('Account'),
        actions: [
          if (onOpenSettings != null)
            IconButton(
              key: const Key('profile-settings-button'),
              tooltip: 'Settings',
              onPressed: onOpenSettings,
              icon: const Icon(Icons.settings_outlined),
            ),
        ],
      ),
      body: SafeArea(
        child: SingleChildScrollView(
          padding: const EdgeInsets.all(20),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              SurfaceCard(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    const Brand(),
                    const SizedBox(height: 20),
                    if (email != null && email.isNotEmpty)
                      Text(email, style: theme.textTheme.titleLarge),
                    if (origin != null && origin.isNotEmpty) ...[
                      const SizedBox(height: 14),
                      Text('Provider', style: theme.textTheme.labelLarge),
                      Text(origin),
                    ],
                  ],
                ),
              ),
              const SizedBox(height: 24),
              Semantics(
                header: true,
                child: Text('Devices', style: theme.textTheme.titleLarge),
              ),
              const SizedBox(height: 12),
              if (loading)
                const LinearProgressIndicator(semanticsLabel: 'Loading devices')
              else if (onRetry != null) ...[
                const Text('Could not load devices. Check your connection.'),
                OutlinedButton(onPressed: onRetry, child: const Text('Retry')),
              ] else if (devices.isEmpty)
                const Text('Your provider returned no devices.')
              else
                for (final device in devices) _DeviceCard(device: device),
              const SizedBox(height: 12),
              const Text(
                'Lost a phone? Remove it in Devices on the web. Questions tied to that phone may need to be sent again.',
              ),
              if (onSignOut != null) ...[
                const SizedBox(height: 24),
                OutlinedButton(
                  key: const Key('account-sign-out'),
                  onPressed: onSignOut,
                  child: const Text('Sign out'),
                ),
                const SizedBox(height: 8),
                const Text(
                  'Signing out leaves this device linked. Web replies and assignments stay off while a phone with a signing key is linked.',
                ),
              ],
            ],
          ),
        ),
      ),
    );
  }
}

class _DeviceCard extends StatelessWidget {
  final Map<String, dynamic> device;
  const _DeviceCard({required this.device});

  @override
  Widget build(BuildContext context) {
    final current = device['isCurrent'] == true;
    final level = switch (device['keyLevel']) {
      'secureEnclave' => 'Secure Enclave',
      'hardwareKeystore' => 'Hardware Keystore',
      'software' => 'Software',
      _ => null,
    };
    return Card(
      margin: const EdgeInsets.only(bottom: 8),
      child: ListTile(
        leading: Icon(current ? Icons.smartphone : Icons.devices_outlined),
        title: Text(device['name'] as String? ?? 'Unnamed device'),
        subtitle: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            if (current)
              Text(
                'This device',
                key: const Key('device-current-badge'),
                style: TextStyle(color: Theme.of(context).colorScheme.primary),
              ),
            if (level != null) Text(level),
          ],
        ),
      ),
    );
  }
}
