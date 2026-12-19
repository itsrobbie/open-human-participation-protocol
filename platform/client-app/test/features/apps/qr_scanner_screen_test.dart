import 'dart:async';
import 'dart:convert';

import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mobile_scanner/mobile_scanner.dart';
import 'package:ohpp_client/core/theme/app_theme.dart';
import 'package:ohpp_client/features/apps/apps_screen.dart';
import 'package:ohpp_client/features/apps/qr_scanner_screen.dart';
import 'package:ohpp_client/shared/providers/apps_provider.dart';

import '../../support/phone_golden.dart';

class _Apps extends Fake implements AppsDataSource {
  int sent = 0;
  @override
  Future<List<Map<String, dynamic>>> fetchApps() async => [];
  @override
  Future<Map<String, dynamic>> processChallenge(String base64Payload) async {
    sent++;
    return {};
  }
}

class _Camera extends MobileScannerPlatform {
  final frames = StreamController<BarcodeCapture>.broadcast();
  int starts = 0;
  bool running = false;
  bool denied = false;

  @override
  Stream<BarcodeCapture> get barcodesStream => frames.stream;
  @override
  Stream<TorchState> get torchStateStream => const Stream.empty();
  @override
  Stream<double> get zoomScaleStateStream => const Stream.empty();

  @override
  Future<MobileScannerViewAttributes> start(StartOptions options) async {
    starts++;
    expect(options.formats, [BarcodeFormat.qrCode]);
    expect(options.returnImage, isFalse);
    if (denied) {
      throw const MobileScannerException(
        errorCode: MobileScannerErrorCode.permissionDenied,
      );
    }
    running = true;
    return const MobileScannerViewAttributes(
      cameraDirection: CameraFacing.back,
      currentTorchMode: TorchState.off,
      size: Size(640, 480),
    );
  }

  @override
  Widget buildCameraView() => const ColoredBox(color: Colors.black);
  @override
  Future<void> stop() async => running = false;
  @override
  Future<void> dispose() => stop();

  void scan(String value) => frames.add(
    BarcodeCapture(
      barcodes: [Barcode(format: BarcodeFormat.qrCode, rawValue: value)],
    ),
  );
}

void main() {
  phoneGoldens();
  late _Camera camera;
  late _Apps apps;
  setUp(() {
    TestWidgetsFlutterBinding.instance.handleAppLifecycleStateChanged(
      AppLifecycleState.resumed,
    );
    final previous = MobileScannerPlatform.instance;
    apps = _Apps();
    camera = _Camera();
    MobileScannerPlatform.instance = camera;
    addTearDown(() async {
      MobileScannerPlatform.instance = previous;
      await camera.frames.close();
    });
  });

  final payload = base64Url.encode(
    utf8.encode(
      '{"requesterAppId":"shop.test","expiresAt":"2099-01-01T00:00:00Z","challengeId":"42"}',
    ),
  );
  final link = 'ohpp://register?challenge=$payload';

  Future<void> openScanner(WidgetTester tester, {String? simulated}) async {
    await tester.pumpWidget(
      ProviderScope(
        overrides: [
          appsProvider.overrideWith((_) => AppsNotifier(dataSource: apps)),
        ],
        child: MaterialApp(
          home: AppsScreen(
            testScanValue: simulated == null ? null : () => simulated,
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();
    await tester.tap(find.byKey(const Key('apps-fab')));
    await tester.pumpAndSettle();
    expect(camera.starts, 0);
    await tester.tap(find.text('Scan QR code'));
    await tester.pumpAndSettle();
  }

  testWidgets(
    'Only one valid registration reaches review, even across repeated frames',
    (tester) async {
      await openScanner(tester);
      expect(camera.running, isTrue);
      expect(find.byKey(const Key('scanner-simulate-detect')), findsNothing);
      for (final invalid in [
        'https://example.org',
        payload,
        'ohpp://register?challenge=%FF',
      ]) {
        camera.scan(invalid);
        await tester.pumpAndSettle();
        expect(find.textContaining('OHPP invitation'), findsOneWidget);
        expect(find.byKey(const Key('connection-confirm')), findsNothing);
      }
      camera
        ..scan(link)
        ..scan(link);
      await tester.pumpAndSettle();
      expect(camera.running, isFalse);
      expect(find.text('Connect to shop.test'), findsOneWidget);
      expect(apps.sent, 0);
      await tester.tap(find.byKey(const Key('connection-decline')));
      await tester.pumpAndSettle();
      expect(find.byKey(const Key('apps-fab')), findsOneWidget);
      expect(find.byKey(const Key('connection-confirm')), findsNothing);
    },
  );

  testWidgets('Denial leaves manual paste available', (tester) async {
    camera.denied = true;
    await openScanner(tester);
    expect(find.textContaining('Settings'), findsOneWidget);
    await tester.tap(find.text('Paste link'));
    await tester.pumpAndSettle();
    expect(find.byKey(const Key('paste-challenge-field')), findsOneWidget);
    expect(camera.starts, 1);
  });

  testWidgets('Background pauses the camera and cancel ignores late frames', (
    tester,
  ) async {
    await openScanner(tester);
    tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.inactive);
    await tester.pumpAndSettle();
    expect(camera.running, isFalse);
    tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.resumed);
    await tester.pumpAndSettle();
    expect(camera.running, isTrue);
    await tester.tap(find.byKey(const Key('scanner-cancel')));
    camera.scan(link);
    await tester.pumpAndSettle();
    expect(camera.running, isFalse);
    expect(find.byKey(const Key('connection-confirm')), findsNothing);
    expect(find.byKey(const Key('apps-fab')), findsOneWidget);
  });

  testWidgets(
    'Simulated scan uses the same review without starting the camera',
    (tester) async {
      await openScanner(tester, simulated: link);
      await tester.tap(find.byKey(const Key('scanner-simulate-detect')));
      await tester.pumpAndSettle();
      expect(camera.starts, 0);
      expect(find.text('Connect to shop.test'), findsOneWidget);
      expect(apps.sent, 0);
    },
  );

  group('Golden tests - qr scanner', () {
    for (final dark in [false, true]) {
      final name = 'qr_scanner_${dark ? 'dark' : 'light'}';
      testWidgets(name, (tester) async {
        await tester.pumpWidget(
          MaterialApp(
            debugShowCheckedModeBanner: false,
            theme: dark ? AppTheme.dark() : AppTheme.light(),
            home: const QrScannerScreen(),
          ),
        );
        await tester.pumpAndSettle();
        await expectLater(
          find.byType(MaterialApp),
          matchesGoldenFile('goldens/$name.png'),
        );
      });
    }
  });
}
