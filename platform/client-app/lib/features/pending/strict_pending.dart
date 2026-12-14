import 'dart:async';

import 'package:flutter/material.dart';

import 'exact_action_review.dart';
import 'strict_review_channel.dart';

/// Isolated Pending surface. No base request, offline queue or legacy
/// attestation path can consume an unavailable or interrupted review.
class StrictPending extends StatefulWidget {
  const StrictPending({super.key});

  @override
  State<StrictPending> createState() => _StrictPendingState();
}

class _StrictPendingState extends State<StrictPending>
    with WidgetsBindingObserver {
  final _bridge = StrictReviewBridge();
  StrictSessionHandle? _handle;
  ExactActionReviewData? _review;
  bool _ended = false;
  bool _recover = false;
  bool _reading = false;
  bool _choosing = false;
  String _message = 'Checking for a payment to review.';

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    unawaited(_open());
  }

  Future<void> _open() async {
    final handle = await _bridge.pending();
    if (handle == null) {
      _finish(StrictReviewOutcome.unavailable);
      return;
    }
    if (_ended) {
      await _bridge.cancel(handle);
      return;
    }
    _handle = handle;
    final opened = await _bridge.open(handle);
    final data = opened.data;
    if (_ended) return;
    if (data == null) {
      _stop(opened.status ?? StrictReviewOutcome.refused);
      return;
    }
    setState(() => _review = data);
    final status = await _bridge.watch(handle);
    if (!_choosing ||
        status == StrictReviewOutcome.revoked ||
        status == StrictReviewOutcome.interrupted ||
        status == StrictReviewOutcome.expired ||
        status == StrictReviewOutcome.unknown) {
      _stop(status);
    }
  }

  Future<void> _choose(bool confirm) async {
    final handle = _handle;
    if (_ended || _choosing || handle == null) return;
    setState(() {
      _choosing = true;
      _review = null;
      _message =
          confirm
              ? 'Use your device passcode privately when prompted. Only you should enter it. You can dismiss the prompt.'
              : 'Declining payment.';
    });
    // Publish the accessible handoff before asking native to proceed.
    await WidgetsBinding.instance.endOfFrame;
    if (_ended) return;
    final result =
        await (confirm ? _bridge.confirm(handle) : _bridge.decline(handle));
    if (result == StrictReviewOutcome.refused) {
      _stop(result);
    } else {
      _finish(result);
    }
  }

  void _finish(StrictReviewOutcome status) {
    if (_ended) return;
    _ended = true;
    setState(() {
      _review = null;
      _recover =
          status == StrictReviewOutcome.checking ||
          status == StrictReviewOutcome.unknown;
      _message = switch (status) {
        StrictReviewOutcome.posted =>
          'The Bank reports this payment was posted.',
        StrictReviewOutcome.noEffect =>
          'The Bank confirms this operation ended without a debit.',
        StrictReviewOutcome.unavailable => 'Payment review unavailable.',
        StrictReviewOutcome.left =>
          'You left payment review. Check the original payment.',
        StrictReviewOutcome.declined =>
          'Payment declined here. Bank status is unverified.',
        StrictReviewOutcome.expired =>
          'Payment review expired. Request a new review.',
        StrictReviewOutcome.cancelled =>
          'Passcode prompt dismissed. Check the original payment.',
        StrictReviewOutcome.interrupted =>
          'Review interrupted. Check the original payment.',
        StrictReviewOutcome.revoked => 'Payment review revoked.',
        StrictReviewOutcome.checking =>
          'Checking payment status with the Bank. Do not retry.',
        StrictReviewOutcome.unknown =>
          'Payment status unknown. Check the original payment before retrying.',
        StrictReviewOutcome.refused =>
          'Payment review failed. Check the original payment.',
      };
    });
  }

  void _stop(StrictReviewOutcome status) {
    if (_ended) return;
    final handle = _handle;
    _finish(status);
    if (handle == null) return;
    unawaited(
      _bridge.cancel(handle, back: status == StrictReviewOutcome.left).then((
        reply,
      ) {
        if (!mounted || _recover) return;
        if (reply == StrictReviewOutcome.unknown ||
            (_choosing && reply != StrictReviewOutcome.cancelled)) {
          setState(() {
            _message += ' Payment status unknown. Check the original payment.';
            _recover = true;
          });
        }
      }),
    );
  }

  Future<void> _read() async {
    final handle = _handle;
    if (handle == null || _reading) return;
    setState(() => _reading = true);
    final status = await _bridge.outcome(handle);
    if (!mounted) return;
    setState(() {
      _reading = false;
      _recover =
          status != StrictReviewOutcome.posted &&
          status != StrictReviewOutcome.noEffect;
      _message = switch (status) {
        StrictReviewOutcome.posted =>
          'The Bank reports this payment was posted.',
        StrictReviewOutcome.noEffect =>
          'The Bank confirms this operation ended without a debit.',
        _ => 'Payment status unknown. Check the original payment.',
      };
    });
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    if (state != AppLifecycleState.resumed) {
      _stop(StrictReviewOutcome.interrupted);
    }
  }

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    if (ModalRoute.isCurrentOf(context) == false ||
        !TickerMode.valuesOf(context).enabled) {
      _stop(StrictReviewOutcome.interrupted);
    }
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    final handle = _handle;
    if (!_ended && handle != null) unawaited(_bridge.cancel(handle));
    _ended = true;
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final review = _review;
    return Scaffold(
      appBar: AppBar(
        title: const Text('Pending'),
        actions: [
          if (_recover)
            TextButton(
              key: const Key('ohpp.pending.payment.recover'),
              onPressed: _reading ? null : _read,
              child: const Text('Check status'),
            ),
        ],
        automaticallyImplyLeading: false,
        leading:
            _ended
                ? null
                : IconButton(
                  key: const Key('ohpp.pending.payment.back'),
                  tooltip: 'Leave review',
                  icon: const Icon(Icons.arrow_back),
                  onPressed: () => _stop(StrictReviewOutcome.left),
                ),
      ),
      body: SafeArea(
        child:
            review != null
                ? ExactActionReview(
                  key: ValueKey(_handle!.value),
                  data: review,
                  onConfirm: () => _choose(true),
                  onDecline: () => _choose(false),
                )
                : SingleChildScrollView(
                  padding: const EdgeInsets.all(24),
                  child: Focus(
                    key: ValueKey(_message),
                    autofocus: true,
                    child: Semantics(
                      liveRegion: true,
                      child: Text(
                        _message,
                        key: const Key('ohpp.pending.payment.status'),
                      ),
                    ),
                  ),
                ),
      ),
    );
  }
}
