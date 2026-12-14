import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/features/pending/pending_screen.dart';
import 'package:ohpp_client/features/pending/strict_review_channel.dart';

const _values = {
  'bank': 'Demo Bank (https://bank.test)',
  'action': 'Immediate transfer',
  'source': 'TEST-PAYER-01',
  'beneficiary': 'Demo Supplier',
  'destination': 'TEST-DEST-0017',
  'amount': 'GBP 12.34',
  'fee': 'GBP 0.00',
  'total': 'GBP 12.34',
  'reference': 'FIX-17',
  'execution': 'Execute now, once',
  'destinationRevision': '1',
};

class _PendingDriver {
  final WidgetTester tester;
  final calls = <String>[];
  final watch = Completer<Object?>();
  Completer<Object?>? opening;
  String cancelStatus = 'cancelled';
  final confirm = Completer<Object?>();
  final fields = [
    for (final item in _values.entries) {'key': item.key, 'value': item.value},
  ];

  _PendingDriver(this.tester);

  Future<void> show() async {
    final messenger = tester.binding.defaultBinaryMessenger;
    const channel = StrictReviewBridge.defaultChannel;
    messenger.setMockMethodCallHandler(channel, (call) async {
      calls.add(call.method);
      if (call.method == 'pending') {
        expect(call.arguments, isNull);
        return 'local';
      }
      expect(call.arguments, {'handle': 'local'});
      switch (call.method) {
        case 'open':
          if (opening != null) return opening!.future;
          return {'handle': 'local', 'status': 'review', 'fields': fields};
        case 'confirm':
          return confirm.future;
        case 'watch':
          return watch.future;
        case 'outcome':
          return {'handle': 'local', 'status': 'posted'};
        case 'decline':
          return {'handle': 'local', 'status': 'declined'};
        case 'back':
        case 'cancel':
          return {'handle': 'local', 'status': cancelStatus};
        default:
          fail('Unexpected method ${call.method}');
      }
    });
    addTearDown(() => messenger.setMockMethodCallHandler(channel, null));
    await tester.pumpWidget(
      const ProviderScope(
        child: MaterialApp(home: PendingScreen(strictReview: true)),
      ),
    );
    await tester.pumpAndSettle();
  }

  Future<void> choose(String choice) async {
    final control = find.byKey(Key('ohpp.pending.payment.$choice'));
    await tester.scrollUntilVisible(control, 120);
    await tester.ensureVisible(control);
    await tester.pumpAndSettle();
    await tester.tap(control);
    await tester.pumpAndSettle();
  }
}

void main() {
  testWidgets('Delayed Begin expiry stays specific and non-actionable', (
    tester,
  ) async {
    final driver = _PendingDriver(tester)..opening = Completer<Object?>();
    await driver.show();
    driver.opening!.complete({'handle': 'local', 'status': 'expired'});
    await tester.pumpAndSettle();
    expect(find.textContaining('expired'), findsOneWidget);
    expect(find.byKey(const Key('ohpp.pending.payment.confirm')), findsNothing);
  });

  testWidgets('Back during submit preserves uncertainty and offers recovery', (
    tester,
  ) async {
    final driver = _PendingDriver(tester)..cancelStatus = 'unknown';
    await driver.show();
    await driver.choose('confirm');
    await tester.tap(find.byKey(const Key('ohpp.pending.payment.back')));
    await tester.pumpAndSettle();
    expect(find.textContaining('unknown'), findsOneWidget);
    expect(
      find.byKey(const Key('ohpp.pending.payment.recover')),
      findsOneWidget,
    );
  });

  testWidgets('Back cancels the review without a payment choice', (
    tester,
  ) async {
    final driver = _PendingDriver(tester);
    await driver.show();
    await tester.tap(find.byKey(const Key('ohpp.pending.payment.back')));
    await tester.pumpAndSettle();
    expect(driver.calls, ['pending', 'open', 'watch', 'back']);
    expect(find.textContaining('left'), findsOneWidget);
  });

  testWidgets('Revocation while waiting for Confirm removes the handoff', (
    tester,
  ) async {
    final driver = _PendingDriver(tester);
    await driver.show();
    await driver.choose('confirm');
    driver.watch.complete({'handle': 'local', 'status': 'revoked'});
    await tester.pumpAndSettle();
    driver.confirm.complete({'handle': 'local', 'status': 'checking'});
    await tester.pumpAndSettle();
    expect(find.textContaining('revoked'), findsOneWidget);
  });

  testWidgets('Pending presents native terms, then reports checking only', (
    tester,
  ) async {
    final driver = _PendingDriver(tester);
    await driver.show();
    expect(find.bySemanticsLabel('Fee: GBP 0.00'), findsOneWidget);
    await driver.choose('confirm');
    expect(find.textContaining('passcode'), findsOneWidget);
    driver.confirm.complete({'handle': 'local', 'status': 'checking'});
    await tester.pumpAndSettle();
    expect(find.textContaining('Checking payment'), findsOneWidget);
    expect(driver.calls, ['pending', 'open', 'watch', 'confirm']);
    await tester.tap(find.byKey(const Key('ohpp.pending.payment.recover')));
    await tester.pumpAndSettle();
    expect(driver.calls.last, 'outcome');
    expect(find.textContaining('posted'), findsOneWidget);
  });

  testWidgets('Decline uses the distinct native choice', (tester) async {
    final driver = _PendingDriver(tester);
    await driver.show();
    await driver.choose('decline');
    expect(driver.calls.last, 'decline');
    expect(find.textContaining('declined'), findsOneWidget);
  });

  testWidgets('Leaving pending cancels and fences the late reply', (
    tester,
  ) async {
    final driver = _PendingDriver(tester);
    await driver.show();
    await driver.choose('confirm');
    await tester.pumpWidget(const SizedBox());
    driver.confirm.complete({'handle': 'local', 'status': 'checking'});
    await tester.pumpAndSettle();
    expect(driver.calls.last, 'cancel');
    expect(tester.takeException(), isNull);
  });

  testWidgets('Expired review loses actions and focuses status', (
    tester,
  ) async {
    final driver = _PendingDriver(tester);
    await driver.show();
    driver.watch.complete({'handle': 'local', 'status': 'expired'});
    await tester.pumpAndSettle();
    expect(find.byKey(const Key('ohpp.pending.payment.confirm')), findsNothing);
    final status = tester.element(
      find.byKey(const Key('ohpp.pending.payment.status')),
    );
    expect(Focus.of(status).hasPrimaryFocus, isTrue);
  });

  testWidgets('Missing terms retire the handle without a legacy request', (
    tester,
  ) async {
    final driver = _PendingDriver(tester)..fields.removeAt(6);
    await driver.show();
    expect(driver.calls, ['pending', 'open', 'cancel']);
    expect(find.byKey(const Key('pending-list')), findsNothing);
  });
}
