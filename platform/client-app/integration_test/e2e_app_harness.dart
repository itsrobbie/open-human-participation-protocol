import 'dart:convert';
import 'dart:io';

import 'package:dio/dio.dart';
import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';

import 'package:ohpp_client/app.dart';
import 'package:ohpp_client/core/api/dio_adapter.dart';
import 'package:ohpp_client/core/api/resolver_auth.dart';
import 'package:ohpp_client/core/api/resolver_data_sources.dart';
import 'package:ohpp_client/core/api/typed_api_client.dart';
import 'package:ohpp_client/core/auth/auto_approve_biometric_provider.dart';
import 'package:ohpp_client/core/auth/biometric_service.dart';
import 'package:ohpp_client/core/crypto/agent_crypto_service.dart';
import 'package:ohpp_client/features/login/login_screen.dart';
import 'package:ohpp_client/features/pending/attestation_builder.dart';
import 'package:ohpp_client/features/rules/rule_engine.dart';
import 'package:ohpp_client/shared/models/enums.dart';
import 'package:ohpp_client/shared/models/participation_rule.dart';
import 'package:ohpp_client/shared/providers/apps_provider.dart';
import 'package:ohpp_client/shared/providers/attestation_service_provider.dart';
import 'package:ohpp_client/shared/providers/auth_provider.dart';
import 'package:ohpp_client/shared/providers/history_provider.dart';
import 'package:ohpp_client/shared/providers/pending_provider.dart';
import 'package:ohpp_client/shared/providers/rules_provider.dart';
import 'package:ohpp_client/shared/providers/user_profile_provider.dart';

import 'e2e_helpers.dart';

/// Shared harness that builds the real [OhppApp] wired to the dev-stack backend,
/// with the production composition running in test-mode anti-agent (software
/// ES256 signer + auto-approve biometric — the same primitives
/// OHPP_ANTI_AGENT_MODE=test selects in main.dart).
///
/// UI journeys enroll only after setup consent. Pre-enrolled journeys must
/// publish the signing key before calling [buildAppSignedIn].
class E2EHarness {
  E2EHarness.create({String? deviceToken, String? deviceId}) {
    if (deviceToken != null || deviceId != null) {
      if (deviceToken == null || deviceId == null) {
        throw ArgumentError('Enrollment requires both device ID and token');
      }
      _fixture = DeviceSetupResult(
        deviceId: deviceId,
        deviceToken: deviceToken,
      );
    }

    final typedApi = TypedApiClient(dio: DioAdapter(_deviceDio));
    pendingSource = ResolverPendingDataSource(api: typedApi);
    attestationService = AttestationService(
      ruleEngine: RuleEngine(),
      // Test-mode anti-agent primitives, matching main.dart's OHPP_ANTI_AGENT_MODE=test.
      biometricService: BiometricService(
        provider: const AutoApproveBiometricProvider(),
      ),
      attestationBuilder: AttestationBuilder(cryptoService: cryptoService),
      api: typedApi,
      getDeviceId: () async => _device?.deviceId,
      // A no-condition AuthLevel.none rule so the (auto-approving) biometric is
      // skipped entirely; the signing + submit are still real.
      getRules:
          () => [
            ParticipationRule(
              id: 'e2e-auto',
              name: 'E2E auto auth',
              priority: 0,
              authLevel: AuthLevel.none,
              createdAt: DateTime.now().toUtc(),
              updatedAt: DateTime.now().toUtc(),
            ),
          ],
    );
  }

  late final ResolverPendingDataSource pendingSource;
  late final AttestationService attestationService;
  final cryptoService = AgentCryptoService();
  final _deviceDio = Dio(BaseOptions(baseUrl: e2eResolverUrl));
  final _identityDio = Dio(BaseOptions(baseUrl: e2eResolverUrl));
  DeviceSetupResult? _fixture;
  DeviceSetupResult? _device;

  String get deviceId => _device!.deviceId;

  /// Publish the key for a fixture enrolled before the UI starts.
  Future<void> registerDeviceKey() async {
    final device = _fixture;
    if (device == null) throw StateError('Missing fixture device');
    await _publishKey(device);
  }

