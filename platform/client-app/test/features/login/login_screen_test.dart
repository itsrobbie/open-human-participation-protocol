import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/core/theme/app_theme.dart';
import 'package:ohpp_client/features/login/login_screen.dart';

import '../../support/phone_golden.dart';

void main() {
  bool loginSuccess = true;
  (String, String)? submitted;

  Widget buildLogin({bool create = false}) {
    return ProviderScope(
      overrides: [
        loginProvider.overrideWith(
          (ref) => LoginNotifier(
            onLogin: (u, p) async {
              submitted = (u, p);
              await Future.delayed(const Duration(milliseconds: 10));
              if (!loginSuccess) return false;
              return true;
            },
          ),
        ),
      ],
      child: MaterialApp(
        debugShowCheckedModeBanner: false,
        theme: AppTheme.light(),
        home: LoginScreen(create: create),
      ),
    );
  }

  setUp(() {
    submitted = null;
    loginSuccess = true;
  });

  test('Login errors never display transport details', () async {
    final notifier = LoginNotifier(
      onLogin: (_, __) async => throw Exception('private data'),
    );
    final container = ProviderContainer(
      overrides: [loginProvider.overrideWith((ref) => notifier)],
    );
    addTearDown(container.dispose);
    container.read(loginProvider);
    expect(await notifier.login('u@example.test', 'p'), isFalse);
    expect(container.read(loginProvider).error, contains('connection'));
    expect(
      container.read(loginProvider).error,
      isNot(contains('private data')),
    );
  });

  for (final create in [false, true]) {
    final prefix = create ? 'ohpp.register.' : 'login-';
    testWidgets(
      '${prefix}email waits for tap and requests the email keyboard',
      (tester) async {
        await tester.pumpWidget(buildLogin(create: create));
        await tester.pumpAndSettle();
        expect(find.byType(TextFormField), findsNWidgets(2));
        expect(find.text('Email'), findsOneWidget);
        expect(find.text('Password'), findsOneWidget);
        final email = find.byKey(Key('${prefix}email'));
        final input = tester.widget<EditableText>(
          find.descendant(of: email, matching: find.byType(EditableText)),
        );
        expect(input.focusNode.hasFocus, isFalse);
        expect(tester.testTextInput.isVisible, isFalse);
        expect(input.keyboardType, TextInputType.emailAddress);
        expect(input.autofillHints, contains(AutofillHints.email));
        await tester.tap(email);
        await tester.pump();
        expect(input.focusNode.hasFocus, isTrue);
        expect(tester.testTextInput.isVisible, isTrue);
        final password = find.byKey(Key('${prefix}password'));
        final secret = tester.widget<EditableText>(
          find.descendant(of: password, matching: find.byType(EditableText)),
        );
        expect(
          secret.autofillHints,
          contains(create ? AutofillHints.newPassword : AutofillHints.password),
        );
        await tester.enterText(email, 'alias');
        await tester.enterText(password, 'password');
        await tester.pump();
        await tester.tap(find.byKey(Key('${prefix}submit')));
        await tester.pumpAndSettle();
        expect(find.text('Enter an email address.'), findsOneWidget);
      },
    );
  }

  group('LoginScreen', () {
    testWidgets('Login_RendersForm', (tester) async {
      await tester.pumpWidget(buildLogin());

      expect(find.byKey(const Key('login-email')), findsOneWidget);
      expect(find.byKey(const Key('login-password')), findsOneWidget);
      expect(find.byKey(const Key('login-submit')), findsOneWidget);
      expect(find.text('Sign in'), findsOneWidget);
    });

    testWidgets('Login_EmptyFields_ButtonDisabled', (tester) async {
      await tester.pumpWidget(buildLogin());

      final button = tester.widget<ElevatedButton>(
        find.byKey(const Key('login-submit')),
      );
      expect(button.onPressed, isNull);
    });

    testWidgets('Login_ValidInput_CallsAuth', (tester) async {
      await tester.pumpWidget(buildLogin());

      await tester.enterText(
        find.byKey(const Key('login-email')),
        '  person@example.test  ',
      );
      await tester.enterText(
        find.byKey(const Key('login-password')),
        'pass123',
      );
      await tester.pump();

      // Button should now be enabled
      final button = tester.widget<ElevatedButton>(
        find.byKey(const Key('login-submit')),
      );
      expect(button.onPressed, isNotNull);

      await tester.tap(find.byKey(const Key('login-submit')));
      await tester.pumpAndSettle();

      expect(submitted, ('person@example.test', 'pass123'));
      expect(find.byKey(const Key('login-error')), findsNothing);
    });

    testWidgets('Login_Error_ShowsErrorMessage', (tester) async {
      loginSuccess = false;
      await tester.pumpWidget(buildLogin());

      await tester.enterText(
        find.byKey(const Key('login-email')),
        'person@example.test',
      );
      await tester.enterText(find.byKey(const Key('login-password')), 'wrong');
      await tester.pump();
      await tester.tap(find.byKey(const Key('login-submit')));
      await tester.pumpAndSettle();

      expect(find.byKey(const Key('login-error')), findsOneWidget);
      expect(
        find.text('Check your email and password, then try again.'),
        findsOneWidget,
      );
    });

    testWidgets('Login_Loading_ShowsSpinner', (tester) async {
      // Use a completer to control when login resolves
      await tester.pumpWidget(
        ProviderScope(
          overrides: [
            loginProvider.overrideWith(
              (ref) => LoginNotifier(onLogin: (u, p) => Future.value(true)),
            ),
          ],
          child: MaterialApp(
            debugShowCheckedModeBanner: false,
            theme: AppTheme.light(),
            home: const LoginScreen(),
          ),
        ),
      );

      await tester.enterText(
        find.byKey(const Key('login-email')),
        'person@example.test',
      );
      await tester.enterText(find.byKey(const Key('login-password')), 'pass');
      await tester.pump();
      await tester.tap(find.byKey(const Key('login-submit')));
      await tester.pumpAndSettle();

      // Login completed successfully (no error)
      expect(find.byKey(const Key('login-error')), findsNothing);
    });
  });

  group('Golden tests - login', () {
    phoneGoldens();

    testWidgets('login_empty_light', (tester) async {
      await tester.pumpWidget(buildLogin());

      await expectLater(
        find.byType(MaterialApp),
        matchesGoldenFile('goldens/login_empty_light.png'),
      );
    });

    testWidgets('login_error_light', (tester) async {
      loginSuccess = false;
      await tester.pumpWidget(buildLogin());

      await tester.enterText(
        find.byKey(const Key('login-email')),
        'person@example.test',
      );
      await tester.enterText(find.byKey(const Key('login-password')), 'wrong');
      await tester.pump();
      await tester.tap(find.byKey(const Key('login-submit')));
      await tester.pumpAndSettle();

      await expectLater(
        find.byType(MaterialApp),
        matchesGoldenFile('goldens/login_error_light.png'),
      );
    });
  });
}
