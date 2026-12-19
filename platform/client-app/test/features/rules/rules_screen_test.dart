import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/core/theme/app_theme.dart';
import 'package:ohpp_client/features/rules/rules_screen.dart';
import 'package:ohpp_client/shared/providers/rules_provider.dart';

void main() {
  Widget buildRules({
    List<Map<String, dynamic>> rules = const [],
    ThemeData? theme,
    VoidCallback? onFabTap,
    ValueChanged<Map<String, dynamic>>? onEditTap,
    _TestRulesSource? source,
    List<Map<String, dynamic>> cachedRules = const [],
  }) {
    final notifier = RulesNotifier(
      dataSource: source ?? _TestRulesSource(fetch: () async => rules),
    )..setRules(source == null ? rules : cachedRules);
    return ProviderScope(
      overrides: [rulesProvider.overrideWith((ref) => notifier)],
      child: MaterialApp(
        theme: theme ?? AppTheme.light(),
        home: RulesScreen(onCreateTap: onFabTap, onEditTap: onEditTap),
      ),
    );
  }

  Map<String, dynamic> makeRule({
    String id = 'rule-1',
    String name = 'Low value orders',
    bool enabled = true,
    int priority = 1,
    String? appId,
  }) {
    return {
      'id': id,
      'name': name,
      'enabled': enabled,
      'priority': priority,
      'appId': appId,
    };
  }

  group('RulesScreen', () {
    testWidgets('Rules_WithRules_ShowsList', (tester) async {
      await tester.pumpWidget(
        buildRules(
          rules: [
            makeRule(id: 'r1', name: 'Low value', priority: 1),
            makeRule(id: 'r2', name: 'High value', priority: 2),
          ],
        ),
      );
      await tester.pumpAndSettle();

      expect(find.byKey(const Key('rule-card-0')), findsOneWidget);
      expect(find.byKey(const Key('rule-card-1')), findsOneWidget);
      expect(find.text('Low value'), findsOneWidget);
      expect(find.text('High value'), findsOneWidget);
    });

    testWidgets('Rules_Empty_ShowsDefaultMessage', (tester) async {
      await tester.pumpWidget(buildRules());
      await tester.pumpAndSettle();

      expect(find.byKey(const Key('rules-empty')), findsOneWidget);
      expect(find.text('No rules yet'), findsOneWidget);
    });

    testWidgets(
      'Label-bound choices keep exact consent and remain provider managed',
      (tester) async {
        await tester.binding.setSurfaceSize(const Size(360, 720));
        addTearDown(() => tester.binding.setSurfaceSize(null));
        tester.platformDispatcher.textScaleFactorTestValue = 1.6;
        addTearDown(tester.platformDispatcher.clearTextScaleFactorTestValue);
        final saved = {
          ...makeRule(appId: 'service.example'),
          'authLevel': 'none',
          'autoRespondEnabled': true,
          'autoRespondOption': 'fri',
          'conditions': [
            {
              'field': 'autoRespondOptionLabel',
              'operator': 'equals',
              'value': ' Friday ',
            },
            {'field': 'category', 'operator': 'equals', 'value': 'visit'},
          ],
        };
        await tester.pumpWidget(
          buildRules(rules: [saved], onEditTap: (_) => fail('Provider owned')),
        );
        await tester.pumpAndSettle();
        expect(find.textContaining('“ Friday ”'), findsOneWidget);
        expect(find.textContaining('fri'), findsOneWidget);
        expect(find.byType(Switch), findsNothing);
        expect(find.byIcon(Icons.delete_outline), findsNothing);
        await tester.tap(find.byKey(const Key('rule-card-0')));
      },
    );

    testWidgets('Loads provider choices instead of showing cached rules', (
      tester,
    ) async {
      final fetched = Completer<List<Map<String, dynamic>>>();
      final source = _TestRulesSource(fetch: () => fetched.future);
      final edited = <Map<String, dynamic>>[];
      await tester.pumpWidget(
        buildRules(
          cachedRules: [makeRule(name: 'Stale rule')],
          source: source,
          onEditTap: edited.add,
        ),
      );
      await tester.pump();

      expect(find.byType(CircularProgressIndicator), findsOneWidget);
      expect(find.text('Stale rule'), findsNothing);
      expect(find.byKey(const Key('rules-empty')), findsNothing);

      final scopedRule = {
        ...makeRule(appId: 'shop.example'),
        'conditions': [
          {'field': 'category', 'operator': 'equals', 'value': 'orders'},
        ],
      };
      fetched.complete([
        {
          ...scopedRule,
          'name': 'Saved auto-answer',
          'authLevel': 'none',
          'autoRespondEnabled': true,
          'autoRespondOption': 'approve',
          'enabled': false,
        },
        {
          ...scopedRule,
          'id': 'rule-2',
          'name': 'Require this device',
          'authLevel': 'requiredDevice',
          'autoRespondEnabled': false,
        },
        {...makeRule(id: 'rule-3', name: 'Ordinary rule'), 'authLevel': 'none'},
      ]);
      await tester.pumpAndSettle();

      expect(
        find.textContaining('Portal → Questions → Saved choices'),
        findsWidgets,
      );
      expect(find.text('Stale rule'), findsNothing);
      expect(find.textContaining('shop.example'), findsNWidgets(2));
      expect(find.textContaining('orders'), findsNWidgets(2));
      expect(find.textContaining('Choose again'), findsOneWidget);
      expect(find.textContaining('approve'), findsOneWidget);
      expect(find.textContaining('Face ID'), findsOneWidget);
      expect(find.byType(Switch), findsOneWidget);
      expect(find.byIcon(Icons.delete_outline), findsOneWidget);
      expect(find.byType(Dismissible), findsOneWidget);
      expect(find.byIcon(Icons.drag_handle), findsNothing);
      await tester.tap(find.text('Saved auto-answer'));
      await tester.tap(find.text('Require this device'));
      expect(edited, isEmpty);
      await tester.ensureVisible(find.text('Ordinary rule'));
      await tester.tap(find.text('Ordinary rule'));
      expect(edited.single['id'], 'rule-3');
    });

    testWidgets('Failed fetch gives Portal guidance and can retry', (
      tester,
    ) async {
      final failed = Completer<List<Map<String, dynamic>>>();
      final source = _TestRulesSource(fetch: () => failed.future);
      await tester.pumpWidget(
        buildRules(
          cachedRules: [makeRule(name: 'Stale rule')],
          source: source,
          onFabTap: () {},
        ),
      );
      await tester.pump();
      failed.future.ignore();
      failed.completeError(StateError('unavailable'));
      await tester.pumpAndSettle();

      expect(
        find.textContaining('Portal → Questions → Saved choices'),
        findsOneWidget,
      );
      expect(find.text('Stale rule'), findsNothing);
      expect(find.byKey(const Key('rules-empty')), findsNothing);
      expect(find.byType(FloatingActionButton), findsNothing);

      source.fetch = () async => [];
      await tester.tap(find.text('Retry'));
      await tester.pumpAndSettle();
      expect(find.byKey(const Key('rules-empty')), findsOneWidget);
    });

    testWidgets(
      'Toggles an ordinary rule through the notifier and rolls back on failure',
      (tester) async {
        final rule = {
          ...makeRule(appId: 'shop.example'),
          'authLevel': 'biometric',
          'autoRespondEnabled': false,
          'conditions': [
            {'field': 'summary', 'operator': 'contains', 'value': 'order'},
          ],
        };
        final source = _TestRulesSource(fetch: () async => [rule]);
        await tester.pumpWidget(
          buildRules(source: source, cachedRules: [rule]),
        );
        await tester.pumpAndSettle();

        final toggle = find.byKey(const Key('rule-toggle-0'));
        await tester.tap(toggle);
        await tester.pumpAndSettle();

        expect(source.updatedId, rule['id']);
        expect(source.updatedRule, {...rule, 'enabled': false});
        expect(tester.widget<Switch>(toggle).value, isFalse);

        source.failUpdate = true;
        await tester.tap(toggle);
        await tester.pumpAndSettle();

        expect(tester.widget<Switch>(toggle).value, isFalse);
        await tester.tap(find.text('Reload'));
        await tester.pumpAndSettle();
        expect(tester.widget<Switch>(toggle).value, isTrue);
      },
    );

    testWidgets('Confirms deletion before showing an empty rules list', (
      tester,
    ) async {
      final deleted = Completer<void>();
      final source = _TestRulesSource(fetch: () async => [makeRule()])
        ..delete = (_) => deleted.future;
      await tester.pumpWidget(buildRules(source: source));
      await tester.pumpAndSettle();

      await tester.tap(find.byKey(const Key('rule-delete-0')));
      await tester.pumpAndSettle();
      expect(find.byKey(const Key('rule-delete-confirm')), findsOneWidget);

      await tester.tap(find.byKey(const Key('ohpp.rules.dialog-delete')));
      await tester.pump();
      await tester.pump(const Duration(milliseconds: 200));
      expect(find.byKey(const Key('rules-empty')), findsNothing);

      deleted.complete();
      await tester.pumpAndSettle();
      expect(find.byKey(const Key('rules-empty')), findsOneWidget);
    });

    testWidgets('Rules_FAB_NavigatesToEditor', (tester) async {
      bool fabTapped = false;
      await tester.pumpWidget(buildRules(onFabTap: () => fabTapped = true));
      await tester.pumpAndSettle();

      await tester.tap(find.byKey(const Key('rules-fab')));
      await tester.pumpAndSettle();

      expect(fabTapped, isTrue);
    });
  });

  group('Golden tests - rules', () {
    testWidgets('rules_populated_light', (tester) async {
      await tester.pumpWidget(
        buildRules(
          rules: [
            makeRule(id: 'r1', name: 'Low value orders', priority: 1),
            makeRule(
              id: 'r2',
              name: 'Internal transfers',
              priority: 2,
              enabled: false,
            ),
            makeRule(id: 'r3', name: 'Document signing', priority: 3),
          ],
        ),
      );
      await tester.pumpAndSettle();

      await expectLater(
        find.byType(MaterialApp),
        matchesGoldenFile('goldens/rules_populated_light.png'),
      );
    });

    testWidgets('rules_populated_dark', (tester) async {
      await tester.pumpWidget(
        buildRules(
          rules: [
            makeRule(id: 'r1', name: 'Low value orders', priority: 1),
            makeRule(id: 'r2', name: 'Internal transfers', priority: 2),
          ],
          theme: AppTheme.dark(),
        ),
      );
      await tester.pumpAndSettle();

      await expectLater(
        find.byType(MaterialApp),
        matchesGoldenFile('goldens/rules_populated_dark.png'),
      );
    });

    testWidgets('rules_empty_light', (tester) async {
      await tester.pumpWidget(buildRules());
      await tester.pumpAndSettle();

      await expectLater(
        find.byType(MaterialApp),
        matchesGoldenFile('goldens/rules_empty_light.png'),
      );
    });

    testWidgets('rules_empty_dark', (tester) async {
      await tester.pumpWidget(buildRules(theme: AppTheme.dark()));
      await tester.pumpAndSettle();

      await expectLater(
        find.byType(MaterialApp),
        matchesGoldenFile('goldens/rules_empty_dark.png'),
      );
    });
  });
}

class _TestRulesSource implements RulesDataSource {
  _TestRulesSource({required this.fetch});

  Future<List<Map<String, dynamic>>> Function() fetch;
  String? updatedId;
  Map<String, dynamic>? updatedRule;
  bool failUpdate = false;
  Future<void> Function(String)? delete;

  @override
  Future<List<Map<String, dynamic>>> fetchRules() => fetch();

  @override
  Future<Map<String, dynamic>> createRule(Map<String, dynamic> data) async =>
      data;

  @override
  Future<Map<String, dynamic>> updateRule(
    String id,
    Map<String, dynamic> data,
  ) async {
    updatedId = id;
    updatedRule = data;
    if (failUpdate) throw StateError('update failed');
    return {...data, 'id': id};
  }

  @override
  Future<void> deleteRule(String id) async => delete?.call(id);
}
