import 'dart:async';
import 'dart:io';

import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';

// Shared and host-specific references use the same pixel tolerance.
const double _kGoldenDiffTolerance = 0.009; // 0.9%

Future<void> testExecutable(FutureOr<void> Function() testMain) async {
  // Pin glyph metrics across hosts. Rasterisation can still differ.
  TestWidgetsFlutterBinding.ensureInitialized();
  await _loadPinnedFonts();

  if (goldenFileComparator is LocalFileComparator) {
    final defaultComparator = goldenFileComparator as LocalFileComparator;
    // LocalFileComparator(testFile) derives basedir = testFile.resolve('./'),
    // i.e. it drops the last path segment. basedir already ends in '/', so pass
    // it with a dummy filename appended; the constructor then strips that
    // filename and basedir resolves back to the original test directory.
    goldenFileComparator = _TolerantGoldenComparator(
      defaultComparator.basedir.resolve('flutter_test_config.dart'),
      _kGoldenDiffTolerance,
    );
  }
  await testMain();
}

/// Loads the committed Roboto fonts for Material text.
Future<void> _loadPinnedFonts() async {
  // test/support/fonts is resolved relative to the package root (the dir
  // flutter test runs from), not this config file.
  const fonts = <String>[
    'test/support/fonts/Roboto-Regular.ttf',
    'test/support/fonts/Roboto-Medium.ttf',
  ];
  final loader = FontLoader('Roboto');
  for (final path in fonts) {
    final bytes = await File(path).readAsBytes();
    loader.addFont(Future.value(ByteData.view(bytes.buffer)));
  }
  await loader.load();
}

/// Logs nonzero differences and fails above [tolerance].
class _TolerantGoldenComparator extends LocalFileComparator {
  _TolerantGoldenComparator(super.testFile, this.tolerance);

  final double tolerance;

  // Flutter resolves this URI before both comparison and --update-goldens.
  @override
  Uri getTestUri(Uri key, int? version) {
    final golden = super.getTestUri(key, version);
    if (!Platform.isMacOS) {
      return golden;
    }
    final variant = golden.resolveUri(
      Uri(pathSegments: ['macos', golden.pathSegments.last]),
    );
    return File.fromUri(basedir.resolveUri(variant)).existsSync()
        ? variant
        : golden;
  }

  @override
  Future<bool> compare(Uint8List imageBytes, Uri golden) async {
    final result = await GoldenFileComparator.compareLists(
      imageBytes,
      await getGoldenBytes(golden),
    );

    if (result.passed) {
      return true;
    }

    if (result.diffPercent <= tolerance) {
      debugPrint(
        'golden "${golden.pathSegments.last}" passed under tolerance: '
        'diff ${(result.diffPercent * 100).toStringAsFixed(4)}% '
        '<= ${(tolerance * 100).toStringAsFixed(4)}%',
      );
      return true;
    }

    debugPrint(
      'golden "${golden.pathSegments.last}" FAILED over tolerance: '
      'diff ${(result.diffPercent * 100).toStringAsFixed(4)}% '
      '> ${(tolerance * 100).toStringAsFixed(4)}%',
    );
    await generateFailureOutput(result, golden, basedir);
    return false;
  }
}