  /// Bind the device client only after the resolver accepts this signer's key.
  Future<void> _publishKey(DeviceSetupResult device) async {
    if (device.deviceId.isEmpty || device.deviceToken.isEmpty) {
      throw StateError('Missing device enrollment');
    }
    final pub = await cryptoService.ensurePublicKey();
    final client = HttpClient();
    try {
      final req = await client.postUrl(
        Uri.parse('$e2eResolverUrl/api/devices/me/keys'),
      );
      req.headers.set('Authorization', 'Bearer ${device.deviceToken}');
      req.headers.contentType = ContentType.json;
      req.write(
        jsonEncode({'publicKey': pub.publicKeyPem, 'algorithm': pub.algorithm}),
      );
      final resp = await req.close();
      await resp.drain<void>();
      if (resp.statusCode != 200) {
        throw StateError(
          'device key registration failed: HTTP ${resp.statusCode}',
        );
      }
      _deviceDio.options.headers['Authorization'] =
          'Bearer ${device.deviceToken}';
      _device = device;
    } finally {
      client.close();
    }
  }

  Future<bool> _activate(String identityToken) async {
    final device = await setupDevice(identityToken);
    if (device == null) return false;
    await _publishKey(device);
    _identityDio.options.headers['Authorization'] = 'Bearer $identityToken';
    return true;
  }

  Future<void> _clearSession() async {
    _fixture = null;
    _device = null;
    _deviceDio.options.headers.remove('Authorization');
    _identityDio.options.headers.remove('Authorization');
  }

  List<Override> _overrides({AuthNotifier? enrolled}) {
    // Pending and attestation use the device token. All other tabs use identity.
    final identityApi = TypedApiClient(dio: DioAdapter(_identityDio));
    return [
      authProvider.overrideWith(
        (ref) =>
            enrolled ??
            AuthNotifier(activate: _activate, clearSession: _clearSession),
      ),
      pendingProvider.overrideWith(
        (ref) => PendingNotifier(dataSource: pendingSource),
      ),
      historyProvider.overrideWith(
        (ref) => HistoryNotifier(
          dataSource: ResolverHistoryDataSource(api: identityApi),
        ),
      ),
      rulesProvider.overrideWith(
        (ref) => RulesNotifier(
          dataSource: ResolverRulesDataSource(api: identityApi),
        ),
      ),
      appsProvider.overrideWith(
        (ref) =>
            AppsNotifier(dataSource: ResolverAppsDataSource(api: identityApi)),
      ),
      attestationServiceProvider.overrideWithValue(attestationService),
      profileDataLoaderProvider.overrideWith(
        (ref) => () async {
          final email = ref.read(authProvider).email;
          final currentId = deviceId;
          final devices = await identityApi.getDevices();
          return ProfileData(
            user: {'email': email, 'resolverUrl': providerOrigin},
            devices: [
              for (final device in devices)
                {...device, 'isCurrent': device['id'] == currentId},
            ],
          );
        },
      ),
    ];
  }

  /// Both UI paths use the production Resolver account contract.
  Widget buildAppForAuth() {
    return ProviderScope(
      overrides: [
        loginProvider.overrideWith((ref) {
          Future<bool> submit(
            String email,
            String password, {
            bool create = false,
          }) async {
            final account = await fixtureAccount(
              e2eResolverUrl,
              email: email,
              password: password,
              create: create,
            );
            if (account == null) return false;
            ref
                .read(authProvider.notifier)
                .login(
                  userId: account.userId,
                  email: account.email,
                  accessToken: account.accessToken,
                );
            return true;
          }

          return LoginNotifier(
            onLogin: submit,
            onRegister:
                (email, password) => submit(email, password, create: true),
          );
        }),
        ..._overrides(),
      ],
      child: const OhppApp(),
    );
  }

  /// Starts with the same fixture that enrolled the device.
  Widget buildAppSignedIn({
    required ResolverSession account,
    required String deviceToken,
  }) {
    if (_device?.deviceToken != deviceToken || account.accessToken.isEmpty) {
      throw StateError(
        'Expected an enrolled device with a published signing key',
      );
    }
    _identityDio.options.headers['Authorization'] =
        'Bearer ${account.accessToken}';
    return ProviderScope(
      overrides: _overrides(enrolled: _EnrolledSession(account, _clearSession)),
      child: const OhppApp(),
    );
  }
}

/// Restore the fixture only after the signing key has been published.
class _EnrolledSession extends AuthNotifier {
  _EnrolledSession(ResolverSession account, Future<void> Function() clear)
    : super(clearSession: clear) {
    state = AuthData(
      state: AuthState.authenticated,
      userId: account.userId,
      email: account.email,
      accessToken: account.accessToken,
    );
  }
}
