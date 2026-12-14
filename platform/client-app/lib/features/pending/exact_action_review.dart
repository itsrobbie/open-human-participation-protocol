import 'package:flutter/material.dart';

/// One immutable material field for exact-action review. The visible and
/// accessibility strings are the same supplied [label] and [value]; there
/// is no separate semantics override.
@immutable
class ExactActionField {
  final String key;
  final String label;
  final String value;

  const ExactActionField({
    required this.key,
    required this.label,
    required this.value,
  });

  /// The single string used for both visual and accessibility presentation.
  String get spoken => '$label: $value';
}

/// Immutable ordered data contract for exact-action review. The supplied
/// field list is defensively copied to an unmodifiable snapshot at
/// construction, so later mutation of the caller's list cannot change
/// held order or content. The widget only presents the snapshot and
/// returns one deliberate choice; it performs no submission or signing.
@immutable
class ExactActionReviewData {
  final String heading;
  final List<ExactActionField> fields;
  final String confirmLabel;
  final String declineLabel;

  ExactActionReviewData({
    required this.heading,
    required List<ExactActionField> fields,
    required this.confirmLabel,
    required this.declineLabel,
  }) : fields = List.unmodifiable(fields);
}

/// Accessible exact-action review view with one-choice session ownership.
///
/// One review session (one widget identity in the tree) consumes exactly
/// one deliberate choice: the first Confirm or Decline tap synchronously
/// closes both controls for that snapshot; rebuilds and repeat taps stay
/// inert. A fresh admitted review uses a distinct widget/session identity
/// from the caller. Nothing is submitted during review itself.
class ExactActionReview extends StatefulWidget {
  final ExactActionReviewData data;
  final VoidCallback onConfirm;
  final VoidCallback onDecline;

  const ExactActionReview({
    super.key,
    required this.data,
    required this.onConfirm,
    required this.onDecline,
  });

  @override
  State<ExactActionReview> createState() => _ExactActionReviewState();
}

class _ExactActionReviewState extends State<ExactActionReview> {
  bool _choiceConsumed = false;

  void _choose(VoidCallback callback) {
    if (_choiceConsumed) return;
    _choiceConsumed = true;
    callback();
    if (mounted) setState(() {});
  }

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final consumed = _choiceConsumed;
    return ListView(
      padding: const EdgeInsets.fromLTRB(24, 24, 24, 32),
      children: [
        Semantics(
          header: true,
          container: true,
          child: Focus(
            autofocus: true,
            child: Text(
              widget.data.heading,
              style: theme.textTheme.headlineSmall?.copyWith(fontWeight: FontWeight.w700),
            ),
          ),
        ),
        const SizedBox(height: 20),
        for (final field in widget.data.fields) ...[
          _FieldRow(field: field),
          const SizedBox(height: 14),
        ],
        const SizedBox(height: 12),
        OutlinedButton(
          key: const Key('ohpp.pending.payment.decline'),
          onPressed: consumed ? null : () => _choose(widget.onDecline),
          child: Text(widget.data.declineLabel),
        ),
        const SizedBox(height: 12),
        ElevatedButton(
          key: const Key('ohpp.pending.payment.confirm'),
          onPressed: consumed ? null : () => _choose(widget.onConfirm),
          style: ElevatedButton.styleFrom(
            foregroundColor: Colors.white,
            textStyle: const TextStyle(fontSize: 16, fontWeight: FontWeight.w600, fontFamily: 'Roboto'),
          ),
          child: Text(widget.data.confirmLabel),
        ),
      ],
    );
  }
}

class _FieldRow extends StatelessWidget {
  final ExactActionField field;
  const _FieldRow({required this.field});

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    return Semantics(
      container: true,
      label: field.spoken,
      child: ExcludeSemantics(
        child: LayoutBuilder(
          builder: (context, constraints) {
            if (constraints.maxWidth < 360) {
              return Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Text(
                    field.label,
                    style: theme.textTheme.bodyMedium?.copyWith(
                      fontWeight: FontWeight.w600,
                      color: theme.colorScheme.onSurfaceVariant,
                    ),
                  ),
                  const SizedBox(height: 2),
                  Text(
                    field.value,
                    style: theme.textTheme.bodyLarge,
                    overflow: TextOverflow.visible,
                    softWrap: true,
                  ),
                ],
              );
            }
            return Row(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                SizedBox(
                  width: 150,
                  child: Text(
                    field.label,
                    style: theme.textTheme.bodyMedium?.copyWith(
                      fontWeight: FontWeight.w600,
                      color: theme.colorScheme.onSurfaceVariant,
                    ),
                  ),
                ),
                const SizedBox(width: 12),
                Expanded(
                  child: Text(
                    field.value,
                    style: theme.textTheme.bodyLarge,
                    overflow: TextOverflow.visible,
                    softWrap: true,
                  ),
                ),
              ],
            );
          },
        ),
      ),
    );
  }
}
