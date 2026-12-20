import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';

import 'ohpp_attester.dart' show pumpUntil, pumpUntilKey;

/// Keyed UI actions shared by account, enrollment and connection journeys.
class OhppLifecycleDriver {
  OhppLifecycleDriver(this.tester);

  final WidgetTester tester;

  Future<void> _tapVisible(String key) async {
    final control = find.byKey(Key(key));
    await tester.pumpAndSettle();
    await tester.ensureVisible(control);
    await tester.tap(control);
  }

  /// Choose the existing-account path from the welcome screen.
  Future<void> completeOnboarding() async {
    await pumpUntilKey(tester, 'onboarding-login');
    await _tapVisible('onboarding-login');
    await tester.pumpAndSettle();
  }

  Future<void> registerViaApp(
    String email,
    String password,
  ) async {
    await pumpUntilKey(tester, 'onboarding-create');
    await _tapVisible('onboarding-create');
    await tester.pumpAndSettle();
    await pumpUntilKey(tester, 'ohpp.register.email');
    await tester.enterText(find.byKey(const Key('ohpp.register.email')), email);
    await tester.enterText(
      find.byKey(const Key('ohpp.register.password')),
      password,
    );
    await _submitForm('ohpp.register.submit');
    await _activatePhone();
  }

  /// Sign-out returns directly to login, bypassing the welcome screen.
  Future<void> uiLogin(String email, String password) async {
    await submitLogin(email, password);
    await _activatePhone();
  }

  Future<void> submitLogin(String email, String password) async {
    await pumpUntilKey(tester, 'login-email');
    await tester.enterText(find.byKey(const Key('login-email')), email);
    await tester.enterText(find.byKey(const Key('login-password')), password);
    await _submitForm('login-submit');
  }

  Future<void> _submitForm(String key) async {
    // Dismiss the keyboard without triggering a second form submission.
    FocusManager.instance.primaryFocus?.unfocus();
    await _tapVisible(key);
  }

  Future<void> _activatePhone() async {
    const timeout = Duration(seconds: 40);
    await pumpUntilKey(tester, 'setup-activate', timeout: timeout);
    expect(find.byKey(const Key('tab-pending')), findsNothing);
    await _tapVisible('setup-activate');
    await pumpUntilKey(tester, 'tab-pending', timeout: timeout);
    await tester.pumpAndSettle();
  }

  /// Assert a login attempt FAILED: the keyed error renders and we stay on the
  /// login screen (for the unhappy-path re-auth test).
  Future<void> expectLoginError() async {
    await pumpUntilKey(tester, 'login-error');
    expect(
      find.byKey(const Key('login-submit')),
      findsOneWidget,
      reason: 'a failed login should remain on the login screen',
    );
  }

  // --- Navigation -------------------------------------------------------------

  /// The Questions list also wraps the loading, error and empty states.
  static Finder get questionCards => find.descendant(
    of: find.byKey(const Key('pending-list')),
    matching: find.byType(Card),
  );

  /// Pop any pushed full-screen routes (Rules/editor etc. live OUTSIDE
  /// the ShellRoute) until the shell Scaffold is back in the tree, so tab and
  /// drawer navigation have the shell to act on. Bounded and canPop-guarded.
  Future<void> _popToShell() async {
    final shell = find.byKey(const Key('ohpp.shell.scaffold'));
    for (var i = 0; i < 6 && shell.evaluate().isEmpty; i++) {
      final nav = tester.state<NavigatorState>(find.byType(Navigator).first);
      if (!nav.canPop()) break;
      nav.pop();
      await tester.pumpAndSettle();
    }
  }

  Future<void> gotoTab(String tab) async {
    await _popToShell();
    final key = 'tab-$tab';
    await pumpUntilKey(tester, key);
    await tester.tap(find.byKey(Key(key)));
    await tester.pumpAndSettle();
  }

  Future<void> openDrawerItem(String item) async {
    // Screens like Rules are pushed FULL-SCREEN routes OUTSIDE the
    // ShellRoute, so the shell Scaffold (key 'ohpp.shell.scaffold') and the
    // drawer are not in the tree while one is showing. Pop back to the shell
    // first, then open its drawer through the ScaffoldState (the drawer is a
    // Material [Drawer] opened via its Scaffold, not a tappable widget).
    final key = 'drawer-$item';
    await _popToShell();
    final shellKey = find.byKey(const Key('ohpp.shell.scaffold'));
    if (find.byKey(Key(key)).evaluate().isEmpty) {
      await pumpUntil(tester, shellKey, reason: 'ohpp.shell.scaffold');
      final scaffoldState = tester.state<ScaffoldState>(shellKey);
      scaffoldState.openDrawer();
      await tester.pumpAndSettle();
    }
    await pumpUntilKey(tester, key);
    await _tapVisible(key);
    await tester.pumpAndSettle();
  }

