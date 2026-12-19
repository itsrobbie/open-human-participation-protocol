import 'package:dio/dio.dart';
import 'package:ohpp_client/core/api/resolver_auth.dart';

/// Select the local Alternate fixture alongside its E2E_RESOLVER_URL.
const _alternate = bool.fromEnvironment('E2E_ALTERNATE');
const e2eTestEmail = _alternate ? 'guest@example.test' : 'demo@ohpp.dev';
const e2eTestPassword = _alternate ? 'guest' : 'demo';

Future<ResolverSession?> fixtureAccount(
  String resolverUrl, {
  String email = e2eTestEmail,
  String password = e2eTestPassword,
  bool create = false,
}) async {
  final dio = Dio();
  try {
    return await ResolverAuth(
      dio,
      resolverUrl,
    ).authenticate(email, password, create: create);
  } finally {
    dio.close();
  }
}
