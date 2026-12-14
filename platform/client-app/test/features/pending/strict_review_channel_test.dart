import 'dart:async';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/features/pending/strict_review_channel.dart';

/// Host mock-channel tests only. No native prompt, key, or device is used.
/// The bridge accepts only an opaque process-local handle; there is no
/// API that supplies signing bytes, keys, or a trust-activating flag.
void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  const channel = MethodChannel('dev.ohpp/strict-review/v1');
  final messenger =
      TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger;
  final calls = <MethodCall>[];

  tearDown(() {
    messenger.setMockMethodCallHandler(channel, null);
    calls.clear();
  });

  test('absent native handler declines safely without throwing', () async {
    final bridge = StrictReviewBridge(channel: channel);
    final result = await bridge.confirm(const StrictSessionHandle('h1'));
    expect(result, StrictReviewOutcome.unavailable);
    expect(calls, isEmpty);
  });

  test('typed confirm returns status correlated to the exact handle', () async {
    messenger.setMockMethodCallHandler(channel, (call) async {
      calls.add(call);
      if (call.method == 'confirm') {
        return {'handle': 'h1', 'status': 'checking'};
      }
      return null;
    });
    final bridge = StrictReviewBridge(channel: channel);
    final result = await bridge.confirm(const StrictSessionHandle('h1'));
    expect(result, StrictReviewOutcome.checking);
    expect(calls.single.method, 'confirm');
    expect(calls.single.arguments, {'handle': 'h1'});
    // No raw signing bytes or keys ever cross this boundary.
    expect(calls.single.arguments.toString(), isNot(contains('signingBytes')));
  });

  test(
    'wrong or stale handle refuses; malformed replies refuse safely',
    () async {
      messenger.setMockMethodCallHandler(channel, (call) async {
        return {
          'handle': 'other-handle',
          'status': 'signed',
          'signature': List<int>.filled(64, 1),
        };
      });
      final bridge = StrictReviewBridge(channel: channel);
      expect(
        await bridge.confirm(const StrictSessionHandle('h1')),
        StrictReviewOutcome.refused,
      );

      messenger.setMockMethodCallHandler(
        channel,
        (call) async => {
          'handle': 'h1',
          'status': 'signed',
          'signature': [1, 2, 3],
        },
      );
      expect(
        await bridge.confirm(const StrictSessionHandle('h1')),
        StrictReviewOutcome.refused,
      );

      messenger.setMockMethodCallHandler(channel, (call) async => 'junk');
      expect(
        await bridge.confirm(const StrictSessionHandle('h1')),
        StrictReviewOutcome.refused,
      );
    },
  );

  test(
    'explicit cancel forwards handle; native terminal maps distinctly',
    () async {
      messenger.setMockMethodCallHandler(channel, (call) async {
        calls.add(call);
        if (call.method == 'cancel') {
          return {'handle': 'h1', 'status': 'cancelled'};
        }
        return null;
      });
      final bridge = StrictReviewBridge(channel: channel);
      expect(
        await bridge.cancel(const StrictSessionHandle('h1')),
        StrictReviewOutcome.cancelled,
      );
      expect(calls.single.method, 'cancel');
      expect(calls.single.arguments, {'handle': 'h1'});
    },
  );

  test('late completion after cancel is stale and refused', () async {
    messenger.setMockMethodCallHandler(channel, (call) async {
      if (call.method == 'confirm') {
        return {
          'handle': 'h1',
          'status': 'signed',
          'signature': List<int>.filled(64, 9),
        };
      }
      return {'handle': 'h1', 'status': 'cancelled'};
    });
    final bridge = StrictReviewBridge(channel: channel);
    const handle = StrictSessionHandle('h1');
    expect(await bridge.cancel(handle), StrictReviewOutcome.cancelled);
    bridge.invalidate(handle);
    expect(await bridge.confirm(handle), StrictReviewOutcome.refused);
  });

  test(
    'no native signature or unverified posting status crosses the boundary',
    () async {
      final bridge = StrictReviewBridge(channel: channel);
      for (final payload in [
        {'status': 'signed', 'signature': Uint8List(64)},
        {'status': 'checking', 'extra': true},
        {'status': 'posted'},
        {'status': 'declined'},
      ]) {
        messenger.setMockMethodCallHandler(
          channel,
          (c) async => {'handle': 'h1', ...payload},
        );
        expect(
          await bridge.confirm(const StrictSessionHandle('h1')),
          StrictReviewOutcome.refused,
        );
      }
    },
  );

  test('cancel rejects signatures and fences in-flight confirm', () async {
    final bridge = StrictReviewBridge(channel: channel);
    final completer = Completer<Object?>();
    messenger.setMockMethodCallHandler(channel, (call) async {
      if (call.method == 'confirm') return completer.future;
      return {
        'handle': 'h1',
        'status': 'cancelled',
        'signature': Uint8List(64),
      };
    });
    const handle = StrictSessionHandle('h1');
    final pending = bridge.confirm(handle);
    expect(await bridge.cancel(handle), StrictReviewOutcome.refused);
    completer.complete({'handle': 'h1', 'status': 'checking'});
    expect(await pending, StrictReviewOutcome.refused);
  });
}
