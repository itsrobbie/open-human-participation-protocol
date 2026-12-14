import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/features/pending/pending_screen.dart';
import 'package:ohpp_client/features/pending/strict_review_channel.dart';

// Invoked by the focused Swift package rehearsal. Only test targets
// participate in this local, network-free request/reply exchange.
void main() {
  testWidgets('Pending reaches the Swift dispatcher and native producer', (
    tester,
  ) async {
    final root = Platform.environment['OHPP_MOBILE_REHEARSAL']!;
    final messenger = tester.binding.defaultBinaryMessenger;
    const channel = StrictReviewBridge.defaultChannel;
    final watch = Completer<Object?>();
    var sequence = 0;
    messenger.setMockMethodCallHandler(channel, (call) async {
      final id = ++sequence;
      final command = File('$root/$id.tmp');
      command.writeAsStringSync(
        jsonEncode({'method': call.method, 'arguments': call.arguments}),
      );
      command.renameSync('$root/$id.in');
      final reply = File('$root/$id.out');
      final timer = Stopwatch()..start();
      while (!reply.existsSync()) {
        if (timer.elapsed > const Duration(seconds: 8)) {
          fail('No Swift reply to ${call.method}');
        }
      }
      final response = jsonDecode(reply.readAsStringSync());
      if (call.method == 'watch') return watch.future;
      if (call.method == 'confirm') {
        watch.complete(response['watch']);
        await Future<void>.value();
        return response['choice'];
      }
      return response;
    });
    addTearDown(() => messenger.setMockMethodCallHandler(channel, null));
    await tester.pumpWidget(
      const ProviderScope(
        child: MaterialApp(home: PendingScreen(strictReview: true)),
      ),
    );
    await tester.pumpAndSettle();
    final confirm = find.byKey(const Key('ohpp.pending.payment.confirm'));
    await tester.scrollUntilVisible(confirm, 120);
    await tester.ensureVisible(confirm);
    await tester.pumpAndSettle();
    await tester.tap(confirm);
    await tester.pumpAndSettle();
    expect(find.textContaining('Checking payment'), findsOneWidget);
    expect(sequence, 4);
  });
}
