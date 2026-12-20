import 'dart:convert';
import 'dart:math';

import 'package:ohpp_client/shared/models/models.dart';

/// Interface for the platform crypto service (signing with secure enclave key).
abstract class CryptoServiceInterface {
  /// Sign the payload's exact UTF-8 bytes. Returns the device signature the
  /// resolver verifies against the registered public key (ES256, base64url).
  Future<String> sign(String payload);

  /// Ensure a signing key exists and return its public key as SPKI PEM plus the
  /// algorithm id. The composition root registers this with the resolver
  /// (POST /api/devices/me/keys) so the server can verify future signatures.
  ///
  /// Real (Secure Enclave / KeyStore) implementations return the hardware key's
  /// public part; the agent-friendly implementation returns a software key.
  Future<DevicePublicKey> ensurePublicKey();
}

/// A sign-in check may read a key but must never create one.
abstract interface class DeviceKeyStore implements CryptoServiceInterface {
  Future<DevicePublicKey?> existingPublicKey();
}

/// Capability for signing with the existing iPhone key after local Face ID.
abstract interface class FaceIdSigner implements CryptoServiceInterface {
  Future<String> signWithFaceId(String payload);
}

/// A device's registrable public key: SPKI PEM plus its signature algorithm id.
class DevicePublicKey {
  final String publicKeyPem;
  final String algorithm; // e.g. 'ES256'

  const DevicePublicKey({required this.publicKeyPem, required this.algorithm});
}

/// Error thrown when attestation payload validation fails.
class AttestationValidationError implements Exception {
  final String message;
  AttestationValidationError(this.message);

  @override
  String toString() => 'AttestationValidationError: $message';
}

/// Error thrown when the crypto service fails to sign.
class CryptoSigningError implements Exception {
  final String message;
  CryptoSigningError(this.message);

  @override
  String toString() => 'CryptoSigningError: $message';
}

/// Builds and signs direct device attestations for submission to the Resolver.
///
/// The signed payload is a JSON object with no signature field: a fresh UUID
/// v4 id, the request and device identifiers, the typed decision with its
/// timestamp, a direct resolution naming this device as the endpoint, and
/// the issued-at instant (the same instant as the decision timestamp). The
/// exact UTF-8 bytes of that object are signed via [CryptoServiceInterface]
/// and submitted as the attestation payload alongside the separate signature.
class AttestationBuilder {
  final CryptoServiceInterface cryptoService;

  AttestationBuilder({required this.cryptoService});

  /// Build a signed attestation for the given request and decision.
  /// Validates the decision payload, serializes the attestation, signs its
  /// exact bytes, and returns the signed attestation.
  Future<SignedAttestation> build({
    required String requestId,
    required String deviceId,
    required AttestationDecision decision,
    required RequestType type,
    bool requiresDevice = false,
  }) async {
    if (requestId.isEmpty) {
      throw AttestationValidationError('requestId is required');
    }
    if (deviceId.isEmpty) {
      throw AttestationValidationError('deviceId is required');
    }
    // Validate decision matches type
    _validate(decision, type);

    final canonicalRequestId = _canonicalId(requestId);
    final canonicalDeviceId = _canonicalId(deviceId);
    final now = DateTime.now().toUtc();
    final payload = _buildPayload(
      id: _uuidV4(),
      requestId: canonicalRequestId,
      deviceId: canonicalDeviceId,
      decision: decision,
      type: type,
      timestamp: now.toIso8601String(),
    );

    // Sign the exact payload bytes
    final String signature;
    try {
      final signer = cryptoService;
      if (requiresDevice) {
        if (signer is! FaceIdSigner) {
          throw CryptoSigningError(
            'This request requires an enrolled iPhone with Face ID.',
          );
        }
        signature = await signer.signWithFaceId(payload);
      } else {
        signature = await signer.sign(payload);
      }
    } catch (e) {
      if (e is CryptoSigningError) rethrow;
      throw CryptoSigningError(e.toString());
    }

    return SignedAttestation(
      requestId: canonicalRequestId,
      attestationPayload: payload,
      deviceSignature: signature,
      deviceId: canonicalDeviceId,
      signedAt: now,
    );
  }

