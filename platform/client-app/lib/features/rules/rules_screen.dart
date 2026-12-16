import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';

import 'package:ohpp_client/core/theme/app_colors.dart';
import 'package:ohpp_client/shared/providers/rules_provider.dart';

/// Participation rules loaded from the current provider.
class RulesScreen extends ConsumerStatefulWidget {
  final VoidCallback? onCreateTap;
  final void Function(Map<String, dynamic> rule)? onEditTap;

  const RulesScreen({super.key, this.onCreateTap, this.onEditTap});

  @override
  ConsumerState<RulesScreen> createState() => _RulesScreenState();
}

class _RulesScreenState extends ConsumerState<RulesScreen> {
  static const _portalGuidance =
      'Manage saved choices in your provider’s Portal → Pending → Saved choices.';

  bool _requestedRules = false;
  bool _saving = false;

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (!mounted) return;
      setState(() => _requestedRules = true);
      _fetchRules();
    });
  }

  void _fetchRules() {
    if (mounted) ref.read(rulesProvider.notifier).fetch();
  }

  @override
  Widget build(BuildContext context) {
    final state = ref.watch(rulesProvider);
    final waiting =
        !_requestedRules || state.isLoading || (_saving && state.rules.isEmpty);

    return Scaffold(
      appBar: AppBar(title: const Text('Rules')),
      floatingActionButton:
          waiting || state.error != null
              ? null
              : FloatingActionButton(
                key: const Key('rules-fab'),
                onPressed: _saving ? null : widget.onCreateTap,
                child: const Icon(Icons.add),
              ),
      body: _buildBody(state, waiting),
    );
  }

  Widget _buildBody(RulesState state, bool waiting) {
    if (waiting) return const Center(child: CircularProgressIndicator());
    if (state.error != null) {
      return Center(
        child: Padding(
          padding: const EdgeInsets.all(16),
          child: Column(
            mainAxisSize: MainAxisSize.min,
            children: [
              const Text('Could not load rules.'),
              const Text(_portalGuidance, textAlign: TextAlign.center),
              TextButton(onPressed: _fetchRules, child: const Text('Retry')),
            ],
          ),
        ),
      );
    }

    return state.rules.isEmpty ? _buildEmpty() : _buildList(state);
  }

  Widget _buildEmpty() {
    return Center(
      key: const Key('rules-empty'),
      child: Column(
        mainAxisAlignment: MainAxisAlignment.center,
        children: [
          Icon(
            Icons.auto_awesome_outlined,
            size: 64,
            color: AppColors.slate300,
          ),
          const SizedBox(height: 16),
          const Text(
            'No rules yet',
            style: TextStyle(fontSize: 18, fontWeight: FontWeight.w600),
          ),
          const SizedBox(height: 8),
          const Text(
            'Create rules to auto-respond to\nparticipation requests.',
            textAlign: TextAlign.center,
            style: TextStyle(color: AppColors.slate500),
          ),
        ],
      ),
    );
  }

  Widget _buildList(RulesState state) {
    return ListView.builder(
      key: const Key('rules-list'),
      itemCount: state.rules.length,
      padding: const EdgeInsets.symmetric(vertical: 8),
      itemBuilder: (context, index) {
        final rule = state.rules[index];
        final key = Key('rule-card-$index');
        if (_isManagedChoice(rule)) {
          final status = rule['enabled'] == false ? 'Disabled' : 'Enabled';
          return Card(
            key: key,
            margin: const EdgeInsets.symmetric(horizontal: 16, vertical: 4),
            child: ListTile(
              title: Text(rule['name'] as String? ?? 'Unnamed rule'),
              subtitle: Text('$status. $_portalGuidance'),
            ),
          );
        }

        return _RuleCard(
          key: key,
          rule: rule,
          index: index,
          onToggle: _saving ? null : (enabled) => _toggleRule(rule, enabled),
          onDelete: _saving ? null : () => _confirmDelete(rule),
          onTap:
              !_saving && widget.onEditTap != null
                  ? () => widget.onEditTap!(rule)
                  : null,
        );
      },
    );
  }

  bool _isManagedChoice(Map<String, dynamic> rule) {
    if (rule['authLevel'] == 'requiredDevice') return true;

    // Portal lists automatic choices for one exact app and category.
    return switch (rule) {
      {
        'authLevel': 'none',
        'autoRespondEnabled': true,
        'autoRespondOption': final String option,
        'appId': final String appId,
        'conditions': [
          {
            'field': 'category',
            'operator': 'equals',
            'value': final String category,
          },
        ],
      } =>
        appId.trim().isNotEmpty &&
            category.trim().isNotEmpty &&
            option.trim().isNotEmpty &&
            (rule['autoRespondValue'] ?? '') == '',
      _ => false,
    };
  }

  void _toggleRule(Map<String, dynamic> rule, bool enabled) {
    // PUT replaces the rule. Preserve the fields returned by the provider.
    _save(
      (notifier) =>
          notifier.update(rule['id'] as String, {...rule, 'enabled': enabled}),
    );
  }

  Future<void> _save(Future<bool> Function(RulesNotifier) change) async {
    if (_saving) return;
    final messenger = ScaffoldMessenger.of(context)..hideCurrentSnackBar();
    setState(() => _saving = true);
    final saved = await change(ref.read(rulesProvider.notifier));
    if (!mounted) return;
    setState(() => _saving = false);
    if (!saved) {
      messenger.showSnackBar(
        SnackBar(
          content: const Text(
            'Could not confirm the change. Reload rules and try again.',
          ),
          action: SnackBarAction(label: 'Reload', onPressed: _fetchRules),
        ),
      );
    }
  }

  void _confirmDelete(Map<String, dynamic> rule) {
    showDialog(
      context: context,
      builder:
          (ctx) => AlertDialog(
            key: const Key('rule-delete-confirm'),
            title: const Text('Delete rule?'),
            content: Text('Are you sure you want to delete "${rule['name']}"?'),
            actions: [
              TextButton(
                onPressed: () => Navigator.pop(ctx),
                child: const Text('Cancel'),
              ),
              TextButton(
                key: const Key('ohpp.rules.dialog-delete'),
                onPressed: () {
                  Navigator.pop(ctx);
                  _save((notifier) => notifier.delete(rule['id'] as String));
                },
                style: TextButton.styleFrom(foregroundColor: AppColors.red),
                child: const Text('Delete'),
              ),
            ],
          ),
    );
  }
}

