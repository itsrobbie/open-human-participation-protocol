import 'package:flutter/material.dart';

import 'rule_scope.dart';

/// Rule editor for creating/editing participation rules with conditions.
class RuleEditorScreen extends StatefulWidget {
  final Map<String, dynamic>? existingRule;
  final void Function(Map<String, dynamic> rule) onSave;

  const RuleEditorScreen({super.key, this.existingRule, required this.onSave});

  @override
  State<RuleEditorScreen> createState() => _RuleEditorScreenState();
}

class _RuleEditorScreenState extends State<RuleEditorScreen> {
  late TextEditingController _nameController;
  String _authLevel = 'biometric';
  bool _autoRespond = false;
  List<Map<String, dynamic>> _conditions = [];
  String? _nameError;

  @override
  void initState() {
    super.initState();
    final rule = widget.existingRule;
    _nameController = TextEditingController(
      text: rule?['name'] as String? ?? '',
    );
    _authLevel = rule?['authLevel'] as String? ?? 'biometric';
    _autoRespond = rule?['autoRespondEnabled'] as bool? ?? false;
    _conditions =
        (rule?['conditions'] as List?)
            ?.map((c) => Map<String, dynamic>.from(c as Map))
            .toList() ??
        [];
  }

  @override
  void dispose() {
    _nameController.dispose();
    super.dispose();
  }

  void _save() {
    if (_nameController.text.trim().isEmpty) {
      setState(() => _nameError = 'Name is required');
      return;
    }
    setState(() => _nameError = null);

    widget.onSave({
      // The provider replaces the rule on PUT. Keep fields this editor does not expose.
      ...?widget.existingRule,
      'name': _nameController.text.trim(),
      'authLevel': _authLevel,
      'autoRespondEnabled': _autoRespond,
      'conditions': _conditions,
    });
  }

  void _addCondition() {
    showModalBottomSheet(
      context: context,
      isScrollControlled: true,
      builder:
          (ctx) => _ConditionEditorSheet(
            onSave: (condition) {
              setState(() => _conditions.add(condition));
              Navigator.pop(ctx);
            },
          ),
    );
  }

  void _removeCondition(int index) {
    setState(() => _conditions.removeAt(index));
  }

  @override
  Widget build(BuildContext context) {
    final isEditing = widget.existingRule != null;
    final scope = RuleScope(widget.existingRule ?? {});

    return Scaffold(
      appBar: AppBar(
        title: Text(isEditing ? 'Edit Rule' : 'New Rule'),
        actions: [
          TextButton(
            key: const Key('rule-save-button'),
            onPressed: _save,
            child: const Text('Save'),
          ),
        ],
      ),
      body: SingleChildScrollView(
        padding: const EdgeInsets.all(24),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            _buildNameField(),
            const SizedBox(height: 24),
            if (scope.managed)
              Text(scope.description)
            else ...[
              Text(
                'Applies to ${scope.service}',
                style: Theme.of(context).textTheme.titleMedium,
              ),
              const Text(
                'All conditions must match. With no conditions, this covers every question in scope. A matching rule can prevent a lower priority automatic answer.',
              ),
              const SizedBox(height: 16),
              _buildConditionsSection(),
              const SizedBox(height: 20),
              _buildAuthLevelSection(),
            ],
            const Divider(height: 32),
            const Text(
              'Manage automatic answers and iPhone requirements in your provider’s Portal. This editor can’t turn off required device checks.',
            ),
          ],
        ),
      ),
    );
  }

  Widget _buildNameField() {
    return TextField(
      key: const Key('rule-name-field'),
      controller: _nameController,
      decoration: InputDecoration(
        labelText: 'Rule name',
        hintText: 'e.g. Visit questions',
        errorText: _nameError,
      ),
      onChanged: (_) {
        if (_nameError != null) setState(() => _nameError = null);
      },
    );
  }

  Widget _buildConditionsSection() {
    return Column(
      key: const Key('rule-conditions-list'),
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Wrap(
          spacing: 16,
          crossAxisAlignment: WrapCrossAlignment.center,
          children: [
            Text('Conditions', style: Theme.of(context).textTheme.titleMedium),
            TextButton.icon(
              key: const Key('rule-add-condition'),
              onPressed: _addCondition,
              icon: const Icon(Icons.add),
              label: const Text('Add'),
            ),
          ],
        ),
        if (_conditions.isEmpty)
          const Text('No conditions')
        else
          ...List.generate(
            _conditions.length,
            (i) => Card(
              margin: const EdgeInsets.only(bottom: 8),
              child: ListTile(
                title: Text(describeCondition(_conditions[i])),
                trailing: IconButton(
                  key: Key('ohpp.rule.remove-condition.$i'),
                  tooltip: 'Remove condition',
                  icon: const Icon(Icons.close),
                  onPressed: () => _removeCondition(i),
                ),
              ),
            ),
          ),
      ],
    );
  }

  Widget _buildAuthLevelSection() {
    return Column(
      key: const Key('rule-auth-level'),
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Text(
          'Preferred device check',
          style: Theme.of(context).textTheme.titleMedium,
        ),
        const Text(
          'This phone still applies its own checks. Saving a preference here won’t change how this app verifies an answer.',
        ),
        const SizedBox(height: 12),
        Wrap(
          spacing: 8,
          runSpacing: 6,
          children: [
            for (final choice
                in const {
                  'biometric': 'Biometric',
                  'devicePasscode': 'Passcode',
                  'none': 'None',
                }.entries)
              ChoiceChip(
                key: Key('ohpp.rule.auth-level.${choice.key}'),
                label: Text(choice.value),
                selected: _authLevel == choice.key,
                onSelected: (_) => setState(() => _authLevel = choice.key),
              ),
          ],
        ),
      ],
    );
  }
}

