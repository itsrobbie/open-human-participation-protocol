/// Keep the provider's exact option label, including whitespace. An option
/// key by itself cannot tell us which meaning the account holder accepted.
class RuleScope {
  final Map<String, dynamic> rule;
  const RuleScope(this.rule);
  bool get device => rule['authLevel'] == 'requiredDevice';
  bool get automatic => rule['autoRespondEnabled'] == true;
  bool get managed =>
      device ||
      automatic ||
      conditions.any((c) => c['field'] == 'autoRespondOptionLabel');
  Iterable<Map> get conditions =>
      (rule['conditions'] as List? ?? const []).whereType<Map>();
  String get service => rule['appId'] ?? 'all services';

  String? _exact(String field) {
    final matches = conditions.where(
      (c) => c['field'] == field && c['operator'] == 'equals',
    );
    if (matches.length != 1) return null;
    final value = matches.single['value'];
    return value is String && value.trim().isNotEmpty ? value : null;
  }

  String get description {
    final category = _exact('category');
    final label = _exact('autoRespondOptionLabel');
    final key = rule['autoRespondOption'];
    final scope = category != null ? '$service · $category' : service;
    if (device) {
      return '$scope\nEnrolled iPhone and Face ID required. Without that phone, questions can go unanswered. Turning this off won’t release earlier questions.';
    }
    if (managed) {
      if (!automatic ||
          category == null ||
          label == null ||
          key is! String ||
          key.isEmpty ||
          rule['appId'] == null ||
          conditions.length != 2 ||
          rule['authLevel'] != 'none' ||
          (rule['autoRespondValue'] ?? '') != '') {
        return '$scope\nChoose again in Portal before relying on this choice.${key == null ? '' : ' Saved key · $key'}';
      }
      return '$scope\nAutomatic answer “$label” · key $key\nOnly for future eligible questions while enabled. The key and label must match. The question itself can change.';
    }
    return [
      'For $service',
      for (final condition in conditions) describeCondition(condition),
    ].join('\n');
  }
}

String describeCondition(Map condition) {
  final field = switch (condition['field']) {
    'appId' => 'Service',
    'type' => 'Question type',
    'summary' => 'Summary',
    'description' => 'Description',
    'category' => 'Category',
    _ => condition['field'],
  };
  final operator = switch (condition['operator']) {
    'notEquals' => 'doesn’t equal',
    'equals' => 'is',
    _ => condition['operator'],
  };
  return '$field $operator “${condition['value']}”';
}
