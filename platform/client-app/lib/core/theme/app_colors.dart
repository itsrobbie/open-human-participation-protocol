import 'package:flutter/material.dart';

/// Human Signal palette. Use the active color scheme for foregrounds.
class AppColors {
  AppColors._();

  static const Color blue = Color(0xFF184BEB);
  static const Color ink = Color(0xFF101D3B);
  static const Color paper = Color(0xFFF8F7F2);
  static const Color signal = Color(0xFFFF5B30);

  // Existing feature aliases
  static const Color indigo = blue;
  static const Color indigoLight = Color(0xFF91B6FF);
  static const Color indigoDark = Color(0xFF1038B0);

  // Accent - Emerald
  static const Color emerald = Color(0xFF10B981);
  static const Color emeraldLight = Color(0xFF34D399);
  static const Color emeraldDark = Color(0xFF059669);

  // Neutrals - Slate
  static const Color slate900 = ink;
  static const Color slate800 = Color(0xFF1E293B);
  static const Color slate700 = Color(0xFF334155);
  static const Color slate600 = Color(0xFF475569);
  static const Color slate500 = Color(0xFF64748B);
  static const Color slate400 = Color(0xFF94A3B8);
  static const Color slate300 = Color(0xFFCBD5E1);
  static const Color slate200 = Color(0xFFE2E8F0);
  static const Color slate100 = Color(0xFFF1F5F9);
  static const Color slate50 = paper;

  // Semantic
  static const Color red = Color(0xFFEF4444);
  static const Color amber = Color(0xFFF59E0B);
  static const Color green = Color(0xFF22C55E);

  // Status
  static const Color pending = amber;
  static const Color resolved = emerald;
  static const Color expired = slate400;
  static const Color cancelled = red;
}