class _ConditionEditorSheet extends StatefulWidget {
  final void Function(Map<String, dynamic> condition) onSave;

  const _ConditionEditorSheet({required this.onSave});

  @override
  State<_ConditionEditorSheet> createState() => _ConditionEditorSheetState();
}

class _ConditionEditorSheetState extends State<_ConditionEditorSheet> {
  String _field = 'summary';
  String _operator = 'equals';
  final _valueController = TextEditingController();

  static const _fields = [
    'Summary',
    'Category',
    'App ID',
    'Type',
    'Description',
  ];
  static const _fieldValues = [
    'summary',
    'category',
    'appId',
    'type',
    'description',
  ];

  @override
  void dispose() {
    _valueController.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    return SingleChildScrollView(
      key: const Key('condition-editor-sheet'),
      padding: EdgeInsets.fromLTRB(
        24,
        16,
        24,
        32 + MediaQuery.viewInsetsOf(context).bottom,
      ),
      child: Column(
        mainAxisSize: MainAxisSize.min,
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          const Text(
            'Add Condition',
            style: TextStyle(fontSize: 18, fontWeight: FontWeight.w600),
          ),
          const SizedBox(height: 20),
          DropdownButtonFormField<String>(
            key: const Key('condition-field-dropdown'),
            initialValue: _field,
            isExpanded: true,
            decoration: const InputDecoration(labelText: 'Field'),
            items: List.generate(_fields.length, (i) {
              return DropdownMenuItem(
                value: _fieldValues[i],
                child: Text(_fields[i]),
              );
            }),
            onChanged: (val) => setState(() => _field = val!),
          ),
          const SizedBox(height: 16),
          DropdownButtonFormField<String>(
            key: const Key('condition-operator-dropdown'),
            initialValue: _operator,
            isExpanded: true,
            decoration: const InputDecoration(labelText: 'Operator'),
            items: const [
              DropdownMenuItem(value: 'equals', child: Text('Equals')),
              DropdownMenuItem(value: 'notEquals', child: Text('Not equals')),
              DropdownMenuItem(value: 'contains', child: Text('Contains')),
            ],
            onChanged: (val) => setState(() => _operator = val!),
          ),
          const SizedBox(height: 16),
          TextField(
            key: const Key('condition-value-field'),
            controller: _valueController,
            onChanged: (_) => setState(() {}),
            decoration: const InputDecoration(
              labelText: 'Value',
              hintText: 'Enter match value...',
            ),
          ),
          const SizedBox(height: 24),
          SizedBox(
            width: double.infinity,
            child: ElevatedButton(
              key: const Key('condition-save'),
              onPressed:
                  _valueController.text.trim().isEmpty
                      ? null
                      : () {
                        widget.onSave({
                          'field': _field,
                          'operator': _operator,
                          'value': _valueController.text.trim(),
                        });
                      },
              child: const Text('Add Condition'),
            ),
          ),
        ],
      ),
    );
  }
}
