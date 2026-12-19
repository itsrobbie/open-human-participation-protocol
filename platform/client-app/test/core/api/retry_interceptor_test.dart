import 'package:dio/dio.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/core/api/api_exceptions.dart';
import 'package:ohpp_client/core/api/auth_interceptor.dart';
import 'package:ohpp_client/core/api/dio_adapter.dart';
import 'package:ohpp_client/core/api/resolver_api_client.dart';
import 'package:ohpp_client/core/api/typed_api_client.dart';

void main() {
  group('RetryInterceptor', () {
    test(
      'lost answer and failed consent each send once, reads still retry',
      () async {
        final dio = Dio();
        final calls = <String>[];
        dio.interceptors.add(RetryInterceptor(dio: dio, maxRetries: 1));
        dio.interceptors.add(
          InterceptorsWrapper(
            onRequest: (o, h) {
              calls.add(o.method);
              if (o.method == 'GET' && o.extra['retryCount'] == 1) {
                h.resolve(Response(requestOptions: o, data: []));
                return;
              }
              h.reject(
                o.path.endsWith('attestations')
                    ? DioException(
                      requestOptions: o,
                      type: DioExceptionType.receiveTimeout,
                    )
                    : DioException.badResponse(
                      statusCode: 503,
                      requestOptions: o,
                      response: Response(requestOptions: o, statusCode: 503),
                    ),
                true,
              );
            },
          ),
        );
        final api = TypedApiClient(dio: DioAdapter(dio));
        await expectLater(
          api.submitAttestation(
            requestId: 'r',
            attestationPayload: 'signed',
            deviceSignature: 'proof',
          ),
          throwsA(isA<ApiTimeoutException>()),
        );
        await api.getPendingRequests();
        await expectLater(
          api.processChallenge('link'),
          throwsA(isA<ServerException>()),
        );
        expect(calls, ['POST', 'GET', 'GET', 'POST']);
      },
    );

    test('can be constructed with default max retries', () {
      final dio = Dio();
      final interceptor = RetryInterceptor(dio: dio);

      expect(interceptor, isNotNull);
      expect(interceptor.maxRetries, equals(3));
    });

    test('can be constructed with custom max retries', () {
      final dio = Dio();
      final interceptor = RetryInterceptor(dio: dio, maxRetries: 5);

      expect(interceptor.maxRetries, equals(5));
    });
  });

  group('ResolverApiClient', () {
    test('configures base URL correctly', () {
      // Verify construction doesn't throw
      // (actual HTTP calls tested in integration tests)
      expect(
        () => ResolverApiClient(
          baseUrl: 'http://localhost:5000',
          authInterceptor: AuthInterceptor(
            storage: const FlutterSecureStorage(),
            refreshUrl: 'http://localhost:5050/api/auth/refresh',
            onSessionExpired: () {},
          ),
        ),
        returnsNormally,
      );
    });
  });
}
