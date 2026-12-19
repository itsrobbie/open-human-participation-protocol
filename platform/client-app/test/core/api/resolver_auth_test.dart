import 'package:dio/dio.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/core/api/resolver_auth.dart';

void main() {
  for (final create in [false, true]) {
    test('broker sends only email and password, create=$create', () async {
      final dio = Dio();
      addTearDown(dio.close);
      RequestOptions? captured;
      final body = <String, dynamic>{
        'accessToken': 'token',
        'userId': 'subject-7',
      };
      dio.interceptors.add(
        InterceptorsWrapper(
          onRequest: (req, handler) {
            captured = req;
            handler.resolve(
              Response(
                requestOptions: req,
                statusCode: create ? 201 : 200,
                data: body,
              ),
            );
          },
        ),
      );
      const email = 'guest@example.test';
      Future<ResolverSession?> submit() => ResolverAuth(
        dio,
        'https://provider.test',
      ).authenticate(' $email ', ' secret ', create: create);
      expect(
        await ResolverAuth(
          dio,
          'https://provider.test',
        ).authenticate('alias', 'p', create: create),
        isNull,
      );
      expect(captured, isNull);
      final result = await submit();
      final request = captured!;
      expect(request.method, 'POST');
      expect(
        request.uri.path,
        create ? '/api/auth/register' : '/api/auth/login',
      );
      expect(request.data, {'email': email, 'password': ' secret '});
      expect(result!.userId, 'subject-7');
      expect(result.email, email);
      expect(result.accessToken, 'token');
      body.remove('userId');
      expect(await submit(), isNull);
      body['userId'] = '  ';
      expect(await submit(), isNull);
      body['userId'] = 'subject-7';
      body['accessToken'] = '';
      expect(await submit(), isNull);
    });
  }
}
