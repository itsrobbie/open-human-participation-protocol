import 'package:flutter/material.dart';
import 'app_colors.dart';

class Brand extends StatelessWidget {
  const Brand({super.key});

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    return Row(
      mainAxisSize: MainAxisSize.min,
      children: [
        CustomPaint(
          size: const Size.square(36),
          painter: _SignalPainter(theme.colorScheme.primary),
        ),
        const SizedBox(width: 10),
        Flexible(
          child: Text(
            'OHPP',
            style: theme.textTheme.titleLarge?.copyWith(
              fontWeight: FontWeight.w800,
              letterSpacing: -0.7,
            ),
          ),
        ),
      ],
    );
  }
}

// The site's 100-unit Human Signal paths, mirrored around the centre.
class _SignalPainter extends CustomPainter {
  final Color blue;
  const _SignalPainter(this.blue);

  @override
  void paint(Canvas canvas, Size size) {
    canvas.scale(size.width / 100, size.height / 100);
    canvas.drawCircle(
      const Offset(50, 22),
      16.5,
      Paint()..color = AppColors.signal,
    );
    final arm =
        Path()
          ..moveTo(4, 14)
          ..lineTo(25, 35)
          ..lineTo(25, 36)
          ..quadraticBezierTo(25, 48, 42, 48)
          ..lineTo(47, 48)
          ..lineTo(47, 67)
          ..lineTo(42, 67)
          ..quadraticBezierTo(25, 67, 25, 83)
          ..lineTo(25, 93)
          ..lineTo(4, 93)
          ..lineTo(4, 81)
          ..quadraticBezierTo(4, 65, 16, 57)
          ..quadraticBezierTo(4, 49, 4, 32)
          ..close();
    final paint = Paint()..color = blue;
    canvas.drawPath(arm, paint);
    canvas.translate(100, 0);
    canvas.scale(-1, 1);
    canvas.drawPath(arm, paint);
  }

  @override
  bool shouldRepaint(_SignalPainter oldDelegate) => blue != oldDelegate.blue;
}

class SurfaceCard extends StatelessWidget {
  final Widget child;
  const SurfaceCard({super.key, required this.child});
  @override
  Widget build(BuildContext context) => Card(
    margin: EdgeInsets.zero,
    child: Padding(padding: const EdgeInsets.all(20), child: child),
  );
}

/// The site's signal.svg geometry, scaled into the available space.
class SignalIllustration extends CustomPainter {
  final Color blue;
  const SignalIllustration(this.blue);

  @override
  void paint(Canvas canvas, Size size) {
    canvas.scale(size.width / 620, size.height / 580);
    final paint =
        Paint()
          ..style = PaintingStyle.stroke
          ..strokeWidth = 1
          ..color = blue.withValues(alpha: 0.12);
    for (double x = 10; x < 620; x += 40) {
      canvas.drawLine(Offset(x, 10), Offset(x, 570), paint);
    }
    for (double y = 10; y < 580; y += 40) {
      canvas.drawLine(Offset(10, y), Offset(610, y), paint);
    }
    final arm = Path();
    for (double i = 0; i < 13; i++) {
      final x = 67 + 11 * i;
      final top = 279 - 5.8 * i;
      final bottom = 304 + 5.8 * i;
      arm
        ..moveTo(x, 49 + 10.4 * i)
        ..cubicTo(x, top - 25, 198 + 4 * i, top, 299, top)
        ..moveTo(x, 534 - 1.3 * i)
        ..lineTo(x, 487)
        ..cubicTo(x, 385 + 5 * i, 174 + 5 * i, bottom, 299, bottom);
    }
    paint
      ..color = blue
      ..strokeWidth = 5.4;
    canvas.drawPath(arm, paint);
    canvas.translate(620, 0);
    canvas.scale(-1, 1);
    canvas.drawPath(arm, paint);
    canvas.drawCircle(
      const Offset(310, 115),
      70,
      Paint()..color = AppColors.signal,
    );
  }

  @override
  bool shouldRepaint(SignalIllustration oldDelegate) =>
      blue != oldDelegate.blue;
}
