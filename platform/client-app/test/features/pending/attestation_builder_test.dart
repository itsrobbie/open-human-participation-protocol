import 'dart:convert';

import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/features/pending/attestation_builder.dart';
import 'package:ohpp_client/shared/models/models.dart';

void main() {
  late AttestationBuilder builder;
  late _FakeCryptoService fakeCrypto;

  const requestId = '12345678-1234-4234-8234-1234567890ab';
  const deviceId = 'abcdef01-2345-4678-89ab-cdef01234567';
  final uuidV4 = RegExp(
    r'^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$',
  );

  setUp(() {
    fakeCrypto = _FakeCryptoService();
    builder = AttestationBuilder(cryptoService: fakeCrypto);
  });

  Future<SignedAttestation> buildSelect() => builder.build(
        requestId: requestId,
        deviceId: deviceId,
        decision: const AttestationDecision(selectedOption: 'approve'),
        type: RequestType.select,
      );

  Map<String, dynamic> payloadOf(SignedAttestation r) =>
      jsonDecode(r.attestationPayload) as Map<String, dynamic>;

  Map<String, dynamic> decisionOf(Map<String, dynamic> p) =>
      p['decision'] as Map<String, dynamic>;

  group('Direct attestation shape', () {
    test('select: nested decision, direct resolution, version', () async {
      final result = await buildSelect();
      final payload = payloadOf(result);
      final decision = decisionOf(payload);

      expect(payload.keys,
          containsAll(['id', 'requestId', 'version', 'decision', 'resolution', 'issuedAt']));
      expect(payload.length, 6);
      expect(payload['version'], '1.0');
      expect(payload.containsKey('signature'), isFalse);
      expect(decision['selectedOption'], 'approve');
      expect(decision.containsKey('selectedOptions'), isFalse);
      expect(decision.containsKey('value'), isFalse);
      expect(payload['resolution'], {
        'method': 'direct',
        'endpoint': {'type': 'device', 'id': deviceId},
      });
    });

    test('id is a fresh UUID v4 per attestation', () async {
      final first = payloadOf(await buildSelect())['id'];
      final second = payloadOf(await buildSelect())['id'];
      expect(first, matches(uuidV4));
      expect(second, matches(uuidV4));
      expect(second, isNot(first));
    });

    test('decision timestamp, issuedAt and signedAt are the same instant', () async {
      final result = await buildSelect();
      final payload = payloadOf(result);

      expect(decisionOf(payload)['timestamp'], payload['issuedAt']);
      expect(DateTime.parse(payload['issuedAt'] as String).toUtc(), result.signedAt);
      expect((payload['issuedAt'] as String).endsWith('Z'), isTrue);
    });

    test('signed bytes are exactly the submitted payload, in binding order', () async {
      final result = await buildSelect();
      final payload = payloadOf(result);

      expect(fakeCrypto.lastSignedPayload, result.attestationPayload);
      final expected = '{"id":"${payload['id']}","requestId":"$requestId",'
          '"version":"1.0","decision":{"selectedOption":"approve",'
          '"timestamp":"${payload['issuedAt']}"},"resolution":{"method":"direct",'
          '"endpoint":{"type":"device","id":"$deviceId"}},'
          '"issuedAt":"${payload['issuedAt']}"}';
      expect(result.attestationPayload, expected);
    });

    test('multiselect: decision carries selectedOptions only', () async {
      final result = await builder.build(
        requestId: requestId,
        deviceId: deviceId,
        decision: const AttestationDecision(selectedOptions: ['opt1', 'opt2']),
        type: RequestType.multiselect,
      );
      final decision = decisionOf(payloadOf(result));

      expect(decision['selectedOptions'], ['opt1', 'opt2']);
      expect(decision.containsKey('selectedOption'), isFalse);
      expect(decision.containsKey('value'), isFalse);
    });

    test('text, number, date and datetime: decision carries scalar value only', () async {
      for (final (type, value) in [
        (RequestType.text, 'my response text'),
        (RequestType.number, '42.5'),
        (RequestType.date, '2026-08-17'),
        (RequestType.datetime, '2026-08-17T10:30:00Z'),
      ]) {
        final result = await builder.build(
          requestId: requestId,
          deviceId: deviceId,
          decision: AttestationDecision(value: value),
          type: type,
        );
        final decision = decisionOf(payloadOf(result));

        expect(decision['value'], value, reason: type.name);
        expect(decision.containsKey('selectedOption'), isFalse, reason: type.name);
        expect(decision.containsKey('selectedOptions'), isFalse, reason: type.name);
      }
    });

    test('signature: decision carries the signature data as its value', () async {
      final result = await builder.build(
        requestId: requestId,
        deviceId: deviceId,
        decision: const AttestationDecision(signatureData: 'base64_sig_data'),
        type: RequestType.signature,
      );
      final decision = decisionOf(payloadOf(result));

      expect(decision['value'], 'base64_sig_data');
      expect(decision.containsKey('signatureData'), isFalse);
    });

    test('non-applicable decision fields are not emitted', () async {
      final result = await builder.build(
        requestId: requestId,
        deviceId: deviceId,
        decision: const AttestationDecision(selectedOption: 'approve', value: 'extra'),
        type: RequestType.select,
      );
      final decision = decisionOf(payloadOf(result));

      expect(decision.containsKey('value'), isFalse);
      expect(decision.length, 2); // selectedOption + timestamp
    });
  });

  group('Identifiers', () {
    test('UUID request and device ids are canonical lowercase D spelling', () async {
      final result = await builder.build(
        requestId: '123456781234423482341234567890AB',
        deviceId: 'ABCDEF012345467889ABCDEF01234567',
        decision: const AttestationDecision(selectedOption: 'ok'),
        type: RequestType.select,
      );
      final payload = payloadOf(result);

      expect(payload['requestId'], requestId);
      expect(result.requestId, requestId);
      expect(result.deviceId, deviceId);
      expect((payload['resolution'] as Map)['endpoint'], {'type': 'device', 'id': deviceId});
    });

    test('legacy opaque identifiers pass through unchanged', () async {
      final result = await builder.build(
        requestId: 'req-1',
        deviceId: 'dev-1',
        decision: const AttestationDecision(selectedOption: 'ok'),
        type: RequestType.select,
      );

      expect(result.requestId, 'req-1');
      expect(result.deviceId, 'dev-1');
    });

    test('empty request or device id is rejected', () async {
      const decision = AttestationDecision(selectedOption: 'ok');
      expect(
        () => builder.build(requestId: '', deviceId: deviceId, decision: decision, type: RequestType.select),
        throwsA(isA<AttestationValidationError>()),
      );
      expect(
        () => builder.build(requestId: requestId, deviceId: '', decision: decision, type: RequestType.select),
        throwsA(isA<AttestationValidationError>()),
      );
    });
  });

  group('Signing', () {
    test('signature from the crypto service is attached', () async {
      final result = await buildSelect();

      expect(result.deviceSignature, isNotEmpty);
      expect(result.deviceSignature, fakeCrypto.lastSignature);
    });

    test('crypto failure propagates as a signing error', () async {
      fakeCrypto.shouldFail = true;

      expect(
        () => builder.build(
          requestId: requestId,
          deviceId: deviceId,
          decision: const AttestationDecision(selectedOption: 'ok'),
          type: RequestType.select,
        ),
        throwsA(isA<CryptoSigningError>()),
      );
    });
  });

  group('Validation errors', () {
    test('select with null selection throws', () async {
      expect(
        () => builder.build(
            requestId: requestId,
            deviceId: deviceId,
            decision: const AttestationDecision(),
            type: RequestType.select),
        throwsA(isA<AttestationValidationError>()),
      );
    });

    test('multiselect with empty list throws', () async {
      expect(
        () => builder.build(
            requestId: requestId,
            deviceId: deviceId,
            decision: const AttestationDecision(selectedOptions: []),
            type: RequestType.multiselect),
        throwsA(isA<AttestationValidationError>()),
      );
    });

    test('text with empty value throws', () async {
      expect(
        () => builder.build(
            requestId: requestId,
            deviceId: deviceId,
            decision: const AttestationDecision(value: ''),
            type: RequestType.text),
        throwsA(isA<AttestationValidationError>()),
      );
    });

    test('number with non-numeric value throws', () async {
      expect(
        () => builder.build(
            requestId: requestId,
            deviceId: deviceId,
            decision: const AttestationDecision(value: 'not a number'),
            type: RequestType.number),
        throwsA(isA<AttestationValidationError>()),
      );
    });

    test('signature with empty data throws', () async {
      expect(
        () => builder.build(
            requestId: requestId,
            deviceId: deviceId,
            decision: const AttestationDecision(signatureData: ''),
            type: RequestType.signature),
        throwsA(isA<AttestationValidationError>()),
      );
    });
  });
}

/// Fake crypto service for testing (no platform dependency).
class _FakeCryptoService implements CryptoServiceInterface {
  bool shouldFail = false;
  String lastSignature = '';
  String lastSignedPayload = '';

  @override
  Future<String> sign(String payload) async {
    if (shouldFail) throw CryptoSigningError('Simulated signing failure');
    lastSignedPayload = payload;
    lastSignature = base64Encode(utf8.encode('signed:$payload'));
    return lastSignature;
  }

  @override
  Future<DevicePublicKey> ensurePublicKey() async =>
      const DevicePublicKey(publicKeyPem: 'fake-pem', algorithm: 'ES256');
}
