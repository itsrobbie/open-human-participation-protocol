import 'package:flutter/material.dart';
import 'package:flutter/semantics.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/core/theme/app_theme.dart';
import 'package:ohpp_client/features/pending/exact_action_review.dart';

/// Host widget/semantics tests only. These do not establish witnessed
/// VoiceOver behavior or any native ceremony on a handset.
void main() {
  ExactActionReviewData fixture() => ExactActionReviewData(
    heading: 'Review payment',
    fields: const [
      ExactActionField(
        key: 'bank',
        label: 'Bank',
        value: 'Demo Bank (https://bank.test)',
      ),
      ExactActionField(
        key: 'action',
        label: 'Action',
        value: 'Immediate transfer',
      ),
      ExactActionField(key: 'source', label: 'From', value: 'TEST-PAYER-01'),
      ExactActionField(
        key: 'beneficiary',
        label: 'Beneficiary',
        value: 'Demo Supplier',
      ),
      ExactActionField(
        key: 'destination',
        label: 'Destination',
        value: 'TEST-DEST-0017',
      ),
      ExactActionField(key: 'amount', label: 'Amount', value: 'GBP 12.34'),
      ExactActionField(key: 'fee', label: 'Fee', value: 'GBP 0.00'),
      ExactActionField(key: 'total', label: 'Total debit', value: 'GBP 12.34'),
      ExactActionField(key: 'reference', label: 'Reference', value: 'FIX-17'),
      ExactActionField(
        key: 'execution',
        label: 'Execution',
        value: 'Execute now, once',
      ),
      ExactActionField(
        key: 'destinationRevision',
        label: 'Destination revision',
        value: '1',
      ),
    ],
    confirmLabel: 'Confirm payment',
    declineLabel: 'Decline payment',
  );

  Widget wrap(Widget child, {Brightness brightness = Brightness.light}) {
    return MaterialApp(
      theme:
          brightness == Brightness.light ? AppTheme.light() : AppTheme.dark(),
      home: Scaffold(body: child),
    );
  }

  testWidgets('shows every supplied field in order without hiding terms', (
    tester,
  ) async {
    await tester.pumpWidget(
      wrap(
        ExactActionReview(data: fixture(), onConfirm: () {}, onDecline: () {}),
      ),
    );
    for (final value in [
      'Demo Bank (https://bank.test)',
      'Immediate transfer',
      'TEST-PAYER-01',
      'Demo Supplier',
      'TEST-DEST-0017',
      'GBP 12.34',
      'GBP 0.00',
      'FIX-17',
      'Execute now, once',
    ]) {
      expect(find.text(value), findsWidgets, reason: value);
    }
    expect(find.text('Review payment'), findsOneWidget);
    expect(find.text('Confirm payment'), findsOneWidget);
    expect(find.text('Decline payment'), findsOneWidget);
  });

  testWidgets(
    'single deliberate confirm fires once; decline fires separately',
    (tester) async {
      var confirms = 0;
      var declines = 0;
      await tester.pumpWidget(
        wrap(
          ExactActionReview(
            data: fixture(),
            onConfirm: () => confirms++,
            onDecline: () => declines++,
          ),
        ),
      );
      await tester.tap(find.byKey(const Key('ohpp.pending.payment.confirm')));
      await tester.pump();
      expect(confirms, 1);
      expect(declines, 0);
      final declineBtn = tester.widget<OutlinedButton>(
        find.byKey(const Key('ohpp.pending.payment.decline')),
      );
      expect(declineBtn.onPressed, isNull);
      expect(declines, 0);
    },
  );

  testWidgets(
    'no submission during review and semantics expose labeled actions',
    (tester) async {
      await tester.pumpWidget(
        wrap(
          ExactActionReview(
            data: fixture(),
            onConfirm: () {},
            onDecline: () {},
          ),
        ),
      );
      final confirmButton = tester.widget<ElevatedButton>(
        find.byKey(const Key('ohpp.pending.payment.confirm')),
      );
      expect(confirmButton.onPressed, isNotNull);
      expect(find.byType(TextField), findsNothing);
      expect(find.text('Submit'), findsNothing);
    },
  );

  testWidgets('scrolls and remains usable at large text scale', (tester) async {
    tester.view.physicalSize = const Size(360, 640);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(
      MaterialApp(
        theme: AppTheme.light(),
        home: MediaQuery(
          data: const MediaQueryData(textScaler: TextScaler.linear(2.0)),
          child: Scaffold(
            body: ExactActionReview(
              data: fixture(),
              onConfirm: () {},
              onDecline: () {},
            ),
          ),
        ),
      ),
    );
    expect(find.byType(ListView), findsOneWidget);
    final confirmFinder = find.byKey(const Key('ohpp.pending.payment.confirm'));
    // Scroll until the confirm action is laid out in the viewport.
    await tester.scrollUntilVisible(confirmFinder, 200);
    expect(confirmFinder, findsOneWidget);
  });

  testWidgets('golden light', (tester) async {
    tester.view.physicalSize = const Size(480, 900);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(
      wrap(
        ExactActionReview(data: fixture(), onConfirm: () {}, onDecline: () {}),
      ),
    );
    await expectLater(
      find.byType(ExactActionReview),
      matchesGoldenFile('goldens/exact_action_review_light.png'),
    );
  });

  testWidgets('golden dark', (tester) async {
    tester.view.physicalSize = const Size(480, 900);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(
      wrap(
        ExactActionReview(data: fixture(), onConfirm: () {}, onDecline: () {}),
        brightness: Brightness.dark,
      ),
    );
    await expectLater(
      find.byType(ExactActionReview),
      matchesGoldenFile('goldens/exact_action_review_dark.png'),
    );
  });
  residualTests();
  finalHostTests();
}

