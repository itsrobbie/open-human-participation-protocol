import 'dart:io';

import 'package:flutter/foundation.dart' show BindingBase, debugPrint;
import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/features/apps/challenge_parser.dart';
import 'package:ohpp_client/shared/providers/apps_provider.dart';
import 'package:ohpp_client/shared/providers/history_provider.dart';
import 'package:ohpp_client/shared/providers/pending_provider.dart';

import '../integration_test/e2e_app_harness.dart';
import '../integration_test/e2e_helpers.dart';
import '../integration_test/support/ohpp_attester.dart';
import '../integration_test/support/ohpp_lifecycle_driver.dart';
import '../test/support/in_memory_secure_storage.dart';

class _RealNetworkBinding extends LiveTestWidgetsFlutterBinding {
  @override
  bool get overrideHttpClient => false;
}

Future<T> _real<T>(WidgetTester t, Future<T> Function() b) async {
  Object? v, e;
  StackTrace? s;
  await t.runAsync(() async {
    try {
      v = await b();
    } catch (err, st) {
      e = err;
      s = st;
    }
  });
  await t.pump();
  if (e != null) Error.throwWithStackTrace(e!, s ?? StackTrace.current);
  return v as T;
}

Future<void> _rv(WidgetTester t, Future<void> Function() b) =>
    _real(t, () async {
      await b();
    });
Future<void> _delay(WidgetTester t, Duration d) async {
  await t.runAsync(() => Future<void>.delayed(d));
  await t.pump();
}

Future<void> _until(WidgetTester t, bool Function() c, Duration m) async {
  final e = DateTime.now().add(m);
  while (!c() && DateTime.now().isBefore(e)) {
    await t.pump(const Duration(milliseconds: 200));
    await _delay(t, const Duration(milliseconds: 300));
  }
  if (!c()) fail('timed out waiting');
}

Future<void> _waitForSnackBarToClear(WidgetTester t) async {
  for (
    var tick = 0;
    tick < 40 && find.byType(SnackBar).evaluate().isNotEmpty;
    tick++
  ) {
    await t.pump(const Duration(milliseconds: 200));
  }
}

String _id(Map<String, dynamic> m) => '${m['requestId'] ?? m['id'] ?? ''}';
String _appId(Map<String, dynamic> m) => '${m['appId'] ?? ''}';

void main() {
  if (BindingBase.debugBindingType() == null) {
    _RealNetworkBinding();
  } else if (BindingBase.debugBindingType().toString().contains('Automated')) {
    HttpOverrides.global = null;
  }
  testWidgets('link, answer one select, confirm history', (t) async {
    setupPlatformChannelOverrides();
    addTearDown(teardownPlatformChannelOverrides);
    inMemorySecureStorage();
    final opt = Platform.environment['OHPP_OPTION'];
    if ((opt ?? '').isEmpty) fail('OHPP_OPTION is required');
    if ([e2eResolverUrl, e2eKeycloakUrl].any(
      (u) => !{'localhost', '127.0.0.1', '::1'}.contains(Uri.parse(u).host),
    )) {
      fail('local network only');
    }
    final link =
        File(Platform.environment['OHPP_LINK_FILE']!).readAsStringSync().trim();
    if (link.split(RegExp(r'\s+')).length != 1 || !link.startsWith('ohpp://')) {
      fail('link file must hold one ohpp:// URI');
    }
    final parsed = ChallengeParser().parse(link);
    if (!parsed.isSuccess) fail('invalid challenge URI');
    final exp = parsed.challenge!.appId;
    final token = await _real(
      t,
      () => getAccessToken().timeout(const Duration(seconds: 60)),
    );
    if (token == null) fail('fixture identity unavailable');
    final dev = await _real(
      t,
      () => setupDevice(token).timeout(const Duration(seconds: 60)),
    );
    if (dev == null) fail('device enrollment failed');
    final harness = E2EHarness.create(
      deviceToken: dev.deviceToken,
      deviceId: dev.deviceId,
    );
    await _rv(t, () => harness.registerDeviceKey());
    await t.pumpWidget(
      harness.buildAppSignedIn(
        identityToken: token,
        deviceToken: dev.deviceToken,
      ),
    );
    await _until(
      t,
      () => find.byKey(const Key('tab-pending')).evaluate().isNotEmpty,
      const Duration(seconds: 60),
    );
    final box = ProviderScope.containerOf(
      t.element(find.byType(MaterialApp).first),
    );
    Future<void> refresh() async {
      await _rv(t, () => box.read(pendingProvider.notifier).refresh());
      t.binding.handleAppLifecycleStateChanged(AppLifecycleState.resumed);
      await t.pump();
      await _delay(t, const Duration(milliseconds: 250));
    }

    await refresh();
    final seen = box.read(pendingProvider).requests.map(_id).toSet();
    final life = OhppLifecycleDriver(t);
    await life.connectAppByPaste(link);
    await _waitForSnackBarToClear(t);
    await life.gotoTab('pending');
    Map<String, dynamic>? req;
    final end = DateTime.now().add(const Duration(seconds: 90));
    while (req == null && DateTime.now().isBefore(end)) {
      await _rv(t, () => box.read(appsProvider.notifier).fetchApps());
      await refresh();
      final fresh =
          box
              .read(pendingProvider)
              .requests
              .where((r) => _id(r).isNotEmpty && !seen.contains(_id(r)))
              .toList();
      if (fresh.any(
        (r) =>
            _appId(r) != exp || '${r['type'] ?? ''}'.toLowerCase() != 'select',
      )) {
        fail('unexpected pending request');
      }
      if (fresh.length > 1) fail('ambiguous new pending requests');
      if (fresh.length == 1) {
        req = fresh.single;
      } else {
        await _delay(t, const Duration(milliseconds: 500));
      }
    }
    if (req == null) fail('no new select request within 90s');
    if (!box.read(appsProvider).apps.any((a) => _appId(a) == exp)) {
      fail('linked app missing');
    }
    final id = _id(req);
    final keys =
        req['options'] is List
            ? (req['options'] as List)
                .map((o) => o is Map ? '${o['key'] ?? ''}' : '$o')
                .toList()
            : const <String>[];
    if (!keys.contains(opt)) fail('option not offered');
    debugPrint('endpoint=${dev.deviceId}');
    debugPrint('appId=$exp');
    debugPrint('requestId=$id');
    await _rv(t, () => OhppAttester(t).answerStep(id, SelectStep(opt!)));
    await _delay(t, const Duration(seconds: 1));
    await _waitForSnackBarToClear(t);
    await _rv(t, () => life.gotoTab('history'));
    bool resolved(Map<String, dynamic> e) =>
        _id(e) == id &&
        '${e['status']}'.toLowerCase() == 'resolved' &&
        _appId(e) == exp;
    var ok = false;
    final histEnd = DateTime.now().add(const Duration(seconds: 30));
    while (!ok && DateTime.now().isBefore(histEnd)) {
      await _rv(t, () => box.read(historyProvider.notifier).fetchFirstPage());
      await t.pump();
      ok = box.read(historyProvider).entries.any(resolved);
      if (!ok && box.read(historyProvider).hasMore) {
        await _rv(t, () => box.read(historyProvider.notifier).loadMore());
        await t.pump();
        ok = box.read(historyProvider).entries.any(resolved);
      }
      if (!ok) await _delay(t, const Duration(milliseconds: 500));
    }
    if (!ok) fail('history missing resolved request');
  });
}
