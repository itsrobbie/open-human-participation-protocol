import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';
import 'package:ohpp_client/features/apps/apps_screen.dart';
import 'package:ohpp_client/features/history/history_detail_screen.dart';
import 'package:ohpp_client/features/history/history_screen.dart';
import 'package:ohpp_client/features/login/login_screen.dart';
import 'package:ohpp_client/features/login/phone_setup.dart';
import 'package:ohpp_client/features/login/register_screen.dart';
import 'package:ohpp_client/features/onboarding/onboarding_flow.dart';
import 'package:ohpp_client/features/pending/pending_screen.dart';
import 'package:ohpp_client/features/profile/profile_screen.dart';
import 'package:ohpp_client/features/rules/rule_editor_screen.dart';
import 'package:ohpp_client/features/rules/rules_screen.dart';
import 'package:ohpp_client/features/settings/appearance_screen.dart';
import 'package:ohpp_client/features/settings/settings_screen.dart';
import 'package:ohpp_client/features/shell/main_shell.dart';
import 'package:ohpp_client/shared/providers/auth_provider.dart';
import 'package:ohpp_client/shared/providers/rules_provider.dart';
import 'package:ohpp_client/shared/providers/user_profile_provider.dart';

/// Anti-agent test mode flag (software signer + keyed test seams), set by
/// --dart-define=OHPP_ANTI_AGENT_MODE=test on the e2e-device runs.
const bool _kAntiAgentTestMode =
    String.fromEnvironment('OHPP_ANTI_AGENT_MODE', defaultValue: 'real') ==
    'test';

/// The scan value the QR scanner's P7 test seam emits when
/// 'scanner-simulate-detect' is tapped. The e2e QR connect whole-case sets this
/// (via its notifier) to the real minted `ohpp://register?challenge=` URI after
/// sign-up, so the scan path is driven without a camera. Null in production.
final qrTestScanValueProvider = StateProvider<String?>((ref) => null);

/// Route path constants.
abstract class AppRoutes {
  static const onboarding = '/onboarding';
  static const setup = '/setup';
  static const login = '/login';
  static const register = '/register';
  static const pending = '/pending';
  static const history = '/history';
  static const historyDetail = '/history/:id';
  static const apps = '/apps';
  static const profile = '/profile';
  static const settings = '/settings';
  static const appearance = '/settings/appearance';
  static const rules = '/settings/rules';
  static const ruleEditor = '/settings/rules/edit';
  static const ruleCreate = '/settings/rules/new';
}

/// Navigation shell key for maintaining shell state across tab switches.
final _shellNavigatorKey = GlobalKey<NavigatorState>(debugLabel: 'shell');
final _rootNavigatorKey = GlobalKey<NavigatorState>(debugLabel: 'root');

/// Listenable that notifies GoRouter when auth state changes.
class _AuthChangeNotifier extends ChangeNotifier {
  _AuthChangeNotifier(Ref ref) {
    ref.listen<AuthData>(authProvider, (_, __) => notifyListeners());
  }
}

