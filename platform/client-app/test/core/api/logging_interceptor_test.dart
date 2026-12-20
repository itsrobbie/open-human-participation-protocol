import 'package:dio/dio.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/core/api/logging_interceptor.dart';
import 'package:ohpp_client/core/device/device_registration_service.dart';
import 'package:ohpp_client/core/observability/dev_logger.dart';
import 'package:ohpp_client/shared/providers/pending_provider.dart';

import '../../support/in_memory_secure_storage.dart';

void main() {
  final log = DevLog.instance;
  setUp(() => log.enabled = true);
  tearDown(() {
    log.enabled = false;
    log.clear();
  });

  test('private account data stays out of request summaries', () async {
    final pending = PendingNotifier(dataSource: _Empty());
    addTearDown(pending.dispose);
    await pending.refresh();
    pending.addFromSse({'requestId': 'r', 'summary': 'private@example.test'});
    expect(log.exportText(), isNot(contains('private')));
  });

  testWidgets('private device identifiers stay out of enrollment logs', (
    tester,
  ) async {
    final storage = inMemorySecureStorage();
    await storage.write(
      key: DeviceRegistrationService.keyInstallId,
      value: 'private-install',
    );
    final device = DeviceRegistrationService(
      storage: storage,
      resolverBaseUrl: 'https://provider.test',
    );
    // The widget binding rejects HTTP locally.
    await tester.runAsync(
      () => device.ensureRegistered(identityToken: 'private-token'),
    );
    expect(log.exportText(), isNot(contains('private')));
  });

  test('API logs omit account data in URLs, bodies and errors', () async {
    final dio = Dio();
    addTearDown(dio.close);
    const email = 'private@example.test';
    dio.interceptors.add(LoggingInterceptor());
    dio.interceptors.add(
      InterceptorsWrapper(
        onRequest: (request, handler) {
          final response = Response(
            requestOptions: request,
            statusCode: 400,
            data: {'message': email},
          );
          if (request.method == 'GET') {
            handler.resolve(response, true);
          } else {
            handler.reject(
              DioException(
                requestOptions: request,
                response: response,
                message: email,
              ),
              true,
            );
          }
        },
      ),
    );
    const path = 'https://provider.test/api/users/$email?email=$email';
    await dio.get<dynamic>(path);
    await expectLater(
      dio.post<dynamic>(path, data: {'email': email}),
      throwsA(isA<DioException>()),
    );
    expect(log.exportText(), contains('400'));
    expect(log.exportText(), isNot(contains('private')));
  });
}

class _Empty implements PendingDataSource {
  @override
  List<Map<String, dynamic>> getCached() => [];
  @override
  Future<List<Map<String, dynamic>>> fetchPending() async => [];
}