class _RuleCard extends StatelessWidget {
  final Map<String, dynamic> rule;
  final int index;
  final ValueChanged<bool>? onToggle;
  final VoidCallback? onDelete;
  final VoidCallback? onTap;

  const _RuleCard({
    super.key,
    required this.rule,
    required this.index,
    required this.onToggle,
    required this.onDelete,
    this.onTap,
  });

  @override
  Widget build(BuildContext context) {
    final name = rule['name'] as String? ?? 'Unnamed rule';
    final enabled = rule['enabled'] as bool? ?? true;
    final priority = rule['priority'] as int? ?? index + 1;

    return Dismissible(
      key: Key('rule-dismiss-${rule['id']}'),
      direction:
          onDelete == null
              ? DismissDirection.none
              : DismissDirection.endToStart,
      confirmDismiss: (_) async {
        onDelete?.call();
        return false; // Dialog handles actual deletion
      },
      background: Container(
        alignment: Alignment.centerRight,
        padding: const EdgeInsets.only(right: 24),
        color: AppColors.red,
        child: const Icon(Icons.delete, color: Colors.white),
      ),
      child: Card(
        margin: const EdgeInsets.symmetric(horizontal: 16, vertical: 4),
        child: InkWell(
          onTap: onTap,
          borderRadius: BorderRadius.circular(12),
          child: Padding(
            padding: const EdgeInsets.fromLTRB(48, 12, 16, 12),
            child: Row(
              children: [
                Container(
                  width: 24,
                  height: 24,
                  alignment: Alignment.center,
                  decoration: BoxDecoration(
                    color: AppColors.indigo.withValues(alpha: 0.1),
                    borderRadius: BorderRadius.circular(6),
                  ),
                  child: Text(
                    '$priority',
                    style: const TextStyle(
                      fontSize: 12,
                      fontWeight: FontWeight.w600,
                      color: AppColors.indigo,
                    ),
                  ),
                ),
                const SizedBox(width: 12),
                Expanded(
                  child: Text(
                    name,
                    style: TextStyle(
                      fontSize: 15,
                      fontWeight: FontWeight.w500,
                      color: enabled ? null : AppColors.slate400,
                      decoration: enabled ? null : TextDecoration.lineThrough,
                    ),
                  ),
                ),
                Switch(
                  key: Key('rule-toggle-$index'),
                  value: enabled,
                  onChanged: onToggle,
                ),
                IconButton(
                  key: Key('rule-delete-$index'),
                  icon: const Icon(Icons.delete_outline, size: 20),
                  color: AppColors.slate400,
                  onPressed: onDelete,
                ),
              ],
            ),
          ),
        ),
      ),
    );
  }
}