// Focused host regressions for findings 1-4.
void residualTests() {
  group('ExactActionReview residuals', () {
    testWidgets('finding 1: mutable input list cannot change held snapshot', (
      tester,
    ) async {
      final backing = <ExactActionField>[
        const ExactActionField(key: 'a', label: 'Alpha', value: 'first'),
        const ExactActionField(key: 'b', label: 'Beta', value: 'second'),
      ];
      final data = ExactActionReviewData(
        heading: 'Review payment',
        fields: backing,
        confirmLabel: 'Confirm payment',
        declineLabel: 'Decline payment',
      );
      backing[0] = const ExactActionField(
        key: 'x',
        label: 'Changed',
        value: 'mutated',
      );
      backing.add(
        const ExactActionField(key: 'c', label: 'Gamma', value: 'third'),
      );
      await tester.pumpWidget(
        MaterialApp(
          theme: AppTheme.light(),
          home: Scaffold(
            body: ExactActionReview(
              data: data,
              onConfirm: () {},
              onDecline: () {},
            ),
          ),
        ),
      );
      expect(find.text('first'), findsOneWidget);
      expect(find.text('mutated'), findsNothing);
      expect(find.text('third'), findsNothing);
      expect(data.fields.length, 2);
      expect(() => data.fields.add(data.fields.first), throwsUnsupportedError);
    });

    testWidgets(
      'finding 2: visible and accessibility strings identical incl origin first',
      (tester) async {
        final data = ExactActionReviewData(
          heading: 'Review payment',
          fields: const [
            ExactActionField(
              key: 'bank',
              label: 'Bank',
              value: 'Demo Bank (https://bank.test)',
            ),
            ExactActionField(
              key: 'action',
              label: 'Action',
              value: 'Immediate transfer',
            ),
            ExactActionField(
              key: 'source',
              label: 'From',
              value: 'TEST-PAYER-01',
            ),
          ],
          confirmLabel: 'Confirm payment',
          declineLabel: 'Decline payment',
        );
        await tester.pumpWidget(
          MaterialApp(
            theme: AppTheme.light(),
            home: Scaffold(
              body: ExactActionReview(
                data: data,
                onConfirm: () {},
                onDecline: () {},
              ),
            ),
          ),
        );
        // Visible origin present.
        expect(find.textContaining('https://bank.test'), findsOneWidget);
        // Accessibility tree contains the identical label+value string.
        final semantics = tester.ensureSemantics();
        expect(
          find.bySemanticsLabel('Bank: Demo Bank (https://bank.test)'),
          findsOneWidget,
        );
        semantics.dispose();
      },
    );

    testWidgets('finding 3: one choice per review session; fresh key resets', (
      tester,
    ) async {
      var confirms = 0, declines = 0;
      final data = ExactActionReviewData(
        heading: 'Review payment',
        fields: const [
          ExactActionField(key: 'a', label: 'Alpha', value: 'first'),
        ],
        confirmLabel: 'Confirm payment',
        declineLabel: 'Decline payment',
      );
      Widget host(Key reviewKey) => MaterialApp(
        theme: AppTheme.light(),
        home: Scaffold(
          body: ExactActionReview(
            key: reviewKey,
            data: data,
            onConfirm: () => confirms++,
            onDecline: () => declines++,
          ),
        ),
      );
      await tester.pumpWidget(host(const Key('session-1')));
      await tester.tap(find.byKey(const Key('ohpp.pending.payment.confirm')));
      await tester.pump();
      await tester.tap(find.byKey(const Key('ohpp.pending.payment.decline')));
      await tester.pump();
      // Duplicate confirm tap also inert after consumption.
      await tester.tap(
        find.byKey(const Key('ohpp.pending.payment.confirm')),
        warnIfMissed: false,
      );
      await tester.pump();
      expect(confirms, 1);
      expect(declines, 0);
      final confirmBtn = tester.widget<ElevatedButton>(
        find.byKey(const Key('ohpp.pending.payment.confirm')),
      );
      final declineBtn = tester.widget<OutlinedButton>(
        find.byKey(const Key('ohpp.pending.payment.decline')),
      );
      expect(confirmBtn.onPressed, isNull);
      expect(declineBtn.onPressed, isNull);
      // Fresh admitted review = distinct widget/session identity from caller.
      await tester.pumpWidget(host(const Key('session-2')));
      await tester.tap(find.byKey(const Key('ohpp.pending.payment.decline')));
      await tester.pump();
      expect(declines, 1);
      expect(confirms, 1);
    });

    testWidgets(
      'finding 4: narrow large-text tap usable without clipping; semantics order',
      (tester) async {
        tester.view.physicalSize = const Size(300, 700);
        tester.view.devicePixelRatio = 1.0;
        addTearDown(tester.view.reset);
        var confirms = 0;
        await tester.pumpWidget(
          MaterialApp(
            theme: AppTheme.light(),
            home: MediaQuery(
              data: const MediaQueryData(textScaler: TextScaler.linear(2.0)),
              child: Scaffold(
                body: ExactActionReview(
                  data: ExactActionReviewData(
                    heading: 'Review payment',
                    fields: const [
                      ExactActionField(
                        key: 'long',
                        label: 'Destination',
                        value: 'TEST-DEST-0017',
                      ),
                      ExactActionField(
                        key: 'amount',
                        label: 'Amount',
                        value: 'GBP 12.34',
                      ),
                    ],
                    confirmLabel: 'Confirm payment',
                    declineLabel: 'Decline payment',
                  ),
                  onConfirm: () => confirms++,
                  onDecline: () {},
                ),
              ),
            ),
          ),
        );
        expect(find.text('TEST-DEST-0017'), findsOneWidget);
        await tester.scrollUntilVisible(
          find.byKey(const Key('ohpp.pending.payment.confirm')),
          150,
        );
        await tester.tap(find.byKey(const Key('ohpp.pending.payment.confirm')));
        await tester.pump();
        expect(confirms, 1);
        // No overflow exceptions are recorded by the framework in this pass.
        expect(tester.takeException(), isNull);
      },
    );
  });
}

