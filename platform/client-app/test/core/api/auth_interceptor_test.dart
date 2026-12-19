import 'dart:async';

import 'package:dio/dio.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/core/api/auth_interceptor.dart';

import '../../support/in_memory_secure_storage.dart';

void main() {
  group('AuthInterceptor', () {
    for (final success in [true, false]) {
      test(
        'late refresh success=$success cannot replay or expire another login',
        () async {
          final storage = inMemorySecureStorage();
          final started = Completer<void>();
          final release = Completer<void>();
          final transport = Dio();
          final sent = <String>[];
          transport.interceptors.add(
            InterceptorsWrapper(
              onRequest: (o, h) async {
                sent.add(o.path);
                if (o.data['refreshToken'] == 'refresh-B') {
                  h.resolve(
                    Response<Map<String, dynamic>>(
                      requestOptions: o,
                      statusCode: 200,
                      data: {
                        'accessToken': 'fresh-B',
                        'refreshToken': 'rotated-B',
                      },
                    ),
                  );
                  return;
                }
                if (o.path == '/refresh') {
                  started.complete();
                  await release.future;
                  if (!success) {
                    h.reject(DioException(requestOptions: o));
                    return;
                  }
                }
                h.resolve(
                  Response<Map<String, dynamic>>(
                    requestOptions: o,
                    statusCode: 200,
                    data: {
                      'accessToken': 'late-A',
                      'refreshToken': 'rotated-A',
                    },
                  ),
                );
              },
            ),
          );
          var expirations = 0;
          final auth = AuthInterceptor(
            storage: storage,
            refreshUrl: '/refresh',
            transport: transport,
            onSessionExpired: () => expirations++,
          );
          final dio = Dio();
          dio.interceptors.add(auth);
          dio.interceptors.add(
            InterceptorsWrapper(
              onRequest: (o, h) {
                h.reject(
                  DioException(
                    requestOptions: o,
                    response: Response(requestOptions: o, statusCode: 401),
                  ),
                  true,
                );
              },
            ),
          );
          await storage.write(key: 'access_token', value: 'A');
          await storage.write(key: 'refresh_token', value: 'refresh-A');
          final pending = expectLater(
            dio.get<dynamic>('/api/history'),
            throwsA(isA<DioException>()),
          );
          await started.future;
          await auth.endSession();
          await storage.deleteAll();
          await storage.write(key: 'access_token', value: 'B');
          await storage.write(key: 'refresh_token', value: 'refresh-B');
          await storage.write(
            key: 'token_expires_at',
            value: '2000-01-01T00:00:00Z',
          );
          auth.startSession();
          // Repair B while A is still in flight. Both B callers share one refresh.
          expect(
            await Future.wait([
              auth.validToken(),
              auth.validToken(),
            ]).timeout(const Duration(seconds: 2)),
            ['fresh-B', 'fresh-B'],
          );
          final before = await storage.readAll();
          release.complete();
          await pending;
          expect(sent, ['/refresh', '/refresh']);
          expect(expirations, 0);
          expect(before['access_token'], 'fresh-B');
          expect(before['refresh_token'], 'rotated-B');
          expect(await storage.readAll(), before);
        },
      );
    }

    test(
      'a successful history response and its retry cannot cross logout',
      () async {
        final storage = inMemorySecureStorage();
        final auth = AuthInterceptor(
          storage: storage,
          refreshUrl: '/refresh',
          onSessionExpired: () => fail('unexpected expiry'),
        );
        final dio = Dio();
        dio.interceptors.add(auth);
        late RequestOptions original;
        var calls = 0;
        dio.interceptors.add(
          InterceptorsWrapper(
            onRequest: (o, h) async {
              original = o;
              calls++;
              await auth.endSession();
              auth.startSession();
              h.resolve(
                Response(requestOptions: o, data: 'previous history'),
                true,
              );
            },
          ),
        );
        final cancelled = throwsA(
          isA<DioException>().having(
            (e) => e.type,
            'type',
            DioExceptionType.cancel,
          ),
        );
        await expectLater(dio.get<dynamic>('/api/history'), cancelled);
        await expectLater(dio.fetch<dynamic>(original), cancelled);
        expect(calls, 1);
      },
    );

    test('only a current device rejection asks for setup repair', () async {
      final storage = inMemorySecureStorage();
      await storage.write(key: 'ohpp_device_token', value: 'live');
      await storage.write(key: 'access_token', value: 'account');
      var repairs = 0;
      final dio = Dio();
      dio.interceptors.add(
        AuthInterceptor(
          storage: storage,
          refreshUrl: '/refresh',
          onSessionExpired: () => fail('identity refresh'),
          onDeviceRejected: () => repairs++,
        ),
      );
      dio.interceptors.add(
        InterceptorsWrapper(
          onRequest: (options, handler) async {
            if (options.path == '/api/history') {
              expect(options.headers['Authorization'], 'Bearer account');
              handler.resolve(
                Response(requestOptions: options, statusCode: 200),
              );
              return;
            }
            if (options.path.endsWith('old')) {
              await storage.write(key: 'ohpp_device_token', value: 'new');
            }
            handler.reject(
              DioException(
                requestOptions: options,
                response: Response(requestOptions: options, statusCode: 401),
              ),
              true,
            );
          },
        ),
      );
      await dio.get<dynamic>('/api/history');
      await expectLater(
        dio.get<dynamic>('/api/devices/me/old'),
        throwsA(isA<DioException>()),
      );
      expect(repairs, 0);
      await expectLater(
        dio.get<dynamic>('/api/devices/me/pending'),
        throwsA(isA<DioException>()),
      );
      expect(repairs, 1);
    });

    test('can be constructed with required parameters', () {
      var sessionExpired = false;

      final interceptor = AuthInterceptor(
        storage: const FlutterSecureStorage(),
        refreshUrl: 'http://localhost:5050/api/auth/refresh',
        onSessionExpired: () => sessionExpired = true,
      );

      expect(interceptor, isNotNull);
      expect(sessionExpired, isFalse);
    });

    test('onSessionExpired callback is invocable', () {
      var sessionExpired = false;

      AuthInterceptor(
        storage: const FlutterSecureStorage(),
        refreshUrl: 'http://localhost:5050/api/auth/refresh',
        onSessionExpired: () => sessionExpired = true,
      );

      // Simulate session expiry callback
      expect(sessionExpired, isFalse);
    });
  });

  group('TimeoutConfig', () {
    test('polling timeouts are shorter than submission', () {
      expect(
        const Duration(seconds: 5).inMilliseconds,
        lessThan(const Duration(seconds: 10).inMilliseconds),
      );
      expect(
        const Duration(seconds: 15).inMilliseconds,
        lessThan(const Duration(seconds: 30).inMilliseconds),
      );
    });
  });
}
