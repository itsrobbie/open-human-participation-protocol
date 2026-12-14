import 'package:flutter/services.dart';

import 'exact_action_review.dart';

class StrictSessionHandle {
  final String value;
  const StrictSessionHandle(this.value);
}

enum StrictReviewOutcome {
  refused,
  unavailable,
  checking,
  unknown,
  expired,
  cancelled,
  interrupted,
  revoked,
  declined,
  posted,
  noEffect,
  left,
}

/// One bridge per visit. No credentials, originals, signatures, or proof
/// bytes cross this channel. Native owns the slot and all signing inputs.
class StrictReviewBridge {
  static const defaultChannel = MethodChannel('dev.ohpp/strict-review/v1');
  final MethodChannel _channel;
  final _retired = <String>{};

  StrictReviewBridge({MethodChannel? channel})
    : _channel = channel ?? defaultChannel;

  Future<StrictSessionHandle?> pending() async {
    try {
      final value = await _channel.invokeMethod<String>('pending');
      if (value != null && RegExp(r'^[a-zA-Z0-9_-]{1,128}$').hasMatch(value)) {
        return StrictSessionHandle(value);
      }
    } catch (_) {
      return null;
    }
    return null;
  }

  Future<Map<dynamic, dynamic>?> _call(
    String method,
    StrictSessionHandle handle,
  ) async {
    try {
      final reply = await _channel.invokeMapMethod<dynamic, dynamic>(method, {
        'handle': handle.value,
      });
      if (reply?['handle'] == handle.value) return reply;
    } on MissingPluginException {
      return {'status': 'unavailable', 'handle': handle.value};
    } catch (_) {
      return null;
    }
    return null;
  }

  // The v1 template is closed. Native supplies every material value in
  // order, including the destination revision alongside its identifier.
  static const _labels = {
    'bank': 'Bank',
    'action': 'Action',
    'source': 'From',
    'beneficiary': 'Beneficiary',
    'destination': 'Destination',
    'amount': 'Amount',
    'fee': 'Fee',
    'total': 'Total debit',
    'reference': 'Reference',
    'execution': 'Execution',
    'destinationRevision': 'Destination revision',
  };

  Future<({ExactActionReviewData? data, StrictReviewOutcome? status})> open(
    StrictSessionHandle handle,
  ) async {
    const refused = (data: null, status: StrictReviewOutcome.refused);
    if (_retired.contains(handle.value)) return refused;
    final reply = await _call('open', handle);
    if (_retired.contains(handle.value) || reply == null) return refused;
    if (reply.length == 2) return (data: null, status: _decode('open', reply));
    if (reply.length != 3 || reply['status'] != 'review') return refused;
    final data = _snapshot(reply);
    return data == null ? refused : (data: data, status: null);
  }

  ExactActionReviewData? _snapshot(Map<dynamic, dynamic> reply) {
    final rows = reply['fields'];
    if (rows is! List || rows.length != _labels.length) return null;
    final fields = <ExactActionField>[];
    for (final item in _labels.entries) {
      final row = rows[fields.length];
      if (row is! Map || row.length != 2 || row['key'] != item.key) return null;
      final value = row['value'];
      if (value is! String ||
          value.length > 512 ||
          !RegExp(r'^[ -~]+$').hasMatch(value) ||
          value.trim().isEmpty) {
        return null;
      }
      fields.add(
        ExactActionField(key: item.key, label: item.value, value: value),
      );
    }
    return ExactActionReviewData(
      heading: 'Review payment',
      fields: fields,
      confirmLabel: 'Confirm payment',
      declineLabel: 'Decline payment',
    );
  }

  Future<StrictReviewOutcome> _status(
    String method,
    StrictSessionHandle handle,
  ) async {
    final exit = method == 'cancel' || method == 'back' || method == 'outcome';
    if (!exit && _retired.contains(handle.value)) {
      return StrictReviewOutcome.refused;
    }
    final reply = await _call(method, handle);
    if (reply == null ||
        reply.length != 2 ||
        (!exit && _retired.contains(handle.value))) {
      return StrictReviewOutcome.refused;
    }
    return _decode(method, reply);
  }

  StrictReviewOutcome _decode(String method, Map<dynamic, dynamic> reply) {
    return switch (reply['status']) {
      'posted' when method == 'outcome' => StrictReviewOutcome.posted,
      'no-effect' when method == 'outcome' => StrictReviewOutcome.noEffect,
      'checking' when method == 'outcome' => StrictReviewOutcome.checking,
      'unavailable' => StrictReviewOutcome.unavailable,
      'checking' when method == 'confirm' => StrictReviewOutcome.checking,
      'unknown' => StrictReviewOutcome.unknown,
      'expired' => StrictReviewOutcome.expired,
      'cancelled'
          when method == 'confirm' || method == 'cancel' || method == 'back' =>
        StrictReviewOutcome.cancelled,
      'declined' when method == 'decline' => StrictReviewOutcome.declined,
      'interrupted' => StrictReviewOutcome.interrupted,
      'revoked' => StrictReviewOutcome.revoked,
      _ => StrictReviewOutcome.refused,
    };
  }

  Future<StrictReviewOutcome> confirm(StrictSessionHandle handle) =>
      _status('confirm', handle);
  Future<StrictReviewOutcome> decline(StrictSessionHandle handle) =>
      _status('decline', handle);
  Future<StrictReviewOutcome> watch(StrictSessionHandle handle) =>
      _status('watch', handle);
  Future<StrictReviewOutcome> outcome(StrictSessionHandle handle) =>
      _status('outcome', handle);
  Future<StrictReviewOutcome> cancel(
    StrictSessionHandle handle, {
    bool back = false,
  }) {
    invalidate(handle);
    return _status(back ? 'back' : 'cancel', handle);
  }

  void invalidate(StrictSessionHandle handle) => _retired.add(handle.value);
}
