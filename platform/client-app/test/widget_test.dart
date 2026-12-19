import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/app.dart';
import 'package:ohpp_client/core/api/sse_client.dart';
import 'package:ohpp_client/core/lifecycle/app_lifecycle_manager.dart';
import 'package:ohpp_client/features/login/login_screen.dart';
import 'package:ohpp_client/shared/providers/auth_provider.dart';
import 'package:ohpp_client/shared/providers/pending_provider.dart';

class _Questions implements PendingDataSource {
  int loads = 0;
  @override
  List<Map<String, dynamic>> getCached() => [];
  @override
  Future<List<Map<String, dynamic>>> fetchPending() async {
    loads++;
    return [];
  }
}

class _Events implements SseConnectionProvider {
  final events = StreamController<String>();

  @override
  Stream<String> connect(String url, Map<String, String> headers) =>
      events.stream;

  @override
  void disconnect() => events.close();
}

void main() {
  testWidgets('can unmount while the question stream is live', (tester) async {
    final events = _Events();
    final auth = AuthNotifier(activate: (_) async => true);
    await tester.pumpWidget(
      ProviderScope(
        overrides: [
          authProvider.overrideWith((_) => auth),
          pendingProvider.overrideWith(
            (_) => PendingNotifier(dataSource: _Questions()),
          ),
          sseClientProvider.overrideWith(
            (ref) => SseClient(
              baseUrl: 'https://provider.test',
              connectionProvider: events,
              getAuthToken: () async => 'sample',
              onEvent: (_) {},
              onConnectionStateChanged:
                  (live) =>
                      ref.read(sseConnectedProvider.notifier).state = live,
            ),
          ),
        ],
        child: const AppLifecycleManager(child: SizedBox()),
      ),
    );
    auth.login(userId: 'sam', email: 'sam@example.test', accessToken: 'sample');
    await auth.activate();
    await tester.pump();
    events.events.add(': live\n\n');
    await tester.pump();
    expect(events.events.hasListener, isTrue);
    await tester.pumpWidget(const SizedBox());
    expect(events.events.isClosed, isTrue);
    expect(tester.takeException(), isNull);
  });

  testWidgets(
    'Retry enters Questions only after activation, and device rejection suspends access',
    (tester) async {
      var attempts = 0;
      final questions = _Questions();
      final session = AuthNotifier(activate: (_) async => ++attempts == 2);
      await tester.pumpWidget(
        ProviderScope(
          overrides: [
            authProvider.overrideWith((ref) => session),
            pendingProvider.overrideWith(
              (ref) => PendingNotifier(dataSource: questions),
            ),
            loginProvider.overrideWith(
              (ref) => LoginNotifier(
                onLogin: (u, p) async {
                  session.login(
                    userId: 'subject-1',
                    email: u,
                    accessToken: 't',
                  );
                  return true;
                },
              ),
            ),
          ],
          child: const OhppApp(),
        ),
      );
      await tester.pumpAndSettle();
      await tester.tap(find.byKey(const Key('onboarding-login')));
      await tester.pumpAndSettle();
      await tester.enterText(
        find.byKey(const Key('login-email')),
        'alex@example.test',
      );
      await tester.enterText(find.byKey(const Key('login-password')), 'pass');
      await tester.pump();
      await tester.tap(find.byKey(const Key('login-submit')));
      await tester.pumpAndSettle();
      expect(attempts, 0);
      final activate = find.byKey(const Key('setup-activate'));
      await tester.ensureVisible(activate);
      await tester.tap(activate);
      await tester.pumpAndSettle();
      expect(questions.loads, 0);
      await tester.ensureVisible(find.text('Retry setup'));
      await tester.tap(find.text('Retry setup'));
      await tester.pumpAndSettle();
      expect(find.byKey(const Key('tab-pending')), findsOneWidget);
      expect(questions.loads, greaterThan(0));
      session.requireRepair();
      await tester.pumpAndSettle();
      expect(find.byKey(const Key('tab-pending')), findsNothing);
      expect(find.text('Retry setup'), findsOneWidget);
    },
  );

  testWidgets(
    'First visit offers both accounts and clears errors on switching',
    (tester) async {
      (String, String)? registered;
      await tester.pumpWidget(
        ProviderScope(
          overrides: [
            loginProvider.overrideWith(
              (ref) => LoginNotifier(
                onLogin: (_, __) async => false,
                onRegister: (email, password) async {
                  registered = (email, password);
                  return false;
                },
              ),
            ),
          ],
          child: const OhppApp(),
        ),
      );
      await tester.pumpAndSettle();
      expect(find.text('OHPP'), findsOneWidget);
      await tester.tap(find.byKey(const Key('onboarding-create')));
      await tester.pumpAndSettle();
      for (final field in ['email', 'password']) {
        await tester.enterText(
          find.byKey(Key('ohpp.register.$field')),
          field == 'email' ? 'u@example.org' : 'example1',
        );
      }
      await tester.pump();
      await tester.tap(find.byKey(const Key('ohpp.register.submit')));
      await tester.pumpAndSettle();
      expect(registered, ('u@example.org', 'example1'));
      expect(find.byKey(const Key('ohpp.register.error')), findsOneWidget);
      await tester.tap(find.byKey(const Key('register-back')));
      await tester.pumpAndSettle();
      expect(find.byKey(const Key('login-error')), findsNothing);
      expect(find.byKey(const Key('login-submit')), findsOneWidget);
    },
  );

  testWidgets('A password alone does not start the device session', (
    tester,
  ) async {
    final container = ProviderContainer(
      overrides: [
        loginProvider.overrideWith(
          (ref) => LoginNotifier(onLogin: (_, __) async => false),
        ),
      ],
    );
    addTearDown(container.dispose);
    await tester.pumpWidget(
      UncontrolledProviderScope(container: container, child: const OhppApp()),
    );
    container
        .read(authProvider.notifier)
        .login(
          userId: 'alex',
          email: 'alex@example.test',
          accessToken: 'token',
        );
    await tester.pumpAndSettle();
    expect(find.textContaining('assign questions on the web'), findsOneWidget);
    expect(find.byKey(const Key('tab-pending')), findsNothing);
    await tester.tap(find.byKey(const Key('setup-cancel')));
    await tester.pumpAndSettle();
    expect(container.read(authProvider).state, AuthState.unauthenticated);
  });
}