/// GoRouter provider, refreshes redirect on auth state changes.
final routerProvider = Provider<GoRouter>((ref) {
  final authChangeNotifier = _AuthChangeNotifier(ref);

  return GoRouter(
    navigatorKey: _rootNavigatorKey,
    initialLocation: AppRoutes.onboarding,
    debugLogDiagnostics: false,
    refreshListenable: authChangeNotifier,
    redirect: (context, state) {
      final auth = ref.read(authProvider);
      final route = state.matchedLocation;
      final public = [
        AppRoutes.login,
        AppRoutes.register,
        AppRoutes.onboarding,
      ].contains(route);
      return switch (auth.state) {
        AuthState.unauthenticated => public ? null : AppRoutes.login,
        AuthState.authenticated =>
          public || route == AppRoutes.setup ? AppRoutes.pending : null,
        _ => route == AppRoutes.setup ? null : AppRoutes.setup,
      };
    },
    routes: [
      // --- Unauthenticated routes ---
      GoRoute(
        path: AppRoutes.onboarding,
        builder:
            (context, state) => OnboardingFlow(
              onComplete: () => context.go(AppRoutes.login),
              onCreate: () => context.go(AppRoutes.register),
            ),
      ),
      GoRoute(
        path: AppRoutes.login,
        builder: (context, state) => const LoginScreen(),
      ),
      GoRoute(
        path: AppRoutes.register,
        builder: (context, state) => const RegisterScreen(),
      ),

      GoRoute(
        path: AppRoutes.setup,
        builder: (context, state) => const PhoneSetup(),
      ),

      // --- Authenticated routes (shell with bottom nav) ---
      ShellRoute(
        navigatorKey: _shellNavigatorKey,
        builder: (context, state, child) {
          final index = _indexFromLocation(state.matchedLocation);
          return MainShell(currentIndex: index, child: child);
        },
        routes: [
          GoRoute(
            path: AppRoutes.pending,
            pageBuilder:
                (context, state) =>
                    const NoTransitionPage(child: PendingScreen()),
          ),
          GoRoute(
            path: AppRoutes.history,
            pageBuilder:
                (context, state) => NoTransitionPage(
                  child: HistoryScreen(
                    onEntryTap: (entry) {
                      final id =
                          entry['requestId'] as String? ??
                          entry['id'] as String? ??
                          'unknown';
                      context.push(
                        AppRoutes.historyDetail.replaceFirst(':id', id),
                        extra: entry,
                      );
                    },
                  ),
                ),
          ),
          GoRoute(
            path: AppRoutes.apps,
            pageBuilder:
                (context, state) => NoTransitionPage(
                  child: AppsScreen(
                    testScanValue:
                        _kAntiAgentTestMode
                            ? () => ref.read(qrTestScanValueProvider)
                            : null,
                  ),
                ),
          ),
          GoRoute(
            path: AppRoutes.profile,
            pageBuilder:
                (context, state) =>
                    const NoTransitionPage(child: _ProfilePage()),
          ),
        ],
      ),

      // --- Full-screen routes (outside shell) ---
      GoRoute(
        path: AppRoutes.historyDetail,
        builder: (context, state) {
          final entry = state.extra as Map<String, dynamic>? ?? {};
          return HistoryDetailScreen(entry: entry);
        },
      ),
      GoRoute(
        path: AppRoutes.settings,
        builder:
            (context, state) => SettingsScreen(
              onNavigate: (route) {
                switch (route) {
                  case 'appearance':
                    context.push(AppRoutes.appearance);
                  case 'rules':
                    context.push(AppRoutes.rules);
                }
              },
            ),
      ),
      GoRoute(
        path: AppRoutes.appearance,
        builder: (context, state) => const AppearanceScreen(),
      ),
      GoRoute(
        path: AppRoutes.rules,
        builder:
            (context, state) => RulesScreen(
              onCreateTap: () => context.push(AppRoutes.ruleCreate),
              onEditTap:
                  (rule) => context.push(AppRoutes.ruleEditor, extra: rule),
            ),
      ),
      GoRoute(
        path: AppRoutes.ruleCreate,
        builder:
            (context, state) => Consumer(
              builder:
                  (context, ref, _) => RuleEditorScreen(
                    onSave: (rule) {
                      ref.read(rulesProvider.notifier).create(rule);
                      context.pop();
                    },
                  ),
            ),
      ),
      GoRoute(
        path: AppRoutes.ruleEditor,
        builder: (context, state) {
          final rule = state.extra as Map<String, dynamic>?;
          return Consumer(
            builder:
                (context, ref, _) => RuleEditorScreen(
                  existingRule: rule,
                  onSave: (updated) {
                    final id = updated['id'] as String?;
                    if (id != null) {
                      ref.read(rulesProvider.notifier).update(id, updated);
                    } else {
                      ref.read(rulesProvider.notifier).create(updated);
                    }
                    context.pop();
                  },
                ),
          );
        },
      ),
    ],
  );
});

/// Map a matched location to the bottom nav tab index.
int _indexFromLocation(String location) {
  if (location.startsWith(AppRoutes.pending)) return 0;
  if (location.startsWith(AppRoutes.history)) return 1;
  if (location.startsWith(AppRoutes.apps)) return 2;
  if (location.startsWith(AppRoutes.profile)) return 3;
  return 0;
}

class _ProfilePage extends ConsumerWidget {
  const _ProfilePage();

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final profile = ref.watch(profileDataProvider);
    final data = profile.valueOrNull;
    return ProfileScreen(
      user:
          data?.user ??
          {
            'email': ref.watch(authProvider).email,
            'resolverUrl': providerOrigin,
          },
      devices: data?.devices ?? const [],
      loading: profile.isLoading,
      onRetry:
          profile.hasError ? () => ref.invalidate(profileDataProvider) : null,
      onOpenSettings: () => context.push(AppRoutes.settings),
      onSignOut: ref.read(authProvider.notifier).logout,
    );
  }
}
