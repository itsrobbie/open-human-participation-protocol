import 'package:dio/dio.dart';

/// The email labels the local session. The Resolver supplies the subject.
class ResolverSession {
  const ResolverSession({
    required this.userId,
    required this.email,
    required this.accessToken,
    this.refreshToken,
    required this.expiresInSeconds,
  });

  final String userId;
  final String email;
  final String accessToken;
  final String? refreshToken;
  final int expiresInSeconds;
}

/// Account requests use the unauthenticated transport, without bearer replay.
class ResolverAuth {
  const ResolverAuth(this._transport, this._baseUrl);
  static bool validEmail(String value) =>
      RegExp(r'^[^@\s]+@[^@\s]+$').hasMatch(value.trim());

  final Dio _transport;
  final String _baseUrl;

  Future<ResolverSession?> authenticate(
    String email,
    String password, {
    bool create = false,
  }) async {
    final address = email.trim();
    if (!validEmail(address) || password.isEmpty) return null;
    final action = create ? 'register' : 'login';
    final response = await _transport.post<Map<String, dynamic>>(
      '$_baseUrl/api/auth/$action',
      options: Options(
        contentType: Headers.jsonContentType,
        followRedirects: false,
        validateStatus: (status) => status != null && status < 500,
      ),
      data: {'email': address, 'password': password},
    );
    if (response.statusCode != 200 && !(create && response.statusCode == 201)) {
      return null;
    }
    final data = response.data;
    final subject = data?['userId'];
    final token = data?['accessToken'];
    if (subject is! String ||
        subject.trim().isEmpty ||
        token is! String ||
        token.trim().isEmpty) {
      return null;
    }
    return ResolverSession(
      userId: subject,
      email: address,
      accessToken: token,
      refreshToken: data?['refreshToken'] as String?,
      expiresInSeconds: (data?['expiresInSeconds'] as num?)?.toInt() ?? 300,
    );
  }
}
