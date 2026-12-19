import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:ohpp_client/shared/providers/history_provider.dart';

import 'receipt.dart';

/// Paginated history list with search and filter.
class HistoryScreen extends ConsumerStatefulWidget {
  final void Function(Map<String, dynamic> entry)? onEntryTap;

  const HistoryScreen({super.key, this.onEntryTap});

  @override
  ConsumerState<HistoryScreen> createState() => _HistoryScreenState();
}

class _HistoryScreenState extends ConsumerState<HistoryScreen> {
  bool _isSearching = false;
  bool _opening = false;
  bool _detailError = false;

  Future<void> _open(Map<String, dynamic> item) async {
    if (_opening) return;
    setState(() {
      _opening = true;
      _detailError = false;
    });
    final Map<String, dynamic> detail;
    try {
      detail = await ref.read(historyProvider.notifier).detail(item);
    } catch (_) {
      if (mounted) {
        setState(() {
          _opening = false;
          _detailError = true;
        });
      }
      return;
    }
    if (!mounted) return;
    setState(() => _opening = false);
    if (ModalRoute.of(context)?.isCurrent == true) {
      widget.onEntryTap?.call(detail);
    }
  }

  String? _statusFilter;
  final _searchController = TextEditingController();
  final _scrollController = ScrollController();

