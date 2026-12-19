import 'dart:async';
import 'dart:convert';

import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:ohpp_client/features/pending/request_detail_sheet.dart';
import 'package:ohpp_client/features/pending/strict_pending.dart';
import 'package:ohpp_client/shared/models/enums.dart';
import 'package:ohpp_client/shared/models/participation_request.dart';
import 'package:ohpp_client/shared/providers/attestation_service_provider.dart';
import 'package:ohpp_client/shared/providers/pending_provider.dart';

class PendingScreen extends ConsumerWidget {
  const PendingScreen({
    super.key,
    this.strictReview = const bool.fromEnvironment('OHPP_STRICT_REVIEW'),
  });

  // Selects a surface only. No flag installs credentials or trust.
  final bool strictReview;

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    if (strictReview) return const StrictPending();
    final state = ref.watch(pendingProvider);
    final refresh = ref.read(pendingProvider.notifier).refresh;
    final theme = Theme.of(context);
    final count = state.requests.length;
    return Scaffold(
      appBar: AppBar(
        title: const Text('Questions'),
        actions: [
          if (state.offlineQueueCount > 0)
            Tooltip(
              message: 'Waiting for delivery',
              child: Badge(
                key: const Key('pending-queue-badge'),
                label: Text('${state.offlineQueueCount}'),
                child: const Icon(Icons.cloud_upload_outlined),
              ),
            ),
          IconButton(
            tooltip: 'Refresh questions',
            icon: const Icon(Icons.refresh),
            onPressed: state.isLoading ? null : refresh,
          ),
        ],
      ),
      body: RefreshIndicator(
        key: const Key('pending-refresh'),
        onRefresh: refresh,
        child: ListView(
          key: const Key('pending-list'),
          physics: const AlwaysScrollableScrollPhysics(),
          padding: const EdgeInsets.only(bottom: 32),
          children: [
            if (state.isLoading)
              const LinearProgressIndicator(key: Key('pending-skeleton')),
            if (state.error != null)
              Padding(
                key: const Key('pending-error'),
                padding: const EdgeInsets.all(24),
                child: Column(
                  children: [
                    Icon(
                      Icons.cloud_off_outlined,
                      size: 40,
                      color: theme.colorScheme.error,
                    ),
                    const SizedBox(height: 16),
                    Text(
                      'Couldn’t update questions',
                      style: theme.textTheme.titleLarge,
                      textAlign: TextAlign.center,
                    ),
                    const SizedBox(height: 8),
                    const Text(
                      'Check your connection and retry. If this continues, check your device setup in Account.',
                      textAlign: TextAlign.center,
                    ),
                    const SizedBox(height: 16),
                    FilledButton.icon(
                      key: const Key('pending-retry'),
                      onPressed: refresh,
                      icon: const Icon(Icons.refresh),
                      label: const Text('Retry'),
                    ),
                  ],
                ),
              )
            else if (count == 0 && !state.isLoading)
              Padding(
                key: const Key('pending-empty'),
                padding: const EdgeInsets.fromLTRB(32, 64, 32, 16),
                child: Column(
                  children: [
                    Icon(
                      Icons.mark_email_read_outlined,
                      size: 56,
                      color: theme.colorScheme.primary,
                    ),
                    const SizedBox(height: 16),
                    Text(
                      'No questions waiting',
                      style: theme.textTheme.titleLarge,
                      textAlign: TextAlign.center,
                    ),
                    const SizedBox(height: 8),
                    const Text(
                      'Questions from connected services appear here. Open Services and tap Connect to scan a QR code or paste a link.',
                      textAlign: TextAlign.center,
                    ),
                  ],
                ),
              )
            else if (count > 0) ...[
              Padding(
                padding: const EdgeInsets.fromLTRB(20, 8, 20, 12),
                child: Text(
                  '$count waiting for you',
                  style: theme.textTheme.titleMedium,
                ),
              ),
              for (final (index, item) in state.requests.indexed)
                _card(context, ref, item, index),
            ],
          ],
        ),
      ),
    );
  }

  Widget _card(
    BuildContext context,
    WidgetRef ref,
    Map<String, dynamic> item,
    int index,
  ) {
    final request = ParticipationRequest.fromJson(item);
    final theme = Theme.of(context);
    final remaining = request.expiry?.difference(DateTime.now());
    final urgent = remaining != null && remaining.inMinutes < 15;
    final supported = RequestType.values.any(
      (type) => type.name == item['type']?.toString().toLowerCase(),
    );
    return Card(
      key:
          request.requestId.isEmpty
              ? Key('pending-card-$index')
              : Key('ohpp.pending.card.${request.requestId}'),
      child: InkWell(
        onTap:
            supported && !ref.read(pendingProvider).isLoading
                ? () => _open(context, ref, item, request)
                : null,
        child: Padding(
          padding: const EdgeInsets.all(18),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Text(
                request.appId,
                style: theme.textTheme.labelLarge?.copyWith(
                  color: theme.colorScheme.primary,
                ),
              ),
              const SizedBox(height: 6),
              Text(request.summary, style: theme.textTheme.titleLarge),
              const SizedBox(height: 12),
              if (request.requiresDevice)
                const Text('Enrolled iPhone and Face ID required'),
              Row(
                children: [
                  Expanded(
                    child: Text(
                      !supported
                          ? 'Unsupported question format'
                          : switch (request.type) {
                            RequestType.select => 'Choose one',
                            RequestType.multiselect => 'Choose one or more',
                            RequestType.text => 'Write an answer',
                            RequestType.number => 'Enter a number',
                            RequestType.date => 'Choose a date',
                            RequestType.datetime => 'Choose a date and time',
                            RequestType.signature => 'Handwriting unavailable',
                          },
                      style: theme.textTheme.bodyMedium?.copyWith(
                        color: theme.colorScheme.onSurfaceVariant,
                      ),
                    ),
                  ),
                  if (supported) const Icon(Icons.chevron_right),
                ],
              ),
              if (urgent)
                Text(
                  remaining.isNegative
                      ? 'Expired'
                      : remaining.inMinutes < 5
                      ? 'Under 5 minutes left'
                      : 'Under 15 minutes left',
                  key: const Key('urgent-badge'),
                  style: TextStyle(color: theme.colorScheme.error),
                ),
            ],
          ),
        ),
      ),
    );
  }

  Future<void> _open(
    BuildContext context,
    WidgetRef ref,
    Map<String, dynamic> item,
    ParticipationRequest request,
  ) async {
    // A refresh can remove or replace a request during review. Never carry a
    // draft to different content or a different device requirement.
    bool current(PendingState state) =>
        state.error == null &&
        state.requests.any(
          (r) =>
              r['requestId'] == request.requestId &&
              (identical(item, r) || jsonEncode(item) == jsonEncode(r)),
        );
    final result = await showModalBottomSheet<SubmitResult>(
      context: context,
      isScrollControlled: true,
      useSafeArea: true,
      isDismissible: false,
      enableDrag: false,
      showDragHandle: false,
      builder:
          (_) => Consumer(
            builder: (context, ref, _) {
              final state = ref.watch(pendingProvider);
              return RequestDetailSheet(
                request: request,
                masked: item['masked'] == true,
                unavailable: state.error == null && !current(state),
                refreshFailed: state.error != null,
                onRefresh: () async {
                  await ref.read(pendingProvider.notifier).refresh();
                  return context.mounted && current(ref.read(pendingProvider));
                },
                onSubmit: (answer) async {
                  if (!current(ref.read(pendingProvider))) {
                    return const SubmitResult(success: false);
                  }
                  return ref
                      .read(attestationServiceProvider)
                      .submit(request, answer);
                },
              );
            },
          ),
    );
    if (!context.mounted || result == null) return;
    final notifier = ref.read(pendingProvider.notifier);
    if (result.success) notifier.removeById(request.requestId);
    unawaited(notifier.refresh());
    if (!result.success) return;
    ScaffoldMessenger.of(context)
      ..clearSnackBars()
      ..showSnackBar(
        SnackBar(
          content: Column(
            mainAxisSize: MainAxisSize.min,
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Text(
                result.queued
                    ? 'Saved on this phone. Waiting for delivery.'
                    : 'Response submitted',
              ),
              if (!result.queued)
                const Text(
                  'Open History for the provider’s record. Check with the service for the outcome.',
                ),
            ],
          ),
        ),
      );
  }
}
