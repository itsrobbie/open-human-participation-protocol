import 'dart:async';
import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/core/theme/app_theme.dart';
import 'package:ohpp_client/features/pending/pending_screen.dart';
import 'package:ohpp_client/shared/models/attestation.dart';
import 'package:ohpp_client/shared/models/participation_request.dart';
import 'package:ohpp_client/shared/providers/attestation_service_provider.dart';
import 'package:ohpp_client/shared/providers/pending_provider.dart';

void main() {
  Widget buildPending({
    List<Map<String, dynamic>> requests = const [],
    bool isLoading = false,
    String? error,
    int queueCount = 0,
  }) {
    return ProviderScope(
      overrides: [
        pendingProvider.overrideWith((ref) {
          final notifier = PendingNotifier(dataSource: _StaticSource(requests));
          if (queueCount > 0) notifier.updateQueueCount(queueCount);
          return notifier;
        }),
      ],
      child: MaterialApp(theme: AppTheme.light(), home: const PendingScreen()),
    );
  }

  group('PendingScreen', () {
    testWidgets('Retry fetches fresh questions without exposing raw errors', (
      tester,
    ) async {
      final source = _RecoveringSource();
      await tester.pumpWidget(
        ProviderScope(
          overrides: [
            pendingProvider.overrideWith(
              (_) => PendingNotifier(dataSource: source),
            ),
          ],
          child: const MaterialApp(home: PendingScreen()),
        ),
      );
      await tester.pumpAndSettle();
      await tester.tap(find.byKey(const Key('pending-retry')));
      await tester.pumpAndSettle();
      expect(find.text('Visit day?'), findsOneWidget);
      expect(find.textContaining('raw exception'), findsNothing);
    });

    testWidgets(
      'Send is deliberate, single flight and retains the question until recorded',
      (tester) async {
        await tester.binding.setSurfaceSize(const Size(360, 720));
        addTearDown(() => tester.binding.setSurfaceSize(null));
        tester.platformDispatcher.textScaleFactorTestValue = 1.6;
        addTearDown(tester.platformDispatcher.clearTextScaleFactorTestValue);
        final sender = _Sender();
        await tester.pumpWidget(
          ProviderScope(
            overrides: [
              pendingProvider.overrideWith(
                (_) => PendingNotifier(dataSource: _StaticSource([_question])),
              ),
              attestationServiceProvider.overrideWithValue(sender),
            ],
            child: const MaterialApp(home: PendingScreen()),
          ),
        );
        await tester.pumpAndSettle();
        await tester.tap(find.text('Visit day?'));
        await tester.pumpAndSettle();
        await tester.tap(find.text('Friday'));
        await tester.pumpAndSettle();
        expect(sender.answers, isEmpty);
        expect(find.text('Close without answering'), findsOneWidget);
        expect(find.text('Send “Friday” to repairs.test'), findsOneWidget);
        final send = find.byKey(const Key('detail-submit'));
        await tester.ensureVisible(send);
        await tester.tap(send);
        await tester.pump();
        expect(find.text('Sending…'), findsOneWidget);
        expect(find.byKey(const Key('ohpp.pending.card.r1')), findsOneWidget);
        await tester.binding.handlePopRoute();
        await tester.pump();
        expect(find.text('Sending…'), findsOneWidget);
        sender.result.complete(const SubmitResult(success: true));
        await tester.pumpAndSettle();
        expect(sender.answers, ['fri']);
        expect(find.textContaining('History'), findsWidgets);
      },
    );

    testWidgets('Masked draft survives a cancelled check without echoing it', (
      tester,
    ) async {
      final sender = _Sender();
      await tester.pumpWidget(
        ProviderScope(
          overrides: [
            pendingProvider.overrideWith(
              (_) => PendingNotifier(
                dataSource: _StaticSource([
                  {
                    ..._question,
                    'type': 'text',
                    'masked': true,
                    'requiresDevice': true,
                  },
                ]),
              ),
            ),
            attestationServiceProvider.overrideWithValue(sender),
          ],
          child: const MaterialApp(home: PendingScreen()),
        ),
      );
      await tester.pumpAndSettle();
      await tester.tap(find.text('Visit day?'));
      await tester.pumpAndSettle();
      final field = find.byKey(const Key('ohpp.detail.text-field'));
      expect(tester.widget<TextField>(field).obscureText, isTrue);
      await tester.enterText(field, 'Sensitive');
      await tester.pumpAndSettle();
      expect(find.textContaining('Face ID'), findsWidgets);
      final send = find.byKey(const Key('detail-submit'));
      await tester.ensureVisible(send);
      await tester.tap(send);
      sender.result.complete(
        const SubmitResult(success: false, error: 'Authentication cancelled'),
      );
      await tester.pumpAndSettle();
      expect(tester.widget<TextField>(field).controller!.text, 'Sensitive');
      expect(find.textContaining('Nothing sent'), findsOneWidget);
      expect(
        find.descendant(of: send, matching: find.textContaining('Sensitive')),
        findsNothing,
      );
    });

    testWidgets('Unknown delivery requires a status check before retry', (
      tester,
    ) async {
      final sender = _Sender();
      final source = _RecoveringSource()..attempts = 1;
      await tester.pumpWidget(
        ProviderScope(
          overrides: [
            pendingProvider.overrideWith(
              (_) => PendingNotifier(dataSource: source),
            ),
            attestationServiceProvider.overrideWithValue(sender),
          ],
          child: const MaterialApp(home: PendingScreen()),
        ),
      );
      await tester.pumpAndSettle();
      await tester.tap(find.text('Visit day?'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('Friday'));
      await tester.pumpAndSettle();
      final send = find.byKey(const Key('detail-submit'));
      await tester.ensureVisible(send);
      await tester.tap(send);
      sender.result.complete(
        const SubmitResult(success: false, error: 'No network connection'),
      );
      await tester.pumpAndSettle();
      expect(find.textContaining('r1'), findsOneWidget);
      expect(send, findsNothing);
      final check = find.text('Check status');
      await tester.ensureVisible(check);
      await tester.tap(check);
      await tester.pumpAndSettle();
      expect(source.attempts, 3);
      expect(find.text('Send “Friday” to repairs.test'), findsOneWidget);
      expect(sender.answers, ['fri']);
    });

    testWidgets(
      'A withdrawn question closes answer controls without claiming resolution',
      (tester) async {
        await tester.pumpWidget(buildPending(requests: [_question]));
        await tester.pumpAndSettle();
        await tester.tap(find.text('Visit day?'));
        await tester.pumpAndSettle();
        final context = tester.element(find.byType(PendingScreen));
        ProviderScope.containerOf(
          context,
          listen: false,
        ).read(pendingProvider.notifier).removeById('r1');
        await tester.pumpAndSettle();
        expect(find.byKey(const Key('detail-submit')), findsNothing);
        expect(find.text('Already resolved'), findsNothing);
        expect(find.textContaining('no longer available'), findsOneWidget);
      },
    );

    testWidgets('Pending_WithRequests_ShowsCards', (tester) async {
      await tester.pumpWidget(
        buildPending(
          requests: [
            {
              'requestId': 'r1',
              'appId': 'pizza.test',
              'summary': 'Approve order',
              'type': 'select',
            },
            {
              'requestId': 'r2',
              'appId': 'bank.test',
              'summary': 'Transfer \$100',
              'type': 'select',
            },
          ],
        ),
      );
      await tester.pumpAndSettle();

      expect(find.byKey(const Key('ohpp.pending.card.r1')), findsOneWidget);
      expect(find.byKey(const Key('ohpp.pending.card.r2')), findsOneWidget);
      expect(find.text('Approve order'), findsOneWidget);
      expect(find.text('Transfer \$100'), findsOneWidget);
    });

    testWidgets('Pending_Empty_ShowsEmptyState', (tester) async {
      await tester.pumpWidget(buildPending());
      await tester.pumpAndSettle();

      expect(find.byKey(const Key('pending-empty')), findsOneWidget);
      expect(find.text('No questions waiting'), findsOneWidget);
    });

    testWidgets('Pending_QueueBadge_ShowsCount', (tester) async {
      await tester.pumpWidget(buildPending(queueCount: 3));
      await tester.pumpAndSettle();

      expect(find.byKey(const Key('pending-queue-badge')), findsOneWidget);
      expect(find.text('3'), findsOneWidget);
    });

    testWidgets('Pending_UrgentRequest_ShowsBadge', (tester) async {
      final urgentExpiry =
          DateTime.now()
              .toUtc()
              .add(const Duration(minutes: 10))
              .toIso8601String();
      await tester.pumpWidget(
        buildPending(
          requests: [
            {
              'requestId': 'r1',
              'appId': 'bank.test',
              'summary': 'Urgent',
              'type': 'select',
              'expiry': urgentExpiry,
            },
          ],
        ),
      );
      await tester.pumpAndSettle();

      expect(find.byKey(const Key('urgent-badge')), findsOneWidget);
    });
  });

  group('Golden tests - pending', () {
    testWidgets('pending_populated_light', (tester) async {
      await tester.pumpWidget(
        buildPending(
          requests: [
            {
              'requestId': 'r1',
              'appId': 'pizza.example.com',
              'summary': 'Approve order for \$45.00',
              'type': 'select',
            },
            {
              'requestId': 'r2',
              'appId': 'bank.example.com',
              'summary': 'Transfer to John Smith',
              'type': 'select',
            },
          ],
        ),
      );
      await tester.pumpAndSettle();

      await expectLater(
        find.byType(MaterialApp),
        matchesGoldenFile('goldens/pending_populated_light.png'),
      );
    });

    testWidgets('pending_empty_light', (tester) async {
      await tester.pumpWidget(buildPending());
      await tester.pumpAndSettle();

      await expectLater(
        find.byType(MaterialApp),
        matchesGoldenFile('goldens/pending_empty_light.png'),
      );
    });
  });
}

class _StaticSource implements PendingDataSource {
  final List<Map<String, dynamic>> data;
  _StaticSource(this.data);

  @override
  List<Map<String, dynamic>> getCached() => data;

  @override
  Future<List<Map<String, dynamic>>> fetchPending() async => data;
}

const _question = <String, dynamic>{
  'requestId': 'r1',
  'summary': 'Visit day?',
  'type': 'select',
  'appId': 'repairs.test',
  'options': [
    {'key': 'fri', 'label': 'Friday'},
  ],
};

class _RecoveringSource extends _StaticSource {
  _RecoveringSource() : super([]);
  int attempts = 0;
  @override
  Future<List<Map<String, dynamic>>> fetchPending() async {
    if (attempts++ == 0) throw StateError('raw exception');
    return [_question];
  }
}

class _Sender implements AttestationService {
  final result = Completer<SubmitResult>();
  final answers = <String?>[];
  @override
  Future<SubmitResult> submit(
    ParticipationRequest request,
    AttestationDecision decision,
  ) {
    answers.add(decision.selectedOption);
    return result.future;
  }

  @override
  dynamic noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
}
