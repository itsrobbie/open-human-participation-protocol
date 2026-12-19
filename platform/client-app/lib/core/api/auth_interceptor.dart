import 'package:dio/dio.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';

bool isSafeRead(RequestOptions request) =>
    request.method == 'GET' || request.method == 'HEAD';

/// Identity refresh goes through the Resolver, never the identity provider.
class AuthInterceptor extends Interceptor {
  final FlutterSecureStorage _storage;
  final Dio _transport;
  final String refreshUrl;
  final void Function() onSessionExpired;
  final void Function()? onDeviceRejected;

  AuthInterceptor({
    required FlutterSecureStorage storage,
    required this.refreshUrl,
    required this.onSessionExpired,
    this.onDeviceRejected,
    Dio? transport,
  }) : _storage = storage,
       _transport = transport ?? Dio();

  static const _sessionKey = 'ohpp.session';
  Object? _session = Object();
  Future<String?>? _refresh;
  bool _writing = false;

  /// Invalidate immediately. Only a keychain write already underway must
  /// finish before deletion. A pending network reply cannot delay sign-out.
  Future<void> endSession() async {
    _session = null;
    final pendingWrite = _writing ? _refresh : null;
    _refresh = null;
    _writing = false;
    await pendingWrite;
  }

  void startSession() {
    _session = Object();
    _refresh = null;
  }

  bool _current(RequestOptions request) =>
      _session != null && identical(request.extra[_sessionKey], _session);

  DioException _stale(RequestOptions request) =>
      DioException(requestOptions: request, type: DioExceptionType.cancel);

  bool _isDeviceScoped(String path) => path.contains('/api/devices/me');

  @override
  Future<void> onRequest(
    RequestOptions options,
    RequestInterceptorHandler handler,
  ) async {
    // Dio reuses the original options on retry, including after backoff.
    options.extra[_sessionKey] ??= _session;
    if (!_current(options)) return handler.reject(_stale(options));
    final token =
        _isDeviceScoped(options.path)
            ? await _storage.read(key: 'ohpp_device_token')
            : await validToken();
    if (!_current(options)) return handler.reject(_stale(options));
    if (token != null) {
      options.headers['Authorization'] = 'Bearer $token';
    } else {
      options.headers.remove('Authorization');
    }
    handler.next(options);
  }

  @override
  void onResponse(
    Response<dynamic> response,
    ResponseInterceptorHandler handler,
  ) {
    final request = response.requestOptions;
    if (!_current(request)) return handler.reject(_stale(request));
    handler.next(response);
  }

  @override
  Future<void> onError(
    DioException err,
    ErrorInterceptorHandler handler,
  ) async {
    final request = err.requestOptions;
    if (!_current(request)) return handler.reject(_stale(request));
    if (err.response?.statusCode != 401) return handler.next(err);
    if (_isDeviceScoped(request.path)) {
      final current = await _storage.read(key: 'ohpp_device_token');
      if (_current(request) &&
          request.headers['Authorization'] ==
              (current == null ? null : 'Bearer $current')) {
        onDeviceRejected?.call();
      }
      return handler.next(err);
    }
    final token = await _refreshToken(_session!);
    if (!_current(request)) return handler.reject(_stale(request));
    if (token == null) {
      onSessionExpired();
      return handler.next(err);
    }
    if (!isSafeRead(request)) return handler.next(err);
    request.headers['Authorization'] = 'Bearer $token';
    try {
      final response = await _transport.fetch<dynamic>(request);
      if (!_current(request)) return handler.reject(_stale(request));
      handler.resolve(response);
    } on DioException catch (retryErr) {
      handler.next(_current(request) ? retryErr : _stale(request));
    }
  }

  /// Setup and repair use the same expiry window as identity requests.
  Future<String?> validToken() async {
    final session = _session;
    if (session == null) return null;
    final expiry = DateTime.tryParse(
      await _storage.read(key: 'token_expires_at') ?? '',
    );
    if (session != _session) return null;
    if (_refresh != null ||
        (expiry != null && expiry.difference(DateTime.now()).inSeconds < 60)) {
      return _refreshToken(session);
    }
    final token = await _storage.read(key: 'access_token');
    return session == _session ? token : null;
  }

  Future<String?> _refreshToken(Object session) =>
      _refresh ??= _renew(session).whenComplete(() {
        if (session == _session) _refresh = null;
      });

  Future<String?> _renew(Object session) async {
    try {
      final refreshToken = await _storage.read(key: 'refresh_token');
      if (refreshToken == null || session != _session) return null;
      final response = await _transport.post<Map<String, dynamic>>(
        refreshUrl,
        options: Options(contentType: 'application/json'),
        data: {'refreshToken': refreshToken},
      );
      final data = response.data;
      if (session != _session || response.statusCode != 200 || data == null) {
        return null;
      }
      final access = data['accessToken'] as String;
      final rotated = data['refreshToken'] as String?;
      final seconds = (data['expiresInSeconds'] as num?)?.toInt() ?? 300;
      final expiry = DateTime.now().toUtc().add(Duration(seconds: seconds));
      _writing = true;
      await Future.wait([
        _storage.write(key: 'access_token', value: access),
        if (rotated != null)
          _storage.write(key: 'refresh_token', value: rotated),
        _storage.write(
          key: 'token_expires_at',
          value: expiry.toIso8601String(),
        ),
      ]);
      return session == _session ? access : null;
    } catch (_) {
      return null;
    } finally {
      if (session == _session) _writing = false;
    }
  }
}
