import 'dart:async';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:ohpp_client/core/device/device_registration_service.dart';

/// Only [authenticated] permits device operations, including background sync.
enum AuthState {
  unauthenticated,
  signingOut,
  signOutFailed,
  checking,
  checkFailed,
  activationFailed,
  revoked,
  changed,
  setup,
  activating,
  repair,
  authenticated,
}

class AuthData {
  final AuthState state;

  /// Stable provider subject. Only [email] labels this account in the UI.
  final String? userId;
  final String? email;
  final String? accessToken;

  const AuthData({
    this.state = AuthState.unauthenticated,
    this.userId,
    this.email,
    this.accessToken,
  });

  AuthData copyWith({AuthState? state, String? accessToken}) => AuthData(
    state: state ?? this.state,
    userId: userId,
    email: email,
    accessToken: accessToken ?? this.accessToken,
  );
}

typedef ResumePhone =
    Future<PhoneResume> Function(String token, bool Function() current);

class AuthNotifier extends StateNotifier<AuthData> {
  final Future<String?> Function()? _validToken;
  final Future<bool> Function(String token)? _activate;
  final Future<void> Function()? _clearSession;

  final ResumePhone? _resume;
  AuthNotifier({
    ResumePhone? resume,
    Future<String?> Function()? validToken,
    Future<bool> Function(String token)? activate,
    Future<void> Function()? clearSession,
  }) : _validToken = validToken,
       _activate = activate,
       _resume = resume,
       _clearSession = clearSession,
       super(const AuthData());

  void login({
    required String userId,
    required String email,
    required String accessToken,
  }) {
    if (state.state == AuthState.signingOut ||
        state.state == AuthState.signOutFailed) {
      return;
    }
    state = AuthData(
      state: _resume == null ? AuthState.setup : AuthState.checking,
      userId: userId,
      email: email,
      accessToken: accessToken,
    );
    if (_resume != null) unawaited(_check(state));
  }

  Future<void> retryCheck() async {
    if (state.state != AuthState.checkFailed &&
        state.state != AuthState.activationFailed) {
      return;
    }
    state = state.copyWith(state: AuthState.checking);
    await _check(state);
  }

  Future<void> _check(AuthData attempt) async {
    bool current() => mounted && identical(state, attempt);
    var next = AuthState.checkFailed;
    try {
      final token =
          _validToken == null ? attempt.accessToken : await _validToken();
      if (!current() || token == null || token.isEmpty) return;
      next = switch (await _resume!(token, current)) {
        PhoneResume.ready => AuthState.authenticated,
        PhoneResume.setup => AuthState.setup,
        PhoneResume.revoked => AuthState.revoked,
        PhoneResume.changed => AuthState.changed,
      };
    } catch (_) {
      // A failed check never grants permission to enroll.
    } finally {
      if (current()) state = attempt.copyWith(state: next);
    }
  }

  Future<void> activate() async {
    if (!const {
      AuthState.setup,
      AuthState.repair,
      AuthState.changed,
      AuthState.revoked,
    }.contains(state.state)) {
      return;
    }
    final attempt = state.copyWith(state: AuthState.activating);
    state = attempt;
    var ready = false;
    try {
      final token =
          _validToken == null ? attempt.accessToken : await _validToken();
      if (!mounted || !identical(state, attempt)) return;
      if (token != null && token.isNotEmpty) {
        ready = await _activate?.call(token) ?? false;
      }
    } catch (_) {
      // Never expose platform errors or key details in the account UI.
    }
    if (mounted && identical(state, attempt)) {
      state = attempt.copyWith(
        state:
            ready
                ? AuthState.authenticated
                : _resume == null
                ? AuthState.repair
                : AuthState.activationFailed,
      );
    }
  }

  void requireRepair() {
    if (!isAuthenticated) return;
    state = state.copyWith(
      state: _resume == null ? AuthState.repair : AuthState.checking,
    );
    if (_resume != null) unawaited(_check(state));
  }

  Future<void> logout() async {
    if (state.state == AuthState.signingOut) return;
    if (_clearSession == null) {
      state = const AuthData();
      return;
    }
    state = const AuthData(state: AuthState.signingOut);
    try {
      await _clearSession();
      // A new session identity keeps old login callbacks stale.
      if (mounted) state = AuthData();
    } catch (_) {
      if (mounted) state = const AuthData(state: AuthState.signOutFailed);
    }
  }

  void refreshToken(String newToken) {
    if (state.userId == null) return;
    state = state.copyWith(accessToken: newToken);
  }

  bool get isAuthenticated => state.state == AuthState.authenticated;
}

final authProvider = StateNotifierProvider<AuthNotifier, AuthData>(
  (ref) => AuthNotifier(),
);

const providerUrl = String.fromEnvironment(
  'RESOLVER_URL',
  defaultValue: 'http://localhost:5050',
);
String get providerOrigin => Uri.parse(providerUrl).origin;
