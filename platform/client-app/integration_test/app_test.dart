import 'dart:convert';
import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:integration_test/integration_test.dart';

import 'e2e_app_harness.dart';
import 'e2e_helpers.dart';
import 'support/ohpp_lifecycle_driver.dart';

/// E2E integration tests running the real app against real Docker containers.
///
/// Prerequisites:
///   make dev (starts full backend stack)
///   Boot an iOS simulator
///
/// Run:
///   make flutter-test-e2e
void main() {
  IntegrationTestWidgetsFlutterBinding.ensureInitialized();

  const resolverUrl = e2eResolverUrl;

  const bankUrl =
      String.fromEnvironment('E2E_BANK_URL', defaultValue: 'http://localhost:5010');

  /// Helper: seed a participation request via the Bank transfer API.
  /// Returns the transfer ID if successful.
  // ignore: unused_element
  Future<String?> seedPendingRequest(String token) async {
    final client = HttpClient();
    try {
      // Create a transfer that triggers a participation request
      final request = await client.postUrl(
        Uri.parse('$bankUrl/api/transfers'),
      );
      request.headers.set('Authorization', 'Bearer $token');
      request.headers.contentType = ContentType.json;
      request.write(jsonEncode({
        'accountId': 'acc-demo',
        'payeeId': 'payee-1',
        'amount': 250.00,
        'reference': 'E2E test transfer ${DateTime.now().millisecondsSinceEpoch}',
      }));
      final response = await request.close();
      final body = await response.transform(utf8.decoder).join();

      if (response.statusCode == 200 || response.statusCode == 201) {
        final data = jsonDecode(body) as Map<String, dynamic>;
        return data['id'] as String? ?? data['transferId'] as String?;
      }
      return null;
    } catch (_) {
      return null;
    } finally {
      client.close();
    }
  }

  Widget buildApp() => E2EHarness.create().buildAppForAuth();

  Future<void> loginAndWait(WidgetTester tester) async {
    final driver = OhppLifecycleDriver(tester);
    await driver.completeOnboarding();
    await driver.uiLogin(e2eTestEmail, e2eTestPassword);
  }

  group('E2E User Journeys (Real Backend)', () {
    testWidgets('Login: authenticates against the Resolver', (tester) async {
      await tester.pumpWidget(buildApp());
      await tester.pumpAndSettle();

      final driver = OhppLifecycleDriver(tester);
      await driver.completeOnboarding();
      expect(find.text('OHPP'), findsOneWidget);
      expect(find.byKey(const Key('login-email')), findsOneWidget);

      await driver.uiLogin(e2eTestEmail, e2eTestPassword);

      // Should have navigated away from login (auth succeeded)
      expect(find.text('Questions'), findsWidgets);
    });

    testWidgets('Login: rejects invalid credentials from the Resolver',
        (tester) async {
      await tester.pumpWidget(buildApp());
      final driver = OhppLifecycleDriver(tester);
      await driver.completeOnboarding();
      await driver.submitLogin(e2eTestEmail, 'wrong');
      await driver.expectLoginError();

      // Should still be on login screen
      expect(find.byKey(const Key('login-email')), findsOneWidget);
      expect(find.text('Questions'), findsNothing);
    });

    testWidgets('Resolver health: API is reachable', (tester) async {
      final client = HttpClient();
      final request = await client.getUrl(Uri.parse('$resolverUrl/health'));
      final response = await request.close();
      final body = await response.transform(utf8.decoder).join();
      client.close();

      expect(response.statusCode, 200);
      expect(body, contains('healthy'));
    });

    testWidgets('Pending: displays requests from Resolver', (tester) async {
      await tester.pumpWidget(buildApp());
      await tester.pumpAndSettle();

      await loginAndWait(tester);

      // Wait for pending requests to load
      await tester.pump(const Duration(seconds: 2));
      await tester.pumpAndSettle();

      // Should see the Pending tab active with list or empty state
      expect(find.text('Questions'), findsWidgets);
      // Either shows pending cards or empty state
      final hasPendingCards =
          OhppLifecycleDriver.questionCards.evaluate().isNotEmpty;
      final hasEmptyState =
          find.byKey(const Key('pending-empty')).evaluate().isNotEmpty;
      expect(hasPendingCards || hasEmptyState, isTrue);
    });

    testWidgets('History: view participation history after login',
        (tester) async {
      await tester.pumpWidget(buildApp());
      await tester.pumpAndSettle();

      await loginAndWait(tester);

      // Navigate to History tab
      await tester.tap(find.byKey(const Key('tab-history')));
      await tester.pump(const Duration(seconds: 2));
      await tester.pumpAndSettle();

      // Should show History screen content
      expect(find.text('History'), findsWidgets);
      // Either has history entries or empty state
      final hasHistoryList =
          find.byKey(const Key('history-list')).evaluate().isNotEmpty;
      final hasEmptyState =
          find.byKey(const Key('history-empty')).evaluate().isNotEmpty;
      expect(hasHistoryList || hasEmptyState, isTrue);
    });

    testWidgets('Apps: view registered apps after login', (tester) async {
      await tester.pumpWidget(buildApp());
      await tester.pumpAndSettle();

      await loginAndWait(tester);

      // Navigate to Apps tab
      await tester.tap(find.byKey(const Key('tab-apps')));
      await tester.pump(const Duration(seconds: 2));
      await tester.pumpAndSettle();

      // Should show Apps screen content
      expect(find.text('Connected services'), findsWidgets);
      // Either has app cards or empty state
      final hasAppsList =
          find.byKey(const Key('app-card-0')).evaluate().isNotEmpty;
      final hasEmptyState =
          find.byKey(const Key('apps-empty')).evaluate().isNotEmpty;
      expect(hasAppsList || hasEmptyState, isTrue);
    });

    testWidgets('Rules: create and delete a rule via real API',
        (tester) async {
      // First clean up any existing test rules
      final token = await getAccessToken();
      if (token != null) {
        final client = HttpClient();
        final listRequest =
            await client.getUrl(Uri.parse('$resolverUrl/api/rules'));
        listRequest.headers.set('Authorization', 'Bearer $token');
        final listResponse = await listRequest.close();
        final listBody = await listResponse.transform(utf8.decoder).join();
        client.close();

        if (listResponse.statusCode == 200) {
          final rules = jsonDecode(listBody) as List;
          for (final rule in rules) {
            final ruleMap = rule as Map<String, dynamic>;
            if ((ruleMap['name'] as String? ?? '').startsWith('E2E Test')) {
              final deleteClient = HttpClient();
              final deleteRequest = await deleteClient.deleteUrl(
                  Uri.parse('$resolverUrl/api/rules/${ruleMap['id']}'));
              deleteRequest.headers.set('Authorization', 'Bearer $token');
              await deleteRequest.close();
              deleteClient.close();
            }
          }
        }
      }

      await tester.pumpWidget(buildApp());
      await tester.pumpAndSettle();

      await loginAndWait(tester);

      // Navigate to Rules via drawer
      // Open drawer
      final scaffoldFinder = find.byType(Scaffold).first;
      final scaffoldState =
          tester.state<ScaffoldState>(scaffoldFinder);
      scaffoldState.openDrawer();
      await tester.pumpAndSettle();

      // Tap Rules menu item
      await tester.tap(find.byKey(const Key('drawer-rules')));
      await tester.pumpAndSettle();
      await tester.pump(const Duration(seconds: 2));
      await tester.pumpAndSettle();

      // Should see Rules screen
      expect(find.text('Rules'), findsWidgets);

      // Tap FAB to create new rule
      await tester.tap(find.byKey(const Key('rules-fab')));
      await tester.pumpAndSettle();

      // Should show rule editor
      expect(find.text('New Rule'), findsOneWidget);

      // Enter rule name
      await tester.enterText(
          find.byKey(const Key('rule-name-field')),
          'E2E Test Rule ${DateTime.now().millisecondsSinceEpoch}');
      await tester.pumpAndSettle();

      // Save the rule
      await tester.tap(find.byKey(const Key('rule-save-button')));
      await tester.pump(const Duration(seconds: 2));
      await tester.pumpAndSettle();

      // Should navigate back to rules list
      // Verify the rule was created by checking the API
      if (token != null) {
        final verifyClient = HttpClient();
        final verifyRequest =
            await verifyClient.getUrl(Uri.parse('$resolverUrl/api/rules'));
        verifyRequest.headers.set('Authorization', 'Bearer $token');
        final verifyResponse = await verifyRequest.close();
        final verifyBody =
            await verifyResponse.transform(utf8.decoder).join();
        verifyClient.close();

        if (verifyResponse.statusCode == 200) {
          final rules = jsonDecode(verifyBody) as List;
          final e2eRules = rules
              .cast<Map<String, dynamic>>()
              .where((r) =>
                  (r['name'] as String? ?? '').startsWith('E2E Test'))
              .toList();
          expect(e2eRules, isNotEmpty,
              reason: 'E2E rule should exist after creation');

          // Clean up: delete the test rule
          for (final rule in e2eRules) {
            final cleanupClient = HttpClient();
            final cleanupRequest = await cleanupClient.deleteUrl(
                Uri.parse('$resolverUrl/api/rules/${rule['id']}'));
            cleanupRequest.headers.set('Authorization', 'Bearer $token');
            await cleanupRequest.close();
            cleanupClient.close();
          }
        }
      }
    });

    testWidgets('Navigation: tab switching works across all tabs',
        (tester) async {
      await tester.pumpWidget(buildApp());
      await tester.pumpAndSettle();

      await loginAndWait(tester);

      // Start on Pending
      expect(find.text('Questions'), findsWidgets);

      // Switch to History
      await tester.tap(find.byKey(const Key('tab-history')));
      await tester.pumpAndSettle();
      expect(find.text('History'), findsWidgets);

      // Switch to Apps
      await tester.tap(find.byKey(const Key('tab-apps')));
      await tester.pumpAndSettle();
      expect(find.text('Connected services'), findsWidgets);

      // Switch to Profile
      await tester.tap(find.byKey(const Key('tab-profile')));
      await tester.pumpAndSettle();

      // Switch back to Pending
      await tester.tap(find.byKey(const Key('tab-pending')));
      await tester.pumpAndSettle();
      expect(find.text('Questions'), findsWidgets);
    });

    testWidgets('Drawer: navigation to settings screens', (tester) async {
      await tester.pumpWidget(buildApp());
      await tester.pumpAndSettle();

      await loginAndWait(tester);

      // Open drawer
      final scaffoldFinder = find.byType(Scaffold).first;
      final scaffoldState =
          tester.state<ScaffoldState>(scaffoldFinder);
      scaffoldState.openDrawer();
      await tester.pumpAndSettle();

      // Verify drawer items visible
      expect(find.byKey(const Key('drawer-settings')), findsOneWidget);
      expect(find.byKey(const Key('drawer-appearance')), findsOneWidget);
      expect(find.byKey(const Key('drawer-security')), findsNothing);
      expect(find.byKey(const Key('drawer-notifications')), findsNothing);
      expect(find.byKey(const Key('drawer-rules')), findsOneWidget);
      expect(find.byKey(const Key('drawer-logout')), findsOneWidget);
    });

    testWidgets('Logout: returns to login screen', (tester) async {
      await tester.pumpWidget(buildApp());
      await tester.pumpAndSettle();

      await loginAndWait(tester);
      expect(find.text('Questions'), findsWidgets);

      // Open drawer and logout
      final scaffoldFinder = find.byType(Scaffold).first;
      final scaffoldState =
          tester.state<ScaffoldState>(scaffoldFinder);
      scaffoldState.openDrawer();
      await tester.pumpAndSettle();

      await tester.tap(find.byKey(const Key('drawer-logout')));
      await tester.pumpAndSettle();

      // Should be back on login screen
      expect(find.byKey(const Key('login-email')), findsOneWidget);
      expect(find.text('OHPP'), findsOneWidget);
    });
  });
}
