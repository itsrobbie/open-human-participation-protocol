import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:ohpp_client/core/theme/app_colors.dart';
import 'package:ohpp_client/core/theme/app_theme.dart';

void main() {
  test('OHPP uses the site mark, paper and blue on mobile', () {
    expect(
      File('assets/images/ohpp-favicon.svg').readAsStringSync(),
      File('../../site/assets/mark-light.svg').readAsStringSync(),
    );
    expect(AppTheme.light().scaffoldBackgroundColor, AppColors.paper);
    expect(AppTheme.light().colorScheme.primary, AppColors.blue);
    expect(
      File('ios/Runner/Info.plist').readAsStringSync(),
      contains('<string>OHPP</string>'),
    );
    expect(
      File('android/app/src/main/AndroidManifest.xml').readAsStringSync(),
      contains('android:label="OHPP"'),
    );
    for (final variant in ['drawable', 'drawable-v21']) {
      expect(
        File(
          'android/app/src/main/res/$variant/launch_background.xml',
        ).readAsStringSync(),
        contains('@mipmap/ic_launcher'),
      );
    }
  });
}
