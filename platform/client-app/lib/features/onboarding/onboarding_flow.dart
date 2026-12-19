import 'package:flutter/material.dart';
import 'package:ohpp_client/core/theme/brand.dart';

class OnboardingFlow extends StatefulWidget {
  final VoidCallback onComplete;
  final VoidCallback? onCreate;
  const OnboardingFlow({super.key, required this.onComplete, this.onCreate});

  @override
  State<OnboardingFlow> createState() => _OnboardingFlowState();
}

class _OnboardingFlowState extends State<OnboardingFlow> {
  final _controller = PageController();
  int _page = 0;

  static const _pages = [
    (
      'welcome',
      'Questions from services you connect.',
      'Choose how to answer. See what you decided later in History.',
      null,
      null,
      null,
    ),
    (
      'how-it-works',
      'You choose who can ask.',
      'Check the service address before you connect. Review the question and its deadline before you reply.',
      Icons.tune,
      'Your choice',
      'Answer yourself, or use rules or delegation where available.',
    ),
    (
      'security',
      'Know what you share.',
      'Your provider handles your questions. The service receives your answer and how it was made.',
      Icons.privacy_tip_outlined,
      'Signed answers',
      'A signature lets the service check the record. It cannot prove who was present.',
    ),
    (
      'get-started',
      'Start with your account.',
      'Sign in with your provider or create an account. You’ll choose whether to add this phone next.',
      Icons.link,
      'Have an invitation?',
      'After setup, open Services and tap Connect to scan a QR code or paste a link.',
    ),
  ];

  @override
  void dispose() {
    _controller.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    return Scaffold(
      body: SafeArea(
        child: Center(
          child: ConstrainedBox(
            constraints: const BoxConstraints(maxWidth: 520),
            child: Column(
              children: [
                Padding(
                  padding: const EdgeInsets.fromLTRB(24, 16, 24, 4),
                  child: Row(
                    children: [
                      const Expanded(
                        child: Align(
                          alignment: Alignment.centerLeft,
                          child: Brand(),
                        ),
                      ),
                      if (_page > 0)
                        IconButton(
                          key: const Key('onboarding-back'),
                          tooltip: 'Previous page',
                          onPressed: () => _move(-1),
                          icon: const Icon(Icons.arrow_back),
                        ),
                    ],
                  ),
                ),
                Expanded(
                  child: PageView.builder(
                    key: const Key('onboarding-pageview'),
                    controller: _controller,
                    itemCount: _pages.length,
                    onPageChanged: (i) => setState(() => _page = i),
                    itemBuilder: (context, i) {
                      final (id, title, body, icon, label, detail) = _pages[i];
                      return Center(
                        key: Key('onboarding-$id'),
                        child: SingleChildScrollView(
                          padding: const EdgeInsets.all(24),
                          child: Column(
                            crossAxisAlignment: CrossAxisAlignment.stretch,
                            children: [
                              Semantics(
                                header: true,
                                child: Text(
                                  title,
                                  style: theme.textTheme.headlineMedium,
                                ),
                              ),
                              const SizedBox(height: 16),
                              Text(
                                body,
                                style: theme.textTheme.bodyLarge?.copyWith(
                                  color: theme.colorScheme.onSurfaceVariant,
                                ),
                              ),
                              const SizedBox(height: 28),
                              if (icon == null)
                                Center(
                                  child: CustomPaint(
                                    key: const Key('human-signal'),
                                    size: const Size(217, 203),
                                    painter: SignalIllustration(
                                      theme.colorScheme.primary,
                                    ),
                                  ),
                                )
                              else
                                SurfaceCard(
                                  child: Column(
                                    crossAxisAlignment:
                                        CrossAxisAlignment.start,
                                    children: [
                                      Icon(
                                        icon,
                                        color: theme.colorScheme.primary,
                                        size: 30,
                                      ),
                                      const SizedBox(height: 16),
                                      Text(
                                        label!,
                                        style: theme.textTheme.titleMedium,
                                      ),
                                      const SizedBox(height: 4),
                                      Text(
                                        detail!,
                                        style: theme.textTheme.bodyLarge,
                                      ),
                                    ],
                                  ),
                                ),
                            ],
                          ),
                        ),
                      );
                    },
                  ),
                ),
                Padding(
                  padding: const EdgeInsets.fromLTRB(24, 4, 24, 16),
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.stretch,
                    children: [
                      if (_page == 0 || _page == 3) ...[
                        if (widget.onCreate != null)
                          ElevatedButton(
                            key: const Key('onboarding-create'),
                            onPressed: widget.onCreate,
                            child: const Text('Create account'),
                          ),
                        TextButton(
                          key: const Key('onboarding-login'),
                          onPressed: widget.onComplete,
                          child: const Text('Sign in'),
                        ),
                      ],
                      if (_page < 3)
                        TextButton(
                          key: const Key('onboarding-next'),
                          onPressed: () => _move(1),
                          child: Text(_page == 0 ? 'How OHPP works' : 'Next'),
                        ),
                      Semantics(
                        label: 'Page ${_page + 1} of 4',
                        child: LinearProgressIndicator(
                          value: (_page + 1) / 4,
                          borderRadius: BorderRadius.circular(4),
                        ),
                      ),
                    ],
                  ),
                ),
              ],
            ),
          ),
        ),
      ),
    );
  }

  void _move(int delta) {
    final target = _page + delta;
    if (MediaQuery.disableAnimationsOf(context)) {
      _controller.jumpToPage(target);
    } else {
      _controller.animateToPage(
        target,
        duration: const Duration(milliseconds: 240),
        curve: Curves.easeOut,
      );
    }
  }
}