  // --- App connect / revoke ---------------------------------------------------

  /// Connect an app by pasting an OHPP challenge URI. Opens the apps tab FAB,
  /// chooses paste, fills the challenge, submits.
  Future<void> connectAppByPaste(String challengeUri) async {
    await gotoTab('apps');
    await pumpUntilKey(tester, 'apps-fab');
    await tester.tap(find.byKey(const Key('apps-fab')));
    await tester.pumpAndSettle();
    await pumpUntilKey(tester, 'connect-option-paste');
    await tester.tap(find.byKey(const Key('connect-option-paste')));
    await tester.pumpAndSettle();
    await pumpUntilKey(tester, 'paste-challenge-field');
    await tester.enterText(
      find.byKey(const Key('paste-challenge-field')),
      challengeUri,
    );
    await reviewPastedLink();
    await _confirmConnection();
  }

  Future<void> reviewPastedLink() async {
    await _submitForm('paste-challenge-submit');
    await tester.pumpAndSettle();
  }

  /// Connect an app via the QR scanner path: open the apps FAB, choose QR,
  /// then fire the P7 scanner seam (keyed 'scanner-simulate-detect'), which
  /// emits the injected `ohpp://register` URI through the real detection path.
  /// The scanner value is injected test-side via qrTestScanValueProvider.
  Future<void> connectAppByQrScan() async {
    await gotoTab('apps');
    await pumpUntilKey(tester, 'apps-fab');
    await tester.tap(find.byKey(const Key('apps-fab')));
    await tester.pumpAndSettle();
    await pumpUntilKey(tester, 'connect-option-qr');
    await tester.tap(find.byKey(const Key('connect-option-qr')));
    await tester.pumpAndSettle();
    await pumpUntilKey(tester, 'scanner-simulate-detect');
    await _tapVisible('scanner-simulate-detect');
    await _confirmConnection();
  }

  Future<void> _confirmConnection() async {
    await pumpUntilKey(tester, 'connection-confirm');
    await _tapVisible('connection-confirm');
    // Wait for the connection result before leaving the dialog or scan route.
    await pumpUntil(
      tester,
      find.textContaining('Connected to '),
      reason: 'the service connection should be confirmed',
    );
    await tester.pumpAndSettle();
  }

  /// Open the Apps tab and poll (via the keyed refresh) until the first app
  /// card renders — a connect done via API lands slightly after, and the list
  /// is populated on demand.
  Future<void> openAppsAndWaitForCard(
      {Duration timeout = const Duration(seconds: 30)}) async {
    await gotoTab('apps');
    final end = DateTime.now().add(timeout);
    while (DateTime.now().isBefore(end)) {
      if (find.byKey(const Key('app-card-0')).evaluate().isNotEmpty) return;
      final refresh = find.byKey(const Key('apps-refresh'));
      if (refresh.evaluate().isNotEmpty) await tester.tap(refresh);
      await tester.pumpAndSettle(const Duration(milliseconds: 600));
    }
    throw TestFailure('no app-card-0 on the Apps tab within ${timeout.inSeconds}s');
  }

  /// Assert the Apps tab shows no connected apps after a revoke. The revoke flow
  /// already closes the detail sheet (the revoke button pops it before the
  /// confirm dialog), so do NOT pageBack here — that would pop the Apps route
  /// itself. Just stay on Apps and poll-refresh until the keyed empty state
  /// renders (the optimistic remove empties the list; a refresh re-confirms
  /// against the backend, which filters revoked apps).
  Future<void> assertNoApps({Duration timeout = const Duration(seconds: 30)}) async {
    final end = DateTime.now().add(timeout);
    while (DateTime.now().isBefore(end)) {
      if (find.byKey(const Key('apps-empty')).evaluate().isNotEmpty) return;
      // Make sure we are on the Apps tab (revoke may leave focus elsewhere).
      final appsTab = find.byKey(const Key('tab-apps'));
      if (appsTab.evaluate().isNotEmpty) {
        await tester.tap(appsTab);
        await tester.pumpAndSettle();
      }
      final refresh = find.byKey(const Key('apps-refresh'));
      if (refresh.evaluate().isNotEmpty) await tester.tap(refresh);
      await tester.pumpAndSettle(const Duration(milliseconds: 600));
    }
    throw TestFailure('apps-empty never rendered within ${timeout.inSeconds}s after revoke');
  }

