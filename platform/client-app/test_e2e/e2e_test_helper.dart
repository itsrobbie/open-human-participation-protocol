import 'dart:convert';
import 'dart:io';

import '../test/support/fixture_account.dart';

/// E2E test helper for Flutter client app.
/// Provides utilities for seeding data and interacting with the real Resolver.
class E2eTestHelper {
  final String resolverUrl;
  final HttpClient _client = HttpClient();

  E2eTestHelper({this.resolverUrl = 'http://localhost:5100'});

  Future<String> getAccessToken() async {
    final account = await fixtureAccount(resolverUrl);
    if (account == null) throw StateError('Resolver rejected the test account');
    return account.accessToken;
  }

  /// Create a participation request via the Resolver API (simulating an app).
  Future<Map<String, dynamic>> createParticipationRequest({
    required String token,
    required String appId,
    String summary = 'E2E test request',
    String type = 'select',
    List<Map<String, String>>? options,
  }) async {
    final request = await _client.postUrl(
      Uri.parse('$resolverUrl/api/participation-requests'),
    );
    request.headers.set('Authorization', 'Bearer $token');
    request.headers.contentType = ContentType.json;
    request.write(jsonEncode({
      'appId': appId,
      'summary': summary,
      'type': type,
      'options': options ?? [
        {'key': 'approve', 'label': 'Approve'},
        {'key': 'deny', 'label': 'Deny'},
      ],
    }));

    final response = await request.close();
    final body = await response.transform(utf8.decoder).join();
    return jsonDecode(body) as Map<String, dynamic>;
  }

  /// Seed a test app registration.
  Future<void> seedAppRegistration({
    required String token,
    required String appId,
    String appName = 'E2E Test App',
  }) async {
    final request = await _client.postUrl(
      Uri.parse('$resolverUrl/api/registrations/seed'),
    );
    request.headers.set('Authorization', 'Bearer $token');
    request.headers.contentType = ContentType.json;
    request.write(jsonEncode({
      'appId': appId,
      'appName': appName,
    }));

    await request.close();
  }

  /// Check resolver health.
  Future<bool> isResolverHealthy() async {
    try {
      final request = await _client.getUrl(Uri.parse('$resolverUrl/health'));
      final response = await request.close();
      return response.statusCode == 200;
    } catch (_) {
      return false;
    }
  }

  void dispose() {
    _client.close();
  }
}
