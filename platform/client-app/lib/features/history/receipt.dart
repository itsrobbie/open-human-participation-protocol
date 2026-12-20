/// Presentation of an identity-scoped history item. Only the provider can
/// decide which answers may be shown. Never reconstruct one from evidence.
class Receipt {
  final Map<String, dynamic> item;
  const Receipt(this.item);

  String? field(String key) {
    final value = item[key];
    return value is String && value.trim().isNotEmpty ? value : null;
  }

  String get question =>
      field('actionSummary') ?? field('summary') ?? 'Question unavailable';
  String get service => field('appId') ?? 'Unknown service';
  String? get reference => field('requestId') ?? field('id');
  String get status => field('status')?.toLowerCase() ?? 'unknown';
  String get statusLabel => switch (status) {
    'resolved' || 'auto' => 'Resolved',
    'expired' => 'Expired',
    'cancelled' => 'Cancelled',
    'pending' => 'Pending',
    _ => 'Status unavailable',
  };
  bool get answered => status == 'resolved' || status == 'auto';
  // Owner history can show that a delegate replied, never what they chose.
  // Withhold proof too when the provider omitted the public answer.
  String? get answer {
    final type = field('type')?.toLowerCase();
    if (!answered ||
        field('resolutionMethod')?.toLowerCase() == 'delegated' ||
        item['requiresDevice'] == true ||
        item['masked'] == true ||
        (type != null && type != 'select' && type != 'multiselect')) {
      return null;
    }
    return field('answerSummary');
  }

  String? get evidence => answer == null ? null : field('attestationPayload');

  bool get automatic =>
      answered &&
      (field('resolutionMethod') == 'AutoApproved' ||
          (field('resolutionMethod') == null &&
              (status == 'auto' || field('ruleName') != null)));
  String? get method =>
      !answered
          ? null
          : switch (field('resolutionMethod')) {
            'Device' => 'Direct from device',
            'WebApproval' => 'Direct from browser',
            'Delegated' => 'Delegated',
            _ => automatic ? 'Automatic rule' : 'Method unavailable',
          };

  String? get created => _date(field('createdAt') ?? field('timestamp'));
  String? get recorded => _date(field('resolvedAt'));
  String? _date(String? value) {
    if (value == null) return null;
    final zoned = RegExp(r'(Z|[+-]\d\d:?\d\d)$').hasMatch(value);
    final dt = DateTime.tryParse(zoned ? value : '${value}Z')?.toUtc();
    if (dt == null) return null;
    final iso = dt.toIso8601String();
    return '${iso.substring(0, 10)} · ${iso.substring(11, 16)} UTC';
  }
}
