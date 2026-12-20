import 'dart:async';
import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/core/theme/app_theme.dart';
import 'package:ohpp_client/features/login/phone_setup.dart';
import 'package:ohpp_client/shared/providers/auth_provider.dart';

void main() {
  testWidgets('Incomplete sign-out blocks login until cleanup succeeds', (
    tester,
  ) async {
    final pending = Completer<void>();
    var attempts = 0;
    final session = AuthNotifier(
      clearSession: () => ++attempts == 1 ? pending.future : Future.value(),
    );
    void login() => session.login(
      userId: 'a',
      email: 'a@example.test',
      accessToken: 'secret',
    );
    login();
    await tester.pumpWidget(
      ProviderScope(
        overrides: [authProvider.overrideWith((_) => session)],
        child: const MaterialApp(home: PhoneSetup()),
      ),
    );
    final result = session.logout();
    expect(session.state.accessToken, isNull);
    login();
    await tester.pump();
    expect(find.text('Signing out…'), findsOneWidget);
    expect(session.state.userId, isNull);
    pending.completeError(StateError('storage'));
    await result;
    login();
    await tester.pumpAndSettle();
    expect(session.state.accessToken, isNull);
    expect(find.textContaining('Couldn’t clear'), findsOneWidget);
    expect(find.byType(ElevatedButton), findsOneWidget);
    expect(find.byType(TextButton), findsNothing);
    await tester.tap(find.byKey(const Key('ohpp.setup.retry-sign-out')));
    await tester.pumpAndSettle();
    expect(attempts, 2);
    expect(session.state.state, AuthState.unauthenticated);
    login();
    expect(session.state.state, AuthState.setup);
  });

  Future<void> showSetup(
    WidgetTester tester, {
    bool dark = false,
    double scale = 1,
  }) async {
    tester.view.devicePixelRatio = 1;
    tester.view.physicalSize = Size(
      scale > 1 ? 320 : 390,
      scale > 1 ? 568 : 844,
    );
    addTearDown(tester.view.reset);
    await tester.pumpWidget(
      ProviderScope(
        overrides: [
          authProvider.overrideWith(
            (_) => AuthNotifier(activate: (_) async => false)..login(
              userId: 'alex',
              email: 'alex@example.test',
              accessToken: 'test',
            ),
          ),
        ],
        child: MaterialApp(
          debugShowCheckedModeBanner: false,
          theme: (dark ? AppTheme.dark() : AppTheme.light()).copyWith(
            platform: TargetPlatform.iOS,
          ),
          home: MediaQuery(
            data: MediaQueryData(textScaler: TextScaler.linear(scale)),
            child: const PhoneSetup(),
          ),
        ),
      ),
    );
  }

  testWidgets('Setup and repair stay reachable at double text size', (
    tester,
  ) async {
    await showSetup(tester, scale: 2);
    expect(find.textContaining('alex@example.test'), findsOneWidget);
    await tester.ensureVisible(find.text('Add iPhone'));
    await tester.tap(find.text('Add iPhone'));
    await tester.pumpAndSettle();
    await tester.ensureVisible(find.text('Retry setup'));
    expect(find.text('Retry setup').hitTestable(), findsOneWidget);
    await tester.ensureVisible(find.text('Sign out'));
    expect(find.text('Sign out').hitTestable(), findsOneWidget);
    expect(tester.takeException(), isNull);
  });

  for (final dark in [false, true]) {
    final mode = dark ? 'dark' : 'light';
    testWidgets('Golden phone setup $mode', (tester) async {
      await showSetup(tester, dark: dark);
      await expectLater(
        find.byType(MaterialApp),
        matchesGoldenFile('goldens/phone_setup_$mode.png'),
      );
    });
  }
}
