import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';

import 'package:ohpp_client/core/api/resolver_auth.dart';
import 'package:ohpp_client/core/theme/brand.dart';
import 'package:ohpp_client/shared/providers/auth_provider.dart';

typedef LoginCallback = Future<bool> Function(String email, String password);

/// State for the login form.
class LoginState {
  final bool isLoading;
  final String? error;

  const LoginState({this.isLoading = false, this.error});
}

class LoginNotifier extends StateNotifier<LoginState> {
  final LoginCallback _onLogin;
  final LoginCallback? _onRegister;

  LoginNotifier({required LoginCallback onLogin, LoginCallback? onRegister})
    : _onLogin = onLogin,
      _onRegister = onRegister,
      super(const LoginState());

  void clearError() {
    if (state.error != null) state = const LoginState();
  }

  Future<bool> login(String email, String password) => _run(
    () => _onLogin(email, password),
    'Check your email and password, then try again.',
  );

  Future<bool> register(String email, String password) => _run(
    () => _onRegister?.call(email, password) ?? Future.value(false),
    'Could not create your account. Check your details or sign in if you already have one.',
  );

  Future<bool> _run(Future<bool> Function() submit, String rejected) async {
    if (state.isLoading) return false;
    state = const LoginState(isLoading: true);
    try {
      final ok = await submit();
      if (mounted) state = LoginState(error: ok ? null : rejected);
      return ok;
    } catch (_) {
      if (mounted) {
        state = const LoginState(
          error:
              'Could not reach your provider. Check your connection and try again.',
        );
      }
      return false;
    }
  }
}

final loginProvider = StateNotifierProvider<LoginNotifier, LoginState>((ref) {
  throw UnimplementedError('Must be overridden');
});

class LoginScreen extends ConsumerStatefulWidget {
  const LoginScreen({super.key, this.create = false});
  final bool create;

  @override
  ConsumerState<LoginScreen> createState() => _LoginScreenState();
}

class _LoginScreenState extends ConsumerState<LoginScreen> {
  final _email = TextEditingController();
  final _password = TextEditingController();
  final _form = GlobalKey<FormState>();
  bool _visible = false;

  bool get _create => widget.create;
  bool get _empty => _email.text.trim().isEmpty || _password.text.isEmpty;

  @override
  void dispose() {
    _email.dispose();
    _password.dispose();
    super.dispose();
  }

  void _switch() {
    ref.read(loginProvider.notifier).clearError();
    context.go(_create ? '/login' : '/register');
  }

  void _submit() {
    if (_empty || !_form.currentState!.validate()) return;
    FocusScope.of(context).unfocus();
    final auth = ref.read(loginProvider.notifier);
    if (_create) {
      auth.register(_email.text.trim(), _password.text);
    } else {
      auth.login(_email.text.trim(), _password.text);
    }
  }