  /// Open the first connected app's detail sheet and flip its push-notification
  /// toggle to [enabled], then close the sheet. Returns after the change has been
  /// dispatched (the toggle persists via the provider / Resolver).
  Future<void> toggleFirstAppNotifications(bool enabled) async {
    await openAppsAndWaitForCard();
    await tester.tap(find.byKey(const Key('app-card-0')));
    await tester.pumpAndSettle();
    await pumpUntilKey(tester, 'app-notification-toggle');
    final toggle = find.byKey(const Key('app-notification-toggle'));
    final current = tester.widget<Switch>(toggle).value;
    if (current != enabled) {
      await _tapVisible('app-notification-toggle');
      await tester.pumpAndSettle();
    }
    // Close the detail sheet so the Apps list is in front again.
    if (find.byKey(const Key('app-detail-sheet')).evaluate().isNotEmpty) {
      await tester.tapAt(const Offset(10, 10));
      await tester.pumpAndSettle();
    }
  }

  /// Revoke the first connected app via its detail sheet + confirm dialog.
  /// (App cards are keyed app-card-$index; this opens index 0's detail.)
  Future<void> revokeFirstApp() async {
    await openAppsAndWaitForCard();
    await tester.tap(find.byKey(const Key('app-card-0')));
    await tester.pumpAndSettle();
    await pumpUntilKey(tester, 'app-revoke-button');
    await _tapVisible('app-revoke-button');
    await tester.pumpAndSettle();
    await pumpUntilKey(tester, 'revoke-confirm-yes');
    await tester.tap(find.byKey(const Key('revoke-confirm-yes')));
    await tester.pumpAndSettle();
  }

  // --- Rules ------------------------------------------------------------------

  /// Create a rule: open rules FAB, name it, set auth level, save. Conditions
  /// are optional (a no-condition rule applies to all requests).
  Future<void> createRule({required String name, String? authLevel}) async {
    await openDrawerItem('rules');
    await pumpUntilKey(tester, 'rules-fab');
    await tester.tap(find.byKey(const Key('rules-fab')));
    await tester.pumpAndSettle();
    await pumpUntilKey(tester, 'rule-name-field');
    await tester.enterText(find.byKey(const Key('rule-name-field')), name);
    await tester.pumpAndSettle();
    final save = find.byKey(const Key('rule-save-button'));
    await tester.ensureVisible(save);
    await tester.tap(save);
    await tester.pumpAndSettle();
  }

  /// Delete the rule at [index] via its keyed delete + confirm.
  Future<void> deleteRule(int index) async {
    await openDrawerItem('rules');
    final del = find.byKey(Key('rule-delete-$index'));
    await pumpUntil(tester, del, reason: 'rule-delete-$index');
    await tester.tap(del);
    await tester.pumpAndSettle();
    // The confirm dialog carries key 'rule-delete-confirm'; its destructive
    // action BUTTON is a separate key. Wait for the dialog, then tap the button.
    await pumpUntilKey(tester, 'rule-delete-confirm');
    await tester.tap(find.byKey(const Key('ohpp.rules.dialog-delete')));
    await tester.pumpAndSettle();
  }

  // --- Security ---------------------------------------------------------------

  /// Sign out via the drawer logout item; lands back on the login screen
  /// (authProvider.logout clears credentials, router redirects to /login).
  Future<void> signOut() async {
    await openDrawerItem('logout');
    await pumpUntilKey(tester, 'login-email',
        timeout: const Duration(seconds: 20));
  }

  // --- Refresh (shared production path) ---------------------------------------

  /// Force the pending list to refetch by emitting the production resumed
  /// lifecycle transition (AppLifecycleManager._onAppResumed -> refresh()).
  /// The headless harness never emits resumed on its own, so a multi-step flow
  /// must call this to pick up newly-arrived requests. (Same mechanism the
  /// pizza whole-case uses between steps.)
  Future<void> refreshPending() async {
    tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.resumed);
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 100));
    await tester.pumpAndSettle(const Duration(milliseconds: 700));
  }

  /// Poll-refresh the pending list until the keyed card for [requestId] renders.
  /// A just-raised request propagates to the resolver's pending list slightly
  /// after the raise returns, and the harness has no live poll, so a single
  /// refresh races it — loop the production resumed-refresh until the card is
  /// there (bounded), mirroring the pizza whole-case's between-steps refresh.
  Future<void> refreshUntilCard(String requestId,
      {Duration timeout = const Duration(seconds: 40)}) async {
    final key = 'ohpp.pending.card.$requestId';
    final end = DateTime.now().add(timeout);
    while (DateTime.now().isBefore(end)) {
      if (find.byKey(Key(key)).evaluate().isNotEmpty) return;
      await refreshPending();
    }
    throw TestFailure('pending card $key never appeared within '
        '${timeout.inSeconds}s after refresh-polling');
  }
}
