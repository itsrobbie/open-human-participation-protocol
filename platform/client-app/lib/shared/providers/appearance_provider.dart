import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';

class AppearanceData {
  final ThemeMode themeMode;
  const AppearanceData({this.themeMode = ThemeMode.system});
}

class AppearanceNotifier extends StateNotifier<AppearanceData> {
  AppearanceNotifier() : super(const AppearanceData());

  void setThemeMode(ThemeMode mode) {
    state = AppearanceData(themeMode: mode);
  }
}

final appearanceProvider =
    StateNotifierProvider<AppearanceNotifier, AppearanceData>((ref) {
      return AppearanceNotifier();
    });