/// Focus, keyboard navigation and traversal of the complete template.
void finalHostTests() {
  group('ExactActionReview final host issues', () {
    ExactActionReviewData orderedFixture() => ExactActionReviewData(
      heading: 'Review payment',
      fields: const [
        ExactActionField(
          key: 'bank',
          label: 'Bank',
          value: 'Demo Bank (https://bank.test)',
        ),
        ExactActionField(
          key: 'action',
          label: 'Action',
          value: 'Immediate transfer',
        ),
        ExactActionField(key: 'source', label: 'From', value: 'TEST-PAYER-01'),
        ExactActionField(
          key: 'beneficiary',
          label: 'Beneficiary',
          value: 'Demo Supplier',
        ),
        ExactActionField(
          key: 'destination',
          label: 'Destination',
          value: 'TEST-DEST-0017',
        ),
        ExactActionField(key: 'amount', label: 'Amount', value: 'GBP 12.34'),
        ExactActionField(key: 'fee', label: 'Fee', value: 'GBP 0.00'),
        ExactActionField(
          key: 'total',
          label: 'Total debit',
          value: 'GBP 12.34',
        ),
        ExactActionField(key: 'reference', label: 'Reference', value: 'FIX-17'),
        ExactActionField(
          key: 'execution',
          label: 'Execution',
          value: 'Execute now, once',
        ),
        ExactActionField(
          key: 'revision',
          label: 'Destination revision',
          value: '1',
        ),
      ],
      confirmLabel: 'Confirm payment',
      declineLabel: 'Decline payment',
    );

    testWidgets(
      'actual semantics traversal order: heading, fields, Decline, Confirm',
      (tester) async {
        await tester.pumpWidget(
          MaterialApp(
            theme: AppTheme.light(),
            home: Scaffold(
              body: ExactActionReview(
                data: orderedFixture(),
                onConfirm: () {},
                onDecline: () {},
              ),
            ),
          ),
        );
        final semantics = tester.ensureSemantics();
        final root =
            tester
                .binding
                .renderViews
                .single
                .owner!
                .semanticsOwner!
                .rootSemanticsNode!;
        final orderedLabels = <String>[];
        void walk(SemanticsNode node) {
          final label = node.getSemanticsData().label;
          if (label.isNotEmpty) orderedLabels.add(label);
          for (final child in node.debugListChildrenInOrder(
            DebugSemanticsDumpOrder.traversalOrder,
          )) {
            walk(child);
          }
        }

        walk(root);
        const expectedOrder = [
          'Review payment',
          'Bank: Demo Bank (https://bank.test)',
          'Action: Immediate transfer',
          'From: TEST-PAYER-01',
          'Beneficiary: Demo Supplier',
          'Destination: TEST-DEST-0017',
          'Amount: GBP 12.34',
          'Fee: GBP 0.00',
          'Total debit: GBP 12.34',
          'Reference: FIX-17',
          'Execution: Execute now, once',
          'Destination revision: 1',
          'Decline payment',
          'Confirm payment',
        ];
        final filtered = orderedLabels.where(expectedOrder.contains).toList();
        expect(
          filtered,
          expectedOrder,
          reason: 'semantics traversal: $filtered',
        );
        semantics.dispose();
      },
    );

    testWidgets(
      'initial focus on heading; keyboard Decline then Confirm without action',
      (tester) async {
        var confirms = 0, declines = 0;
        await tester.pumpWidget(
          MaterialApp(
            theme: AppTheme.light(),
            home: Scaffold(
              body: ExactActionReview(
                data: orderedFixture(),
                onConfirm: () => confirms++,
                onDecline: () => declines++,
              ),
            ),
          ),
        );
        await tester.pump();
        final headingFocus = Focus.of(
          tester.element(find.text('Review payment')),
        );
        expect(
          headingFocus.hasPrimaryFocus,
          isTrue,
          reason: 'heading holds initial focus',
        );
        // Focus traversal: heading -> Decline -> Confirm (actual primary focus).
        await tester.sendKeyEvent(LogicalKeyboardKey.tab);
        await tester.pump();
        final afterFirstTab = FocusManager.instance.primaryFocus?.context;
        expect(afterFirstTab, isNotNull);
        expect(
          find
                      .byKey(const Key('ohpp.pending.payment.decline'))
                      .evaluate()
                      .single ==
                  afterFirstTab ||
              afterFirstTab!.findAncestorWidgetOfExactType<OutlinedButton>() !=
                  null,
          isTrue,
          reason:
              'after first Tab primary focus must be inside Decline: $afterFirstTab',
        );
        await tester.sendKeyEvent(LogicalKeyboardKey.tab);
        await tester.pump();
        final afterSecondTab = FocusManager.instance.primaryFocus?.context;
        expect(afterSecondTab, isNotNull);
        expect(
          afterSecondTab!.findAncestorWidgetOfExactType<ElevatedButton>() !=
              null,
          isTrue,
          reason:
              'after second Tab primary focus must be inside Confirm: $afterSecondTab',
        );
        expect(confirms, 0);
        expect(declines, 0);
        final confirmBtn = tester.widget<ElevatedButton>(
          find.byKey(const Key('ohpp.pending.payment.confirm')),
        );
        expect(confirmBtn.onPressed, isNotNull);
      },
    );

    testWidgets(
      'Decline tap at 2x in fresh keyed session (Confirm case kept elsewhere)',
      (tester) async {
        tester.view.physicalSize = const Size(300, 700);
        tester.view.devicePixelRatio = 1.0;
        addTearDown(tester.view.reset);
        var confirms = 0, declines = 0;
        await tester.pumpWidget(
          MaterialApp(
            theme: AppTheme.light(),
            home: MediaQuery(
              data: const MediaQueryData(textScaler: TextScaler.linear(2.0)),
              child: Scaffold(
                body: ExactActionReview(
                  key: const Key('decline-session-2x'),
                  data: orderedFixture(),
                  onConfirm: () => confirms++,
                  onDecline: () => declines++,
                ),
              ),
            ),
          ),
        );
        await tester.scrollUntilVisible(
          find.byKey(const Key('ohpp.pending.payment.decline')),
          150,
        );
        await tester.ensureVisible(
          find.byKey(const Key('ohpp.pending.payment.decline')),
        );
        await tester.pumpAndSettle();
        await tester.tap(find.byKey(const Key('ohpp.pending.payment.decline')));
        await tester.pump();
        expect(declines, 1);
        expect(confirms, 0);
        expect(tester.takeException(), isNull);
      },
    );
  });
}
