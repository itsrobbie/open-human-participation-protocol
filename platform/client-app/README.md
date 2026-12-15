# OHPP Flutter client

This is a reference client for the OHPP participation service. Link each Requester in **Apps**, answer a question in **Pending** and check the result in **History**. Try the [Pizza and Insurance walkthrough](../../docs/06-getting-started/01-quick-start.md#try-one-flutter-client-with-pizza-and-insurance) with a single enrollment.

## Choose a run mode

Run Make targets from the repository root. Check the Flutter and Dart constraints in [pubspec.yaml](pubspec.yaml). The iPhone targets require macOS and Xcode. A physical installation also needs development signing and a paired phone.

| Purpose | Target | What it exercises |
| --- | --- | --- |
| Host feedback | `make flutter-test-unit` | Dart and widget tests including visual comparisons |
| Simulator walkthrough | `make flutter-play-sim` | Development UI and a test signer |
| Manual iPhone run | `make flutter-play-device` | Release build with ordinary platform authentication. Follow the quick start for USB and private HTTPS settings. |
| Automated UI checks | `make flutter-test-e2e` or `make flutter-e2e-device` | Automation with test signing, including on a wired device |

The automated path cannot establish human presence. A release build alone does not establish hardware-backed signing. For a manual run, record the observed prompt separately from the verified device response.

## Where to look

- [App composition](lib/main.dart) selects the Resolver and signing mode.
- [Device registration](lib/core/device/) handles enrollment with this provider.
- [App links](lib/features/apps/) handle registration. Use **Paste link** in the walkthrough.
- [Pending requests](lib/features/pending/) render typed questions and collect answers.
- [History](lib/features/history/) shows previous responses.

Client delivery and enrollment are provider-specific. Keep requester business rules in the requesting service. See [the protocol roles](../../docs/03-the-protocol/02-roles.md).
