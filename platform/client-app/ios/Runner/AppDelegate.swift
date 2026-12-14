import Flutter
import UIKit

@main
@objc class AppDelegate: FlutterAppDelegate {
  private(set) var strictReviewChannel: StrictReviewChannel?
  override func application(
    _ application: UIApplication,
    didFinishLaunchingWithOptions launchOptions: [UIApplication.LaunchOptionsKey: Any]?
  ) -> Bool {
    GeneratedPluginRegistrant.register(with: self)
    if let registrar = self.registrar(forPlugin: "CryptoChannel") {
      CryptoChannel.register(with: registrar)
    }
    if let strictRegistrar = self.registrar(forPlugin: "StrictReviewChannel") {
      // Default-inert: one retained owner, no admitted session installed.
      strictReviewChannel = StrictReviewChannel.register(with: strictRegistrar)
    }
    return super.application(application, didFinishLaunchingWithOptions: launchOptions)
  }
}
