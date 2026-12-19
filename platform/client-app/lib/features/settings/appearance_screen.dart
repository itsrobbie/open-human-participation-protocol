import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:ohpp_client/shared/providers/appearance_provider.dart';

class AppearanceScreen extends ConsumerWidget {
  const AppearanceScreen({super.key});

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final current = ref.watch(appearanceProvider).themeMode;
    return Scaffold(
      appBar: AppBar(title: const Text('Appearance')),
      body: SafeArea(
        child: ListView(
          padding: const EdgeInsets.all(20),
          children: [
            Text('Theme', style: Theme.of(context).textTheme.titleMedium),
            const SizedBox(height: 12),
            Card(
              margin: EdgeInsets.zero,
              child: Column(
                children: [
                  for (final (mode, label, icon) in const [
                    (ThemeMode.system, 'System', Icons.contrast),
                    (ThemeMode.light, 'Light', Icons.light_mode_outlined),
                    (ThemeMode.dark, 'Dark', Icons.dark_mode_outlined),
                  ])
                    ListTile(
                      key: Key('theme-segment-${mode.name}'),
                      selected: mode == current,
                      title: Text(label),
                      leading: Icon(icon),
                      trailing:
                          current == mode ? const Icon(Icons.check) : null,
                      onTap:
                          () => ref
                              .read(appearanceProvider.notifier)
                              .setThemeMode(mode),
                    ),
                ],
              ),
            ),
            const SizedBox(height: 20),
            const Text(
              'Your theme applies until you close OHPP. To make text larger, change your phone’s text size in accessibility settings.',
            ),
          ],
        ),
      ),
    );
  }
}
