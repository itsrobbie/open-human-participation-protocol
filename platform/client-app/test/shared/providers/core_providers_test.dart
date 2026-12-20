import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/shared/providers/appearance_provider.dart';
import 'package:ohpp_client/shared/providers/auth_provider.dart';
import 'package:ohpp_client/shared/providers/connectivity_provider.dart';
import 'package:ohpp_client/shared/providers/telemetry_provider.dart';

void main() {
  group('authProvider', () {
    test(
      'repair obtains a fresh identity and never falls back to expired login',
      () async {
        final used = <String>[];
        String? current = 'login';
        final notifier = AuthNotifier(
          validToken: () async => current,
          activate: (token) async {
            used.add(token);
            return true;
          },
        );
        addTearDown(notifier.dispose);
        notifier.login(
          userId: 'Sam',
          email: 'sam@example.test',
          accessToken: 'login',
        );
        await notifier.activate();
        notifier.requireRepair();
        current = null;
        await notifier.activate();
        expect(notifier.isAuthenticated, isFalse);
        current = 'refreshed';
        await notifier.activate();
        expect(used, ['login', 'refreshed']);
        expect(notifier.isAuthenticated, isTrue);
      },
    );

    test(
      'failed setup stays closed, retry is single-flight and revocation requires repair',
      () async {
        final result = Completer<bool>();
        var calls = 0;
        final notifier = AuthNotifier(
          activate: (token) async {
            expect(token, 'token');
            if (++calls == 1) throw Exception('key unavailable');
            return result.future;
          },
        );
        final container = ProviderContainer(
          overrides: [authProvider.overrideWith((ref) => notifier)],
        );
        addTearDown(container.dispose);
        container.read(authProvider);
        notifier.login(
          userId: 'user',
          email: 'user@example.test',
          accessToken: 'token',
        );
        expect(calls, 0);
        await notifier.activate();
        expect(container.read(authProvider).state, AuthState.repair);
        final retry = notifier.activate();
        await notifier.activate();
        expect(calls, 2);
        expect(notifier.isAuthenticated, isFalse);
        result.complete(true);
        await retry;
        expect(notifier.isAuthenticated, isTrue);
        notifier.requireRepair();
        expect(container.read(authProvider).state, AuthState.repair);
      },
    );
    test('a refused publication never enables answering', () async {
      final notifier = AuthNotifier(activate: (_) async => false);
      final container = ProviderContainer(
        overrides: [authProvider.overrideWith((ref) => notifier)],
      );
      addTearDown(container.dispose);
      container.read(authProvider);
      notifier.login(
        userId: 'user',
        email: 'user@example.test',
        accessToken: 'token',
      );
      await notifier.activate();
      expect(container.read(authProvider).state, AuthState.repair);
    });

    test('authProvider_Login_RequiresSetup', () {
      final container = ProviderContainer();
      addTearDown(container.dispose);

      container
          .read(authProvider.notifier)
          .login(
            userId: 'user-1',
            email: 'user-1@example.test',
            accessToken: 'token-abc',
          );

      final state = container.read(authProvider);
      expect(state.state, equals(AuthState.setup));
      expect(state.userId, equals('user-1'));
      expect(state.accessToken, equals('token-abc'));
    });

    test('authProvider_Logout_EmitsUnauthenticated', () {
      final container = ProviderContainer();
      addTearDown(container.dispose);

      container
          .read(authProvider.notifier)
          .login(userId: 'u', email: 'u@example.test', accessToken: 't');
      container.read(authProvider.notifier).logout();

      final state = container.read(authProvider);
      expect(state.state, equals(AuthState.unauthenticated));
      expect(state.userId, isNull);
      expect(state.email, isNull);
    });

    test('authProvider_TokenRefresh_UpdatesSilently', () {
      final container = ProviderContainer();
      addTearDown(container.dispose);

      container
          .read(authProvider.notifier)
          .login(userId: 'u', email: 'u@example.test', accessToken: 'old');
      container.read(authProvider.notifier).refreshToken('new_token');

      final state = container.read(authProvider);
      expect(state.state, equals(AuthState.setup));
      expect(state.accessToken, equals('new_token'));
      expect(state.email, 'u@example.test');
      expect(state.userId, equals('u')); // Unchanged
    });
  });

  group('connectivityProvider', () {
    test('connectivityProvider_Online_EmitsOnline', () {
      final controller = StreamController<ConnectivityState>();
      final container = ProviderContainer(
        overrides: [
          connectivityProvider.overrideWith(
            (ref) => ConnectivityNotifier(stream: controller.stream),
          ),
        ],
      );
      addTearDown(() {
        container.dispose();
        controller.close();
      });

      // Default is online
      expect(
        container.read(connectivityProvider),
        equals(ConnectivityState.online),
      );
    });

    test('connectivityProvider_Offline_EmitsOffline', () {
      final container = ProviderContainer();
      addTearDown(container.dispose);

      container.read(connectivityProvider.notifier).setOffline();

      expect(
        container.read(connectivityProvider),
        equals(ConnectivityState.offline),
      );
    });
  });

  group('appearanceProvider', () {
    test('appearanceProvider_ChangeTheme_Persists', () {
      final container = ProviderContainer();
      addTearDown(container.dispose);

      container.read(appearanceProvider.notifier).setThemeMode(ThemeMode.dark);

      expect(
        container.read(appearanceProvider).themeMode,
        equals(ThemeMode.dark),
      );
    });

    test('appearanceProvider_DefaultIsSystem', () {
      final container = ProviderContainer();
      addTearDown(container.dispose);

      expect(
        container.read(appearanceProvider).themeMode,
        equals(ThemeMode.system),
      );
    });
  });

  group('telemetryProvider', () {
    test('telemetryProvider_OptOut_StopsAnalytics', () {
      final container = ProviderContainer();
      addTearDown(container.dispose);

      container.read(telemetryConsentProvider.notifier).optIn();
      expect(container.read(telemetryConsentProvider), isTrue);

      container.read(telemetryConsentProvider.notifier).optOut();
      expect(container.read(telemetryConsentProvider), isFalse);
    });

    test('telemetryProvider_DefaultNotConsented', () {
      final container = ProviderContainer();
      addTearDown(container.dispose);

      expect(container.read(telemetryConsentProvider), isFalse);
    });
  });
}
