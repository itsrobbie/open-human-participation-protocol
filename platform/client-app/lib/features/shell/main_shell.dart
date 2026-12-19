import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';

import 'package:ohpp_client/core/navigation/app_router.dart';
import 'package:ohpp_client/core/theme/brand.dart';
import 'package:ohpp_client/shared/providers/auth_provider.dart';
import 'package:ohpp_client/shared/providers/pending_provider.dart';

/// Main app shell with bottom tab bar and drawer navigation.
class MainShell extends ConsumerStatefulWidget {
  final Widget child;
  final int currentIndex;

  const MainShell({super.key, required this.child, required this.currentIndex});

  @override
  ConsumerState<MainShell> createState() => _MainShellState();
}

class _MainShellState extends ConsumerState<MainShell> {
  @override
  Widget build(BuildContext context) {
    final pendingState = ref.watch(pendingProvider);
    final queueBadge = pendingState.offlineQueueCount;

    return Scaffold(
      key: const Key('ohpp.shell.scaffold'),
      body: widget.child,
      bottomNavigationBar: NavigationBar(
        selectedIndex: widget.currentIndex,
        onDestinationSelected: (index) => _onTabTap(context, index),
        destinations: [
          NavigationDestination(
            key: const Key('tab-pending'),
            icon: Badge(
              isLabelVisible: queueBadge > 0,
              label: Text('$queueBadge'),
              child: const Icon(Icons.forum_outlined),
            ),
            selectedIcon: Badge(
              isLabelVisible: queueBadge > 0,
              label: Text('$queueBadge'),
              child: const Icon(Icons.forum),
            ),
            label: 'Questions',
          ),
          const NavigationDestination(
            key: Key('tab-history'),
            icon: Icon(Icons.history_outlined),
            selectedIcon: Icon(Icons.history),
            label: 'History',
          ),
          const NavigationDestination(
            key: Key('tab-apps'),
            icon: Icon(Icons.hub_outlined),
            selectedIcon: Icon(Icons.hub),
            label: 'Services',
            tooltip: 'Connected services',
          ),
          const NavigationDestination(
            key: Key('tab-profile'),
            icon: Icon(Icons.person_outlined),
            selectedIcon: Icon(Icons.person),
            label: 'Account',
          ),
        ],
      ),
      drawer: Drawer(
        key: const Key('app-drawer'),
        child: ListView(
          padding: EdgeInsets.zero,
          children: [
            const SafeArea(
              bottom: false,
              child: Padding(padding: EdgeInsets.all(24), child: Brand()),
            ),
            ListTile(
              key: const Key('drawer-settings'),
              leading: const Icon(Icons.settings),
              title: const Text('Settings'),
              onTap: () {
                Navigator.pop(context);
                context.push(AppRoutes.settings);
              },
            ),
            ListTile(
              key: const Key('drawer-appearance'),
              leading: const Icon(Icons.palette),
              title: const Text('Appearance'),
              onTap: () {
                Navigator.pop(context);
                context.push(AppRoutes.appearance);
              },
            ),
            ListTile(
              key: const Key('drawer-rules'),
              leading: const Icon(Icons.rule),
              title: const Text('Rules'),
              onTap: () {
                Navigator.pop(context);
                context.push(AppRoutes.rules);
              },
            ),
            ListTile(
              key: const Key('drawer-logout'),
              leading: const Icon(Icons.logout),
              title: const Text('Sign out'),
              onTap: () {
                Navigator.pop(context);
                ref.read(authProvider.notifier).logout();
              },
            ),
          ],
        ),
      ),
    );
  }

  void _onTabTap(BuildContext context, int index) {
    switch (index) {
      case 0:
        context.go(AppRoutes.pending);
      case 1:
        context.go(AppRoutes.history);
      case 2:
        context.go(AppRoutes.apps);
      case 3:
        context.go(AppRoutes.profile);
    }
  }
}