  @override
  void initState() {
    super.initState();
    _scrollController.addListener(_onScroll);
    _searchController.addListener(_onSearchChanged);
    // Load (or refresh) the first page when the screen is shown. Nothing else
    // triggers the initial fetch, so without this History renders empty until a
    // scroll-driven loadMore. Post-frame so we don't mutate a provider in build.
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (mounted) ref.read(historyProvider.notifier).fetchFirstPage();
    });
  }

  @override
  void dispose() {
    _searchController.removeListener(_onSearchChanged);
    _searchController.dispose();
    _scrollController.dispose();
    super.dispose();
  }

  void _onSearchChanged() {
    setState(() {});
  }

  void _onScroll() {
    if (_scrollController.position.pixels >=
        _scrollController.position.maxScrollExtent - 100) {
      // Near bottom - trigger load more if needed
      final state = ref.read(historyProvider);
      if (state.hasMore && !state.isLoading && state.error == null) {
        ref.read(historyProvider.notifier).loadMore();
      }
    }
  }

  List<Map<String, dynamic>> _filterEntries(
    List<Map<String, dynamic>> entries,
  ) {
    var result = entries;

    final query = _searchController.text.toLowerCase();
    if (query.isNotEmpty) {
      result =
          result.where((e) {
            final receipt = Receipt(e);
            return [
              receipt.question,
              receipt.answer,
              receipt.service,
              receipt.reference,
              receipt.field('appName'),
            ].any((value) => value?.toLowerCase().contains(query) ?? false);
          }).toList();
    }

    if (_statusFilter != null) {
      result =
          result
              .where(
                (e) =>
                    _statusFilter == 'auto'
                        ? Receipt(e).automatic
                        : Receipt(e).status == _statusFilter,
              )
              .toList();
    }

    return result;
  }

  @override
  Widget build(BuildContext context) {
    final state = ref.watch(historyProvider);

    return Scaffold(
      appBar: AppBar(
        title:
            _isSearching
                ? TextField(
                  key: const Key('history-search-field'),
                  controller: _searchController,
                  autofocus: true,
                  decoration: const InputDecoration(
                    hintText: 'Search history...',
                    border: InputBorder.none,
                  ),
                )
                : const Text('History'),
        actions: [
          IconButton(
            key: const Key('history-search-toggle'),
            tooltip: _isSearching ? 'Close search' : 'Search history',
            icon: Icon(_isSearching ? Icons.close : Icons.search),
            onPressed: () {
              setState(() {
                _isSearching = !_isSearching;
                if (!_isSearching) {
                  _searchController.clear();
                }
              });
            },
          ),
        ],
      ),
      body: Column(
        children: [
          _buildFilterChips(),
          if (_opening)
            const LinearProgressIndicator(
              semanticsLabel: 'Opening answer record',
            ),
          if (_detailError)
            Semantics(
              liveRegion: true,
              child: const Text(
                'Couldn’t open the record. Tap it to try again.',
              ),
            ),
          if (state.error != null)
            TextButton.icon(
              onPressed: ref.read(historyProvider.notifier).fetchFirstPage,
              icon: const Icon(Icons.refresh),
              label: const Text('Couldn’t load history. Retry'),
            ),
          Expanded(
            child: RefreshIndicator(
              onRefresh: ref.read(historyProvider.notifier).fetchFirstPage,
              child: _buildBody(state),
            ),
          ),
        ],
      ),
    );
  }

  Widget _buildFilterChips() {
    return SingleChildScrollView(
      scrollDirection: Axis.horizontal,
      padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 8),
      child: Row(
        children: [
          _FilterChip(
            key: const Key('history-filter-all'),
            label: 'All',
            selected: _statusFilter == null,
            onSelected: () => setState(() => _statusFilter = null),
          ),
          const SizedBox(width: 8),
          _FilterChip(
            key: const Key('history-filter-resolved'),
            label: 'Resolved',
            selected: _statusFilter == 'resolved',
            onSelected: () => setState(() => _statusFilter = 'resolved'),
          ),
          const SizedBox(width: 8),
          _FilterChip(
            key: const Key('history-filter-expired'),
            label: 'Expired',
            selected: _statusFilter == 'expired',
            onSelected: () => setState(() => _statusFilter = 'expired'),
          ),
          const SizedBox(width: 8),
          _FilterChip(
            key: const Key('history-filter-auto'),
            label: 'Automatic',
            selected: _statusFilter == 'auto',
            onSelected: () => setState(() => _statusFilter = 'auto'),
          ),
        ],
      ),
    );
  }

  Widget _buildBody(HistoryState state) {
    if (state.isLoading && state.entries.isEmpty) {
      return const Center(child: CircularProgressIndicator());
    }

    if (state.error != null && state.entries.isEmpty) {
      return const SizedBox.shrink();
    }
    final entries = _filterEntries(state.entries);
    return ListView.builder(
      key: const Key('history-list'),
      physics: const AlwaysScrollableScrollPhysics(),
      controller: _scrollController,
      itemCount:
          (entries.isEmpty ? 1 : entries.length) + (state.hasMore ? 1 : 0),
      padding: const EdgeInsets.fromLTRB(12, 0, 12, 24),
      itemBuilder: (context, index) {
        if (entries.isEmpty && index == 0) {
          return Padding(
            key: const Key('history-empty'),
            padding: const EdgeInsets.symmetric(vertical: 64, horizontal: 16),
            child: Column(
              children: [
                Icon(
                  Icons.history,
                  size: 48,
                  color: Theme.of(context).colorScheme.primary,
                ),
                const SizedBox(height: 16),
                Text(
                  state.entries.isEmpty
                      ? 'No history yet'
                      : 'No matches in loaded history',
                  style: Theme.of(context).textTheme.titleLarge,
                  textAlign: TextAlign.center,
                ),
                if (state.entries.isEmpty)
                  const Text(
                    'Open an answered question here to check its record.',
                    textAlign: TextAlign.center,
                  ),
              ],
            ),
          );
        }
        if (index >= entries.length) {
          return TextButton(
            key: const Key('history-load-more'),
            onPressed:
                state.isLoading
                    ? null
                    : ref.read(historyProvider.notifier).loadMore,
            child: Text(state.isLoading ? 'Loading…' : 'Load more'),
          );
        }
        final entry = entries[index];
        final receipt = Receipt(entry);
        final theme = Theme.of(context);
        return Card(
          key: Key('history-card-$index'),
          child: InkWell(
            onTap:
                _opening || widget.onEntryTap == null
                    ? null
                    : () => _open(entry),
            child: Padding(
              padding: const EdgeInsets.all(16),
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Text(
                    receipt.service,
                    style: theme.textTheme.labelLarge?.copyWith(
                      color: theme.colorScheme.primary,
                    ),
                  ),
                  const SizedBox(height: 4),
                  Text(receipt.question, style: theme.textTheme.titleMedium),
                  if (receipt.answer case final answer?)
                    Text(answer, style: theme.textTheme.bodyLarge),
                  const SizedBox(height: 8),
                  Text(
                    [
                      receipt.statusLabel,
                      if (receipt.method case final method?) method,
                    ].join(' · '),
                  ),
                  if (receipt.field('ruleName') case final name?
                      when receipt.automatic)
                    Text(name, key: Key('history-rule-badge-$index')),
                  if (receipt.recorded ?? receipt.created case final stamp?)
                    Text(stamp, style: theme.textTheme.bodySmall),
                ],
              ),
            ),
          ),
        );
      },
    );
  }
}

class _FilterChip extends StatelessWidget {
  final String label;
  final bool selected;
  final VoidCallback onSelected;

  const _FilterChip({
    super.key,
    required this.label,
    required this.selected,
    required this.onSelected,
  });

  @override
  Widget build(BuildContext context) {
    return FilterChip(
      label: Text(label),
      selected: selected,
      onSelected: (_) => onSelected(),
    );
  }
}
