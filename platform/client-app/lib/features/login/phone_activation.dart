import 'package:dio/dio.dart';
import 'package:ohpp_client/core/device/device_registration_service.dart';
import 'package:ohpp_client/features/pending/attestation_builder.dart';

Future<bool> activatePhone({
  required String identityToken,
  required DeviceRegistrationService device,
  required Future<DevicePublicKey> Function() publicKey,
}) async {
  // POST is idempotent per (account, install). The cached bearer could
  // belong to a previous account. Keep the install ID and signing key.
  await device.clearRegistration();
  final id = await device.ensureRegistered(identityToken: identityToken);
  if (id == null || id.isEmpty) return false;
  final key = await publicKey();
  return device.registerPublicKey(
    publicKeyPem: key.publicKeyPem,
    algorithm: key.algorithm,
  );
}

Future<PhoneResume> resumePhone({
  required String identityToken,
  required DeviceRegistrationService device,
  required Future<DevicePublicKey?> Function() publicKey,
  required bool Function() current,
  required Dio dio,
}) async {
  await device.clearRegistration();
  final installId = await device.storedInstallId();
  if (installId == null || installId.isEmpty) return PhoneResume.setup;
  if (!current()) throw const FormatException();
  final key = await publicKey();
  if (!current()) throw const FormatException();
  if (key == null) return PhoneResume.changed;
  return device.resume(
    identityToken: identityToken,
    installId: installId,
    publicKeyPem: key.publicKeyPem,
    algorithm: key.algorithm,
    current: current,
    dio: dio,
  );
}

class DeviceSessionQueue {
  // Finish pending credential writes before cleanup or another account check.
  Future<void> _deviceWork = Future.value();
  Future<T> run<T>(Future<T> Function() action) {
    final result = _deviceWork.then((_) => action());
    _deviceWork = result.then<void>((_) {}, onError: (Object _) {});
    return result;
  }
}