  @override
  Widget build(BuildContext context) {
    final state = ref.watch(loginProvider);
    final busy = state.isLoading;
    final theme = Theme.of(context);
    return Scaffold(
      appBar: AppBar(
        title: const Brand(),
        leading: IconButton(
          key: Key(_create ? 'register-back' : 'login-back'),
          tooltip: _create ? 'Back to sign in' : 'Introduction',
          onPressed:
              busy
                  ? null
                  : () {
                    if (_create) return _switch();
                    ref.read(loginProvider.notifier).clearError();
                    context.go('/onboarding');
                  },
          icon: const Icon(Icons.arrow_back),
        ),
      ),
      body: SafeArea(
        child: Center(
          child: SingleChildScrollView(
            padding: const EdgeInsets.all(20),
            child: ConstrainedBox(
              constraints: const BoxConstraints(maxWidth: 440),
              child: AutofillGroup(
                child: Form(
                  key: _form,
                  onChanged: () {
                    ref.read(loginProvider.notifier).clearError();
                    setState(() {});
                  },
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.stretch,
                    children: [
                      Semantics(
                        header: true,
                        child: Text(
                          _create ? 'Create your account' : 'Welcome back',
                          style: theme.textTheme.headlineMedium,
                        ),
                      ),
                      const SizedBox(height: 8),
                      Text(
                        'Provider · $providerOrigin',
                        style: theme.textTheme.bodyLarge,
                      ),
                      const SizedBox(height: 20),
                      SurfaceCard(
                        child: Column(
                          crossAxisAlignment: CrossAxisAlignment.stretch,
                          children: [
                            TextFormField(
                              key: Key(
                                _create ? 'ohpp.register.email' : 'login-email',
                              ),
                              controller: _email,
                              enabled: !busy,
                              keyboardType: TextInputType.emailAddress,
                              autocorrect: false,
                              enableSuggestions: false,
                              autofillHints: const [AutofillHints.email],
                              decoration: const InputDecoration(
                                labelText: 'Email',
                              ),
                              validator:
                                  (value) =>
                                      ResolverAuth.validEmail(value!)
                                          ? null
                                          : 'Enter an email address.',
                              textInputAction: TextInputAction.next,
                            ),
                            const SizedBox(height: 16),
                            TextFormField(
                              key: Key(
                                _create
                                    ? 'ohpp.register.password'
                                    : 'login-password',
                              ),
                              controller: _password,
                              enabled: !busy,
                              autocorrect: false,
                              enableSuggestions: false,
                              autofillHints: [
                                _create
                                    ? AutofillHints.newPassword
                                    : AutofillHints.password,
                              ],
                              obscureText: !_visible,
                              decoration: InputDecoration(
                                labelText: 'Password',
                                suffixIcon: IconButton(
                                  key: Key(
                                    _create
                                        ? 'ohpp.register.password-toggle'
                                        : 'ohpp.login.password-toggle',
                                  ),
                                  tooltip:
                                      _visible
                                          ? 'Hide password'
                                          : 'Show password',
                                  onPressed:
                                      () =>
                                          setState(() => _visible = !_visible),
                                  icon: Icon(
                                    _visible
                                        ? Icons.visibility_off_outlined
                                        : Icons.visibility_outlined,
                                  ),
                                ),
                              ),
                              onFieldSubmitted: (_) => _submit(),
                            ),
                            if (state.error != null) ...[
                              const SizedBox(height: 16),
                              Semantics(
                                liveRegion: true,
                                child: Text(
                                  state.error!,
                                  key: Key(
                                    _create
                                        ? 'ohpp.register.error'
                                        : 'login-error',
                                  ),
                                  style: TextStyle(
                                    color: theme.colorScheme.error,
                                  ),
                                ),
                              ),
                            ],
                            const SizedBox(height: 20),
                            ElevatedButton(
                              key: Key(
                                _create
                                    ? 'ohpp.register.submit'
                                    : 'login-submit',
                              ),
                              onPressed: busy || _empty ? null : _submit,
                              child:
                                  busy
                                      ? SizedBox.square(
                                        dimension: 20,
                                        key: Key(
                                          _create
                                              ? 'ohpp.register.loading'
                                              : 'login-loading',
                                        ),
                                        child: const CircularProgressIndicator(
                                          strokeWidth: 2,
                                          semanticsLabel: 'Contacting provider',
                                        ),
                                      )
                                      : Text(
                                        _create ? 'Create account' : 'Sign in',
                                      ),
                            ),
                          ],
                        ),
                      ),
                      const SizedBox(height: 8),
                      TextButton(
                        key: Key(
                          _create
                              ? 'ohpp.register.to-login'
                              : 'login-register-link',
                        ),
                        onPressed: busy ? null : _switch,
                        child: Text(
                          _create
                              ? 'Already have an account? Sign in'
                              : 'Create account',
                        ),
                      ),
                      if (!_create)
                        const ExpansionTile(
                          title: Text('Trouble signing in?'),
                          children: [
                            Padding(
                              padding: EdgeInsets.all(16),
                              child: Text(
                                'Check the provider address above. For a forgotten password or lost phone, contact your provider through its usual support channel. Never share your password.',
                              ),
                            ),
                          ],
                        ),
                    ],
                  ),
                ),
              ),
            ),
          ),
        ),
      ),
    );
  }
}
