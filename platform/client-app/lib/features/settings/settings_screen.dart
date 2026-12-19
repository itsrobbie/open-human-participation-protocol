import 'package:flutter/material.dart';
import 'package:ohpp_client/core/theme/brand.dart';

class SettingsScreen extends StatelessWidget {
  final void Function(String route)? onNavigate;
  const SettingsScreen({super.key, this.onNavigate});

  @override
  Widget build(BuildContext context) {
    return Scaffold(
      appBar: AppBar(title: const Text('Settings')),
      body: SafeArea(
        child: ListView(
          padding: const EdgeInsets.all(20),
          children: [
            Card(
              margin: EdgeInsets.zero,
              child: Column(
                children: [
                  ListTile(
                    leading: const Icon(Icons.tune),
                    title: const Text('Rules'),
                    subtitle: const Text(
                      'Review saved choices for future questions',
                    ),
                    trailing: const Icon(Icons.chevron_right),
                    onTap: () => onNavigate?.call('rules'),
                  ),
                  const Divider(),
                  ListTile(
                    leading: const Icon(Icons.contrast),
                    title: const Text('Appearance'),
                    subtitle: const Text('Light, dark and system themes'),
                    trailing: const Icon(Icons.chevron_right),
                    onTap: () => onNavigate?.call('appearance'),
                  ),
                ],
              ),
            ),
            const SizedBox(height: 24),
            const SurfaceCard(
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Brand(),
                  SizedBox(height: 16),
                  Text(
                    'Your provider handles your questions and records how you answered. Check History for your reply and the service for the outcome.',
                  ),
                  SizedBox(height: 12),
                  Text(
                    'For help with access, a lost phone or your account data, contact your provider. Never send your password or a connection link to support.',
                  ),
                ],
              ),
            ),
          ],
        ),
      ),
    );
  }
}
