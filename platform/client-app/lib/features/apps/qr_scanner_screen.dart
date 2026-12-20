import 'dart:async';

import 'package:flutter/material.dart';
import 'package:mobile_scanner/mobile_scanner.dart';

import 'challenge_parser.dart';

/// A null link requests manual paste. Dismissing the route returns no result.
typedef ScanResult = ({String? link});

class QrScannerScreen extends StatefulWidget {
  const QrScannerScreen({super.key}) : _simulated = null;
  const QrScannerScreen.simulated(String value, {super.key})
    : _simulated = value;

  final String? _simulated;

  @override
  State<QrScannerScreen> createState() => _QrScannerScreenState();
}

class _QrScannerScreenState extends State<QrScannerScreen>
    with WidgetsBindingObserver {
  MobileScannerController? _camera;
  bool _finished = false;
  String? _hint;

  bool get _active =>
      WidgetsBinding.instance.lifecycleState == AppLifecycleState.resumed;

  @override
  void initState() {
    super.initState();
    if (widget._simulated != null) return;
    _camera = MobileScannerController(
      autoStart: false,
      formats: const [BarcodeFormat.qrCode],
    );
    WidgetsBinding.instance.addObserver(this);
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (mounted && _active) unawaited(_start());
    });
  }

  Future<void> _start() async {
    final camera = _camera!;
    if (_finished || camera.value.isStarting || camera.value.error != null) {
      return;
    }
    await camera.start();
    // Permission prompts can interrupt startup before stop() can take effect.
    if (mounted && (!_active || _finished)) await camera.stop();
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    if (state == AppLifecycleState.resumed) {
      unawaited(_start());
    } else {
      unawaited(_camera!.stop());
    }
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    unawaited(_camera?.dispose());
    super.dispose();
  }

  void _finish([ScanResult? result]) {
    if (_finished || ModalRoute.of(context)?.isCurrent != true) return;
    _finished = true;
    unawaited(_camera?.stop());
    Navigator.pop(context, result);
  }

  void _detect(String? link) {
    if (!mounted ||
        _finished ||
        !_active ||
        ModalRoute.of(context)?.isCurrent != true) {
      return;
    }
    ChallengeError? error;
    try {
      error =
          link != null && link.startsWith('ohpp://register?')
              ? ChallengeParser().parse(link).error
              : ChallengeError.invalid;
    } on FormatException {
      // Query components can contain malformed UTF-8.
      error = ChallengeError.format;
    }
    if (error == null) {
      _finish((link: link));
      return;
    }
    final hint =
        error == ChallengeError.expired
            ? 'This code expired. Ask the service for a new one.'
            : 'Scan one OHPP invitation from your service.';
    if (_hint != hint) setState(() => _hint = hint);
  }

  @override
  Widget build(BuildContext context) {
    final simulated = widget._simulated;
    return Scaffold(
      appBar: AppBar(
        leading: IconButton(
          key: const Key('scanner-cancel'),
          tooltip: 'Cancel',
          onPressed: () => _finish(),
          icon: const Icon(Icons.close),
        ),
        title: const Text('Scan QR code'),
      ),
      body: SafeArea(
        child: ListView(
          padding: const EdgeInsets.all(24),
          children: [
            const Text(
              'Point your camera at the service’s QR code. You’ll review the connection before anything is sent.',
            ),
            const SizedBox(height: 20),
            if (simulated != null)
              FilledButton(
                key: const Key('scanner-simulate-detect'),
                onPressed: () => _detect(simulated),
                child: const Text('Simulate scan'),
              )
            else
              ClipRRect(
                borderRadius: BorderRadius.circular(20),
                child: AspectRatio(
                  aspectRatio: 1,
                  child: MobileScanner(
                    controller: _camera,
                    onDetect: (capture) {
                      final codes = capture.barcodes;
                      _detect(codes.length == 1 ? codes.single.rawValue : null);
                    },
                    errorBuilder:
                        (context, error) => Center(
                          child: Text(
                            error.errorCode ==
                                    MobileScannerErrorCode.permissionDenied
                                ? 'Camera access is off. Allow access for OHPP in Settings or paste the link instead.'
                                : 'Camera unavailable. Paste the link instead.',
                            textAlign: TextAlign.center,
                          ),
                        ),
                  ),
                ),
              ),
            if (_hint != null)
              Semantics(
                liveRegion: true,
                child: Padding(
                  padding: const EdgeInsets.only(top: 16),
                  child: Text(_hint!, textAlign: TextAlign.center),
                ),
              ),
            const SizedBox(height: 20),
            OutlinedButton.icon(
              key: const Key('connect-option-paste'),
              onPressed: () => _finish((link: null)),
              icon: const Icon(Icons.content_paste),
              label: const Text('Paste link'),
            ),
          ],
        ),
      ),
    );
  }
}
