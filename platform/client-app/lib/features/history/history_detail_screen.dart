import 'package:flutter/material.dart';
import 'receipt.dart';

class HistoryDetailScreen extends StatelessWidget {
  final Map<String, dynamic> entry;
  const HistoryDetailScreen({super.key, required this.entry});

  @override
  Widget build(BuildContext context) {
    final receipt = Receipt(entry);
    final theme = Theme.of(context);
    final text = theme.textTheme;
    final colors = theme.colorScheme;
    Widget info(String label, String value, {Key? key}) => Padding(
      key: key,
      padding: const EdgeInsets.only(top: 16),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Text(
            label,
            style: text.labelLarge?.copyWith(color: colors.onSurfaceVariant),
          ),
          const SizedBox(height: 4),
          Text(value, style: text.bodyLarge),
        ],
      ),
    );
    return Scaffold(
      appBar: AppBar(title: const Text('Answer record')),
      body: SafeArea(
        child: SingleChildScrollView(
          padding: const EdgeInsets.fromLTRB(20, 12, 20, 32),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              if (receipt.field('appName') case final name?
                  when name != receipt.service)
                Text(name, style: text.titleMedium),
              Text(
                receipt.service,
                style: text.bodyMedium?.copyWith(color: colors.primary),
              ),
              const SizedBox(height: 8),
              Text(receipt.question, style: text.headlineSmall),
              const SizedBox(height: 16),
              Card(
                margin: EdgeInsets.zero,
                child: Padding(
                  padding: const EdgeInsets.all(18),
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text(
                        receipt.statusLabel,
                        key: const Key('detail-status-badge'),
                        style: text.labelLarge?.copyWith(color: colors.primary),
                      ),
                      if (receipt.answered) ...[
                        const SizedBox(height: 8),
                        Text(
                          receipt.answer ?? 'Answer unavailable',
                          style: text.titleLarge,
                        ),
                        const SizedBox(height: 6),
                        Text(receipt.method!),
                        if (receipt.field('ruleName') case final rule?
                            when receipt.automatic)
                          Text(rule, key: const Key('detail-rule-info')),
                      ],
                      if (receipt.recorded case final recorded?)
                        Text('Recorded $recorded'),
                      if (receipt.answered) ...[
                        const Divider(height: 24),
                        const Text(
                          'Service receipt is unconfirmed. Check with the service for the outcome.',
                        ),
                      ],
                    ],
                  ),
                ),
              ),
              if (receipt.field('description') case final description?)
                info('Description', description),
              if (receipt.field('transactionLabel') ??
                      receipt.field('transactionId')
                  case final transaction?)
                info(
                  'Transaction',
                  transaction,
                  key: const Key('detail-transaction'),
                ),
              if (receipt.created case final created?)
                info('Received', created),
              if (receipt.field('deviceName') case final device?)
                info('Device', device),
              if (receipt.reference case final reference?)
                info('Reference', reference),
              if (receipt.evidence case final payload?) ...[
                const SizedBox(height: 12),
                ExpansionTile(
                  key: const Key('detail-attestation-toggle'),
                  tilePadding: EdgeInsets.zero,
                  title: const Text('Attestation details'),
                  expandedCrossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    const Text('Payload'),
                    Text(
                      payload,
                      key: const Key('detail-attestation-payload'),
                      style: const TextStyle(fontFamily: 'monospace'),
                    ),
                    if (receipt.field('deviceSignature') case final signature?)
                      info('Signature', signature),
                  ],
                ),
              ],
            ],
          ),
        ),
      ),
    );
  }
}
