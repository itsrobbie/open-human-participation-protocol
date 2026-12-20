import 'package:flutter/material.dart';
import 'app_colors.dart';

class AppTheme {
  AppTheme._();
  static ThemeData light() => _build(false);
  static ThemeData dark() => _build(true);

  static ThemeData _build(bool dark) {
    final canvas = dark ? const Color(0xFF0B142A) : AppColors.paper;
    final ink = dark ? AppColors.paper : AppColors.ink;
    final surface = dark ? AppColors.ink : Colors.white;
    final primary = dark ? AppColors.indigoLight : AppColors.blue;
    final line = dark ? const Color(0xFF354568) : const Color(0xFFDFE2E9);
    final scheme = ColorScheme.fromSeed(
      seedColor: AppColors.blue,
      brightness: dark ? Brightness.dark : Brightness.light,
      primary: primary,
      onPrimary: dark ? AppColors.ink : Colors.white,
      secondary: primary,
      onSecondary: dark ? AppColors.ink : Colors.white,
      surface: surface,
      onSurface: ink,
      onSurfaceVariant:
          dark ? const Color(0xFFC2CEE6) : const Color(0xFF4C5B75),
      surfaceContainerLow: surface,
      outlineVariant: line,
      primaryContainer:
          dark ? const Color(0xFF223E78) : const Color(0xFFE7EEFF),
      onPrimaryContainer: dark ? Colors.white : AppColors.blue,
    );
    final base = ThemeData(
      useMaterial3: true,
      colorScheme: scheme,
      scaffoldBackgroundColor: canvas,
    );
    final text = base.textTheme.apply(bodyColor: ink, displayColor: ink);
    final shape = RoundedRectangleBorder(
      borderRadius: BorderRadius.circular(14),
    );
    const padding = EdgeInsets.symmetric(horizontal: 20, vertical: 14);
    const minimum = Size(48, 52);
    final border = OutlineInputBorder(borderRadius: BorderRadius.circular(14));
    return base.copyWith(
      textTheme: text.copyWith(
        headlineMedium: text.headlineMedium?.copyWith(
          fontWeight: FontWeight.w700,
          letterSpacing: -0.9,
          height: 1.13,
        ),
        titleLarge: text.titleLarge?.copyWith(
          fontWeight: FontWeight.w600,
          letterSpacing: -0.45,
        ),
        bodyLarge: text.bodyLarge?.copyWith(height: 1.45),
      ),
      appBarTheme: AppBarTheme(
        backgroundColor: canvas,
        foregroundColor: ink,
        elevation: 0,
        scrolledUnderElevation: 0,
        centerTitle: false,
        titleTextStyle: text.titleLarge?.copyWith(
          fontSize: 22,
          fontWeight: FontWeight.w700,
          letterSpacing: -0.5,
        ),
      ),
      cardTheme: CardThemeData(
        color: surface,
        surfaceTintColor: Colors.transparent,
        elevation: 1,
        shadowColor: Colors.black12,
        shape: RoundedRectangleBorder(
          borderRadius: BorderRadius.circular(20),
          side: BorderSide(color: line),
        ),
        margin: const EdgeInsets.symmetric(horizontal: 16, vertical: 6),
      ),
      elevatedButtonTheme: ElevatedButtonThemeData(
        style: ElevatedButton.styleFrom(
          elevation: 0,
          minimumSize: minimum,
          padding: padding,
          shape: shape,
          backgroundColor: AppColors.blue,
          foregroundColor: Colors.white,
          textStyle: text.labelLarge?.copyWith(
            fontSize: 16,
            fontWeight: FontWeight.w600,
          ),
        ),
      ),
      outlinedButtonTheme: OutlinedButtonThemeData(
        style: OutlinedButton.styleFrom(
          foregroundColor: primary,
          side: BorderSide(color: primary),
          shape: shape,
          minimumSize: minimum,
          padding: padding,
        ),
      ),
      navigationBarTheme: NavigationBarThemeData(
        height: 76,
        elevation: 0,
        backgroundColor: surface,
        indicatorColor: scheme.primaryContainer,
        iconTheme: WidgetStateProperty.resolveWith(
          (s) => IconThemeData(
            color:
                s.contains(WidgetState.selected)
                    ? primary
                    : scheme.onSurfaceVariant,
          ),
        ),
        labelTextStyle: WidgetStateProperty.resolveWith(
          (s) => TextStyle(
            fontWeight: FontWeight.w600,
            fontSize: 12,
            color:
                s.contains(WidgetState.selected)
                    ? primary
                    : scheme.onSurfaceVariant,
          ),
        ),
      ),
      drawerTheme: DrawerThemeData(backgroundColor: surface),
      bottomSheetTheme: BottomSheetThemeData(
        backgroundColor: surface,
        showDragHandle: true,
      ),
      inputDecorationTheme: InputDecorationTheme(
        filled: true,
        fillColor: surface,
        border: border,
        enabledBorder: border.copyWith(
          borderSide: BorderSide(color: scheme.outline),
        ),
        focusedBorder: border.copyWith(
          borderSide: BorderSide(color: primary, width: 2),
        ),
        errorMaxLines: 4,
        contentPadding: const EdgeInsets.all(16),
      ),
      dividerTheme: DividerThemeData(space: 1, color: line),
    );
  }
}
