import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:integration_test/integration_test.dart';

import 'e2e_app_harness.dart';
import 'e2e_helpers.dart';
import 'support/ohpp_lifecycle_driver.dart';

/// Account-creation whole-case (production-lifecycle plan, Phase 2.0), against
/// the real dev stack. Proves the TOP of the user lifecycle that did not exist
/// before: a brand-new human with NO account creates one entirely IN-APP, never
/// seeing the identity provider, and lands authenticated and enrolled.
///
/// The app's sign-up form calls the Resolver's /api/auth/register; the Resolver
/// brokers to the configured provider (Keycloak in dev) and returns tokens. The
/// user then confirms enrollment on the phone setup screen.
///
/// Run on a wired device: make flutter-e2e-device FLUTTER_E2E_TESTS=account_creation_flow_test
void main() {
  IntegrationTestWidgetsFlutterBinding.ensureInitialized();

  setUp(setupPlatformChannelOverrides);
  tearDown(teardownPlatformChannelOverrides);

  testWidgets('new user signs up in-app -> authenticated -> device enrolled',
      (tester) async {
    final driver = OhppLifecycleDriver(tester);

    final harness = E2EHarness.create();
    await tester.pumpWidget(harness.buildAppForAuth());
    await tester.pumpAndSettle();

    // Use a unique email so the run does not collide with a prior one.
    final unique = DateTime.now().millisecondsSinceEpoch;
    final email = 'e2e_$unique@example.test';
    await driver.registerViaApp(email, 'Pw-$unique!');

    // Landed authenticated: the Questions tab (authenticated shell) is shown.
    expect(find.byKey(const Key('tab-pending')), findsOneWidget,
        reason: 'a newly-registered user should land authenticated on Questions');

    // And the account can sign in again through the resolver (proves it was
    // really created at the provider, not just a local session).
    final reauth = await getAccessTokenFor(email, 'Pw-$unique!');
    expect(reauth, isNotNull,
        reason: 'the in-app-created account must sign in through the Resolver');
  });
}