  void _validate(AttestationDecision decision, RequestType type) {
    switch (type) {
      case RequestType.select:
        if (decision.selectedOption == null || decision.selectedOption!.isEmpty) {
          throw AttestationValidationError('selectedOption is required for select type');
        }
      case RequestType.multiselect:
        if (decision.selectedOptions == null || decision.selectedOptions!.isEmpty) {
          throw AttestationValidationError('selectedOptions must not be empty for multiselect type');
        }
      case RequestType.text:
        if (decision.value == null || decision.value!.isEmpty) {
          throw AttestationValidationError('value is required for text type');
        }
      case RequestType.number:
        if (decision.value == null || decision.value!.isEmpty) {
          throw AttestationValidationError('value is required for number type');
        }
        if (double.tryParse(decision.value!) == null) {
          throw AttestationValidationError('value must be numeric for number type');
        }
      case RequestType.date:
        if (decision.value == null || decision.value!.isEmpty) {
          throw AttestationValidationError('value is required for date type');
        }
      case RequestType.datetime:
        if (decision.value == null || decision.value!.isEmpty) {
          throw AttestationValidationError('value is required for datetime type');
        }
      case RequestType.signature:
        if (decision.signatureData == null || decision.signatureData!.isEmpty) {
          throw AttestationValidationError('signatureData is required for signature type');
        }
    }
  }

  /// Serialize the attestation object in wire order.
  String _buildPayload({
    required String id,
    required String requestId,
    required String deviceId,
    required AttestationDecision decision,
    required RequestType type,
    required String timestamp,
  }) {
    return jsonEncode({
      'id': id,
      'requestId': requestId,
      'version': '1.0',
      'decision': _decisionJson(decision, type, timestamp),
      'resolution': {
        'method': 'direct',
        'endpoint': {'type': 'device', 'id': deviceId},
      },
      'issuedAt': timestamp,
    });
  }

  /// The typed decision only: the field applicable to [type], then timestamp.
  /// Signature data is carried as the scalar value.
  Map<String, dynamic> _decisionJson(
    AttestationDecision decision,
    RequestType type,
    String timestamp,
  ) {
    final map = <String, dynamic>{};
    switch (type) {
      case RequestType.select:
        map['selectedOption'] = decision.selectedOption;
      case RequestType.multiselect:
        map['selectedOptions'] = decision.selectedOptions;
      case RequestType.signature:
        map['value'] = decision.signatureData;
      case RequestType.text:
      case RequestType.number:
      case RequestType.date:
      case RequestType.datetime:
        map['value'] = decision.value;
    }
    map['timestamp'] = timestamp;
    return map;
  }

  /// Canonical lowercase D spelling for UUID identifiers (hyphenated or
  /// 32-hex); any other identifier passes through unchanged.
  static String _canonicalId(String value) {
    final hex = value.replaceAll('-', '').toLowerCase();
    final isUuid = RegExp(r'^[0-9a-f]{32}$').hasMatch(hex) &&
        (value.length == 32 || value.length == 36);
    if (!isUuid) return value;
    return '${hex.substring(0, 8)}-${hex.substring(8, 12)}-'
        '${hex.substring(12, 16)}-${hex.substring(16, 20)}-'
        '${hex.substring(20)}';
  }

  /// A fresh unpredictable UUID v4 in lowercase D spelling.
  static String _uuidV4() {
    final random = Random.secure();
    final bytes = List<int>.generate(16, (_) => random.nextInt(256));
    bytes[6] = (bytes[6] & 0x0f) | 0x40; // version 4
    bytes[8] = (bytes[8] & 0x3f) | 0x80; // variant 10xx
    final hex = bytes.map((b) => b.toRadixString(16).padLeft(2, '0')).join();
    return _canonicalId(hex);
  }
}
