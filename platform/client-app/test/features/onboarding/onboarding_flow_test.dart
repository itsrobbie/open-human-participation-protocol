import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/core/theme/app_theme.dart';
import 'package:ohpp_client/features/onboarding/onboarding_flow.dart';
import 'package:ohpp_client/shared/providers/telemetry_provider.dart';

import '../../support/phone_golden.dart';

void main() {
  bool onboardingCompleted = false;

  Widget buildOnboarding() {
    onboardingCompleted = false;
    return ProviderScope(
      child: MaterialApp(
        debugShowCheckedModeBanner: false,
        theme: AppTheme.light(),
        home: OnboardingFlow(
          onCreate: () {},
          onComplete: () => onboardingCompleted = true,
        ),
      ),
    );
  }

  group('OnboardingFlow', () {
    testWidgets(
      'Welcome shows the signal and keeps account choices reachable at large text',
      (tester) async {
        tester.view.devicePixelRatio = 1;
        tester.view.physicalSize = const Size(320, 568);
        tester.platformDispatcher.textScaleFactorTestValue = 2;
        addTearDown(tester.view.reset);
        addTearDown(tester.platformDispatcher.clearTextScaleFactorTestValue);
        await tester.pumpWidget(buildOnboarding());
        expect(
          find.byKey(const Key('onboarding-create')).hitTestable(),
          findsOneWidget,
        );
        expect(
          find.byKey(const Key('onboarding-login')).hitTestable(),
          findsOneWidget,
        );
        expect(find.byKey(const Key('human-signal')), findsOneWidget);
      },
    );

    testWidgets('Onboarding_CompletesAllScreens_NavigatesToLogin', (
      tester,
    ) async {
      await tester.pumpWidget(buildOnboarding());

      // Page 1 (Welcome)
      expect(find.byKey(const Key('onboarding-welcome')), findsOneWidget);

      // Navigate through all pages
      await tester.tap(find.byKey(const Key('onboarding-next')));
      await tester.pumpAndSettle();
      expect(find.byKey(const Key('onboarding-how-it-works')), findsOneWidget);

      await tester.tap(find.byKey(const Key('onboarding-next')));
      await tester.pumpAndSettle();
      expect(find.byKey(const Key('onboarding-security')), findsOneWidget);

      await tester.tap(find.byKey(const Key('onboarding-next')));
      await tester.pumpAndSettle();
      expect(find.byKey(const Key('onboarding-get-started')), findsOneWidget);

      // Tap "Log In" button
      await tester.tap(find.byKey(const Key('onboarding-login')));
      await tester.pumpAndSettle();

      expect(onboardingCompleted, isTrue);
    });

    testWidgets('Onboarding_BackButton_NavigatesBack', (tester) async {
      await tester.pumpWidget(buildOnboarding());

      // Go forward
      await tester.tap(find.byKey(const Key('onboarding-next')));
      await tester.pumpAndSettle();
      expect(find.byKey(const Key('onboarding-how-it-works')), findsOneWidget);

      // Go back
      await tester.tap(find.byKey(const Key('onboarding-back')));
      await tester.pumpAndSettle();
      expect(find.byKey(const Key('onboarding-welcome')), findsOneWidget);
    });

    testWidgets('Onboarding_DoesNotAssumeConsent', (tester) async {
      await tester.pumpWidget(buildOnboarding());

      // Navigate to end and complete
      for (var i = 0; i < 3; i++) {
        await tester.tap(find.byKey(const Key('onboarding-next')));
        await tester.pumpAndSettle();
      }
      await tester.tap(find.byKey(const Key('onboarding-login')));
      await tester.pumpAndSettle();

      // Completing guidance must not imply consent.
      final container = ProviderScope.containerOf(
        tester.element(find.byType(OnboardingFlow)),
      );
      expect(container.read(telemetryConsentProvider), isFalse);
    });
  });

  group('Golden tests - onboarding', () {
    phoneGoldens();

    testWidgets('onboarding_welcome_light', (tester) async {
      await tester.pumpWidget(buildOnboarding());

      await expectLater(
        find.byType(MaterialApp),
        matchesGoldenFile('goldens/onboarding_welcome_light.png'),
      );
    });

    testWidgets('onboarding_how_it_works_light', (tester) async {
      await tester.pumpWidget(buildOnboarding());
      await tester.tap(find.byKey(const Key('onboarding-next')));
      await tester.pumpAndSettle();

      await expectLater(
        find.byType(MaterialApp),
        matchesGoldenFile('goldens/onboarding_how_it_works_light.png'),
      );
    });

    testWidgets('onboarding_security_light', (tester) async {
      await tester.pumpWidget(buildOnboarding());
      for (var i = 0; i < 2; i++) {
        await tester.tap(find.byKey(const Key('onboarding-next')));
        await tester.pumpAndSettle();
      }

      await expectLater(
        find.byType(MaterialApp),
        matchesGoldenFile('goldens/onboarding_security_light.png'),
      );
    });

    testWidgets('onboarding_get_started_light', (tester) async {
      await tester.pumpWidget(buildOnboarding());
      for (var i = 0; i < 3; i++) {
        await tester.tap(find.byKey(const Key('onboarding-next')));
        await tester.pumpAndSettle();
      }

      await expectLater(
        find.byType(MaterialApp),
        matchesGoldenFile('goldens/onboarding_get_started_light.png'),
      );
    });
  });
}
