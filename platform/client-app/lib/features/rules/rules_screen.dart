import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:ohpp_client/shared/providers/rules_provider.dart';

import 'rule_scope.dart';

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
      'Manage saved choices in your provider’s Portal → Questions → Saved choices.';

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
                tooltip: 'New rule',
                onPressed: _saving ? null : widget.onCreateTap,
                child: const Icon(Icons.add),
              ),
      body: _buildBody(state, waiting),
    );
  }

  Widget _buildBody(RulesState state, bool waiting) {
    if (waiting) return const Center(child: CircularProgressIndicator());
    if (state.error != null) {
      return SingleChildScrollView(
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
    return SingleChildScrollView(
      key: const Key('rules-empty'),
      padding: const EdgeInsets.fromLTRB(24, 64, 24, 100),
      child: Column(
        children: [
          Icon(
            Icons.tune,
            size: 48,
            color: Theme.of(context).colorScheme.primary,
          ),
          const SizedBox(height: 16),
          Text('No rules yet', style: Theme.of(context).textTheme.titleLarge),
          const SizedBox(height: 8),
          const Text(
            'Answer questions yourself by default. Use your provider’s Portal to set automatic answers or require an enrolled iPhone.',
            textAlign: TextAlign.center,
          ),
        ],
      ),
    );
  }

  Widget _buildList(RulesState state) {
    return ListView.builder(
      key: const Key('rules-list'),
      itemCount: state.rules.length,
      padding: const EdgeInsets.only(top: 8, bottom: 100),
      itemBuilder: (context, index) {
        final rule = state.rules[index];
        final key = Key('rule-card-$index');
        final scope = RuleScope(rule);
        if (scope.managed) {
          final status = rule['enabled'] == false ? 'Disabled' : 'Enabled';
          return Card(
            key: key,
            margin: const EdgeInsets.symmetric(horizontal: 16, vertical: 4),
            child: ListTile(
              title: Text(rule['name'] as String? ?? 'Unnamed rule'),
              subtitle: Text(
                '$status · ${scope.description}\n$_portalGuidance',
              ),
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
            scrollable: true,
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
                style: TextButton.styleFrom(
                  foregroundColor: Theme.of(context).colorScheme.error,
                ),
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
        color: Theme.of(context).colorScheme.error,
        child: const Icon(Icons.delete, color: Colors.white),
      ),
      child: Card(
        margin: const EdgeInsets.symmetric(horizontal: 16, vertical: 4),
        child: InkWell(
          onTap: onTap,
          borderRadius: BorderRadius.circular(12),
          child: Padding(
            padding: const EdgeInsets.all(16),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Text(name, style: Theme.of(context).textTheme.titleMedium),
                const SizedBox(height: 4),
                Text(RuleScope(rule).description),
                const SizedBox(height: 8),
                Row(
                  children: [
                    Expanded(
                      child: Text(
                        'Priority $priority · ${enabled ? 'Enabled' : 'Disabled'}',
                      ),
                    ),
                    Semantics(
                      label: 'Enable $name',
                      child: Switch(
                        key: Key('rule-toggle-$index'),
                        value: enabled,
                        onChanged: onToggle,
                      ),
                    ),
                    IconButton(
                      key: Key('rule-delete-$index'),
                      icon: const Icon(Icons.delete_outline),
                      tooltip: 'Delete $name',
                      onPressed: onDelete,
                    ),
                  ],
                ),
              ],
            ),
          ),
        ),
      ),
    );
  }
}
