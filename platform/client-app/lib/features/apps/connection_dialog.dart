import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:ohpp_client/shared/providers/apps_provider.dart';
import 'package:ohpp_client/shared/providers/auth_provider.dart';

import 'challenge_parser.dart';

/// Paste and simulated scans both stop at a local review before registration.
class ConnectionDialog extends ConsumerStatefulWidget {
  const ConnectionDialog({super.key, this.initialLink});
  final String? initialLink;

  @override
  ConsumerState<ConnectionDialog> createState() => _ConnectionDialogState();
}

class _ConnectionDialogState extends ConsumerState<ConnectionDialog> {
  final _input = TextEditingController();
  ParsedChallenge? _invitation;
  String? _error;
  AuthData? _reviewedSession;
  bool _sending = false;

  @override
  void initState() {
    super.initState();
    if (widget.initialLink case final link?) {
      _input.text = link;
      _parse();
    }
  }

  @override
  void dispose() {
    _input.dispose();
    super.dispose();
  }

  void _parse() {
    final result = ChallengeParser().parse(_input.text.trim());
    _reviewedSession = ref.read(authProvider);
    _invitation = result.challenge;
    _error = switch (result.error) {
      ChallengeError.expired =>
        'This link expired. Ask the service for a new link.',
      ChallengeError.format || ChallengeError.invalid =>
        'Paste the full OHPP link or code from the service.',
      null => null,
    };
  }

  Future<void> _connect(ParsedChallenge invitation) async {
    if (_sending) return;
    final auth = ref.read(authProvider);
    if (auth.state != AuthState.authenticated ||
        (auth.userId?.isEmpty ?? true) ||
        !identical(auth, _reviewedSession)) {
      setState(() {
        _invitation = null;
        _error = 'Check your account and review the link again.';
      });
      return;
    }
    if (!invitation.expiry.isAfter(DateTime.now())) {
      setState(_parse);
      return;
    }
    setState(() => _sending = true);
    final ok = await ref
        .read(appsProvider.notifier)
        .connectViaChallenge(invitation.base64Payload);
    if (!mounted) return;
    if (!identical(auth, ref.read(authProvider))) {
      Navigator.pop(context);
      return;
    }
    if (ok) {
      Navigator.pop(context, invitation.appId);
      return;
    }
    setState(() {
      _sending = false;
      _invitation = null;
      _error =
          'Couldn’t confirm the connection. Check Connected services first. If the link was used or expired, request a new one.';
    });
  }

  @override
  Widget build(BuildContext context) {
    final invitation = _invitation;
    final theme = Theme.of(context);
    // Match the endpoint used by the client at the composition root.
    const endpoint = String.fromEnvironment(
      'RESOLVER_URL',
      defaultValue: 'http://localhost:5050',
    );
    final provider = Uri.parse(endpoint).origin;
    return PopScope(
      canPop: !_sending,
      child: AlertDialog(
        key: const Key('paste-challenge-dialog'),
        scrollable: true,
        title: Text(invitation == null ? 'Paste link' : 'Review connection'),
        content: Column(
          mainAxisSize: MainAxisSize.min,
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            if (invitation == null) ...[
              const Text(
                'Copy the connection link from your service and paste it here. You’ll review it before anything is sent.',
              ),
              const SizedBox(height: 16),
              TextField(
                key: const Key('paste-challenge-field'),
                controller: _input,
                autocorrect: false,
                enableSuggestions: false,
                keyboardType: TextInputType.url,
                maxLines: 2,
                decoration: const InputDecoration(
                  labelText: 'OHPP link or code',
                  hintText: 'ohpp://register?…',
                ),
                onChanged: (_) {
                  if (_error != null) setState(() => _error = null);
                },
              ),
              if (_error != null)
                Semantics(
                  liveRegion: true,
                  child: Text(
                    _error!,
                    style: TextStyle(color: theme.colorScheme.error),
                  ),
                ),
            ] else ...[
              Text(
                invitation.appId,
                style: theme.textTheme.titleLarge?.copyWith(
                  color: theme.colorScheme.primary,
                ),
                textDirection: TextDirection.ltr,
              ),
              const SizedBox(height: 8),
              const Text(
                'This domain comes from the link. It hasn’t been verified here. Only connect if you recognise it.',
              ),
              const Divider(height: 28),
              Text('Account · ${_reviewedSession?.email ?? 'Unavailable'}'),
              Text('Provider · $provider'),
              const SizedBox(height: 12),
              const Text(
                'Your provider shares your account ID, a registration ID and an access token with this service. It can ask questions and receive your answers and how they were made.',
              ),
              const SizedBox(height: 12),
              const Text('You can disconnect later in Connected services.'),
            ],
          ],
        ),
        actions: [
          TextButton(
            key: const Key('connection-decline'),
            onPressed: _sending ? null : () => Navigator.pop(context),
            child: Text(invitation == null ? 'Cancel' : 'Don’t connect'),
          ),
          if (invitation == null)
            FilledButton(
              key: const Key('paste-challenge-submit'),
              onPressed: () {
                FocusScope.of(context).unfocus();
                setState(_parse);
              },
              child: const Text('Review connection'),
            )
          else
            FilledButton(
              key: const Key('connection-confirm'),
              onPressed: _sending ? null : () => _connect(invitation),
              child: Semantics(
                liveRegion: true,
                child: Text(
                  _sending ? 'Connecting…' : 'Connect to ${invitation.appId}',
                ),
              ),
            ),
        ],
      ),
    );
  }
}

Future<bool> reviewConnection(
  BuildContext context, {
  String? initialLink,
}) async {
  final domain = await showDialog<String>(
    context: context,
    barrierDismissible: false,
    builder: (_) => ConnectionDialog(initialLink: initialLink),
  );
  if (domain == null || !context.mounted) return false;
  ScaffoldMessenger.of(context)
    ..clearSnackBars()
    ..showSnackBar(SnackBar(content: Text('Connected to $domain')));
  return true;
}
