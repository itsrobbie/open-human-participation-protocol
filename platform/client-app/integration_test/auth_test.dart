import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:integration_test/integration_test.dart';

import 'e2e_app_harness.dart';
import 'e2e_helpers.dart';
import 'support/ohpp_lifecycle_driver.dart';

/// Drive the Resolver sign-in and explicit phone setup through the UI.
/// Run on a simulator against the dev stack: `make flutter-test-e2e`.
void main() {
  IntegrationTestWidgetsFlutterBinding.ensureInitialized();

  setUp(setupPlatformChannelOverrides);
  tearDown(teardownPlatformChannelOverrides);

  testWidgets('login: valid credentials and enrollment reach Questions', (
    tester,
  ) async {
    final driver = OhppLifecycleDriver(tester);
    await tester.pumpWidget(E2EHarness.create().buildAppForAuth());
    await driver.completeOnboarding();
    expect(find.byKey(const Key('login-email')), findsOneWidget);

    await driver.uiLogin(e2eTestEmail, e2eTestPassword);
    expect(find.text('Questions'), findsWidgets);
  });

  testWidgets('login: invalid credentials are rejected', (tester) async {
    final driver = OhppLifecycleDriver(tester);
    await tester.pumpWidget(E2EHarness.create().buildAppForAuth());
    await driver.completeOnboarding();
    await driver.submitLogin(e2eTestEmail, 'wrong-password');
    await driver.expectLoginError();
    expect(
      find.byKey(const Key('login-email')),
      findsOneWidget,
      reason: 'invalid credentials must not authenticate',
    );
  });
}
