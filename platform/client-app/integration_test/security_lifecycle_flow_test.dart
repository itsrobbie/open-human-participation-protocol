import 'package:flutter_test/flutter_test.dart';
import 'package:integration_test/integration_test.dart';

import 'e2e_app_harness.dart';
import 'e2e_helpers.dart';
import 'support/ohpp_attester.dart';
import 'support/ohpp_lifecycle_driver.dart';

/// Confirm enrollment, answer, sign out and sign back in, then confirm
/// enrollment again. Verify both signed answers against the resolver audit.
/// The consumer app no longer exposes a key rotation screen.
///
/// Run on a wired device:
///   make flutter-e2e-device FLUTTER_E2E_TESTS=security_lifecycle_flow_test
void main() {
  IntegrationTestWidgetsFlutterBinding.ensureInitialized();

  setUp(setupPlatformChannelOverrides);
  tearDown(teardownPlatformChannelOverrides);

  testWidgets(
      'enroll -> participate -> sign out -> sign in -> re-enroll -> participate',
      (tester) async {
    final driver = OhppLifecycleDriver(tester);
    final attester = OhppAttester(tester);

    final harness = E2EHarness.create();
    await tester.pumpWidget(harness.buildAppForAuth());
    await tester.pumpAndSettle();

    // --- Arrange: a brand-new user signs up in-app. ---
    final unique = DateTime.now().millisecondsSinceEpoch;
    final email = 'e2e_sec_$unique@example.test';
    final password = 'Pw-$unique!';
    await driver.registerViaApp(email, password);
    final identity = await getAccessTokenFor(email, password);
    expect(identity, isNotNull,
        reason: 'the in-app-created account must sign in through the Resolver');

    // The resolver must record the answer from the newly enrolled device.
    final req1 = await raiseLabRequest(identityToken: identity!);
    expect(req1, isNotNull);
    await driver.refreshUntilCard(req1!);
    await attester.answerStep(req1, const SelectStep('approve'));
    await _expectAuditResolved(identity, req1, harness.deviceId);

    // --- Act 2: sign out, then sign back in -> device re-resolved through the
    // production login enrollment path. ---
    await driver.signOut();
    await driver.uiLogin(email, password);

    // --- Assert 2: the RE-RESOLVED device still participates end to end. ---
    await driver.gotoTab('pending');
    final req2 = await raiseLabRequest(identityToken: identity);
    expect(req2, isNotNull);
    await driver.refreshUntilCard(req2!);
    await attester.answerStep(req2, const SelectStep('approve'));
    await _expectAuditResolved(identity, req2, harness.deviceId);
  });
}

/// Poll the proof record (P5 audit by construction) until the ceremony resolves
/// with a signed attestation, or fail.
Future<void> _expectAuditResolved(
    String identityToken, String requestId, String deviceId) async {
  Map<String, dynamic>? record;
  final deadline = DateTime.now().add(const Duration(seconds: 20));
  while (DateTime.now().isBefore(deadline)) {
    record = await fetchParticipationHistoryDetail(
      identityToken: identityToken,
      requestId: requestId,
    );
    if (record != null && record['resolvedAt'] != null) break;
    await Future<void>.delayed(const Duration(seconds: 1));
  }
  expect(record, isNotNull,
      reason: 'GET /api/history/$requestId should return the audit record');
  expect(record!['resolvedAt'], isNotNull,
      reason: 'the ceremony must resolve on the enrolled device');
  expect(record['resolvingDeviceId'], deviceId);
  expect(record['attestationPayload'], isNotNull,
      reason: 'the proof must carry the signed attestation');
}
