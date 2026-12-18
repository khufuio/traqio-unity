# Traqio Unity SDK — `app.traqio.sdk`

The [Traqio](https://traqio.app) SDK for Unity games (namespace `Traqio`, class
`TraqioSdk`). On Android it reads the **Google Play Install Referrer** through
`AndroidJavaProxy` for deterministic attribution; on iOS a native plugin registers
installs with **SKAdNetwork**. Events are queued in `PlayerPrefs` and flushed by a
coroutine; deep links arrive through `Application.deepLinkActivated`. No advertising id.

## Install

Add the package to `Packages/manifest.json`:

```json
"dependencies": {
  "app.traqio.sdk": "0.1.0"
}
```

On Android there is nothing else to declare: when Unity generates the Gradle project,
the package's Editor script (`Editor/TraqioAndroidBuild.cs`) adds Google's Install
Referrer library (`com.android.installreferrer:installreferrer:2.2`), the Play Store
`<queries>` entry Android 11+ requires, and a keep rule for minified builds. A custom
template that already declares them is left as it is.

## Initialize

```csharp
using Traqio;
using UnityEngine;

public class Bootstrap : MonoBehaviour
{
    void Awake() => TraqioSdk.Init("YOUR_SDK_KEY", "https://api.traqio.app");
}
```

## SKAdNetwork endpoint (iOS)

Nothing to do: on an iOS build the package adds
`NSAdvertisingAttributionReportEndpoint = https://api.traqio.app` to the generated Xcode
project's `Info.plist` (`Editor/TraqioIosBuild.cs`), unless the project already sets one.
Origin only: Apple POSTs each postback to
`https://api.traqio.app/.well-known/skadnetwork/report-attribution/` itself. Without this
key iOS never sends Traqio a copy, and SKAdNetwork measures nothing.

## Track events

```csharp
TraqioSdk.SetUserId(player.Id);            // the same id you give RevenueCat (app_user_id)
TraqioSdk.Track("purchase", 4.99f, "EUR", transactionId: product.transactionID); // Unity IAP
```

Pass the store's **transaction id** with a purchase (Unity IAP's `product.transactionID`): the server then keys the
event on the same id RevenueCat / App Store Server Notifications / Play RTDN produce
for that transaction, so a purchase they also report is counted **once**. Without it,
such a purchase is counted twice (console warning `revenue_sdk_unkeyed`). `store`
defaults to `app_store` on iOS, `play_store` on Android; also `mac_app_store`, `amazon`, `stripe`.

## Product analytics

```csharp
TraqioSdk.Screen("Shop");
TraqioSdk.Capture("level_completed", new Dictionary<string, object> { ["level"] = 3 });
TraqioSdk.Identify(player.Id, new Dictionary<string, object> { ["tier"] = "vip" });
TraqioSdk.Register(new Dictionary<string, object> { ["ab_arm"] = "b" });
```

`Capture` is not a conversion: it goes to `/ingest/analytics`, is never billed and never reaches an
ad network (a purchase stays `Track`). `Identify` sets the user id and the user's properties
(`traits` overwrite, `traitsOnce` are written once; text, numbers or booleans, 50 keys at most —
never an email or a name). `Register` adds super-properties to every later event (kept across
launches; the event's own property wins), `Unregister(key)` removes one.

Batched (50 per request), kept in `PlayerPrefs` while offline, retried with back-off; 400/413/422 drop the
batch. Never throws; ignored before `Init`, like `Track`. Event names starting with `$` are reserved;
properties must be JSON under 4 KB, else dropped (the event is kept). The same screen twice in a row
counts once; a session ends after 30 idle minutes.

## Groups (B2B accounts)

If your game or app is sold to teams (a studio, a school, a company), tell Traqio which account the
player belongs to, right after sign-in. Every analytics event that follows counts for that account
too, so the console's Analytics can count **accounts** — funnels, retention and unique accounts —
and list them with their properties.

```csharp
// After sign-in: the type is lowercase, the key is your own account id.
TraqioSdk.Group("company", account.Id, new Dictionary<string, object> { ["plan"] = "pro", ["seats"] = 12 });

TraqioSdk.GetGroups();   // { ["company"] = "acc_42" }
TraqioSdk.ResetGroups(); // on sign-out: later events count for no account
```

Types are lowercase (`company`, `workspace`, `team`; letters, digits, `_`, 30 chars max), at most 5 at
once; the key is 1–256 characters. An invalid call is ignored, never thrown. Kept in `PlayerPrefs`
across launches; calling `Group` at every launch with the same key and no traits sends nothing new.
Traits follow `Identify`'s rules — and never put an email or a person's name in them.

## Alias, sign-out, experiments

```csharp
TraqioSdk.Identify("u_123");
TraqioSdk.Alias("guest_8f2c");  // the guest id before sign-up IS u_123: its history is merged
TraqioSdk.Reset();              // on sign-out: user id, super-properties, groups and session forgotten
TraqioSdk.Exposure("paywall_copy", "b", new Dictionary<string, object> { ["surface"] = "onboarding" });
```

`Alias` needs a current user id (`SetUserId` / `Identify`) and a different previous id (1–256
characters); from the app, only what this device sent under the previous id is merged. `Reset` keeps
the device id (the install's attribution identity), the consent and the queued conversions; events
already queued keep the player they were captured under. `Exposure` sends `$exposure` with the
`experiment` and `variant` (1–200 characters each) over your props — call it where the player first
sees the variant. Like `Capture`, `Alias` and `Exposure` are ignored before `Init`; `Reset` is not.

## Ad revenue (AdMob, AppLovin MAX)

```csharp
TraqioSdk.Init("SDK_KEY", "https://api.traqio.app",
    adRevenue: new TraqioAdRevenue(adMob: true, appLovinMax: true));

TraqioSdk.WatchAdMob(interstitialAd); // GoogleMobileAds: one line per ad
```

- **AppLovin MAX**: **automatic**. Traqio subscribes to `MaxSdkCallbacks.{Banner, MRec, Interstitial, Rewarded, AppOpen}.OnAdRevenuePaidEvent` at `Init`, beside your own handlers.
- **GoogleMobileAds**: **one line per ad** (`OnAdPaid` exists per ad only). Callbacks off the main thread are fine: impressions are persisted by the SDK's runner.
- Neither plugin is referenced by the asmdef: both are found by type name, so a game without them builds unchanged.
- **Turn the option on, then call nothing by hand for that network.** Once Traqio captures it, the manual calls for it (`TrackAdRevenue` for AdMob — `WatchAdMob` is then the AdMob path, and watching an ad twice still reports it once; `TrackMaxAdRevenue` for MAX) are ignored with one warning in the log, so an impression can never be counted twice.
- Manual, with the option off: `TraqioSdk.TrackAdRevenue(value.Value, value.CurrencyCode, …)` / `TraqioSdk.TrackMaxAdRevenue(info.Revenue, …)`. `testAds: true` while on test ad units.

Details, the manual fallback and the automation level of every platform: https://traqio.app/docs/integrations/admob

## Meta Install Referrer (Android)

On the first launch the SDK also reads Meta's own Install Referrer — the content
providers of the Facebook, Instagram and Facebook Lite apps — so installs from a Meta
ad the user **viewed**, or clicked in an earlier session, are attributed, not only
Play-referrer clicks. Source: [Meta Install Referrer](https://developers.facebook.com/docs/app-ads/meta-install-referrer)
(Facebook v428+, Instagram v296+, Facebook Lite v411+ on the device).

```csharp
TraqioSdk.Init("SDK_KEY", "https://api.traqio.app", userId, metaAppId: "1234567890");
```

- `metaAppId` is your Facebook app id. Omit it if your app already declares
  `com.facebook.sdk.ApplicationId` in its manifest (the Facebook SDK's key): it is read from there.
- Nothing to declare: the Android build step adds the `<queries>` entries for `com.facebook.katana`, `com.instagram.android` and `com.facebook.lite` to the generated manifest.
- The payload stays encrypted on the device. Paste your **Install Referrer Decryption Key**
  (Meta App Dashboard → Settings → Basic → Android) in Traqio → Integrations → Meta install referrer:
  the same key opens the Play referrer and this one.
- A view is credited only if the app has a view-through window set in Traqio; reports split
  clicks (`deterministic`) from views (`view_through`).

## Live and Test

The console has a **Live** mode and a **Test** mode. One SDK key serves both: each request
says which environment the app runs in.

| Environment | Console | Detected when |
|---|---|---|
| `production` | Live | nothing says the app is a test |
| `sandbox` | Test | iOS: installed from TestFlight, or run by App Review. Android: Firebase Test Lab and the Play pre-launch report |
| `debug` | Test | the Editor, a Development Build, an Android emulator, the iOS simulator |

Test data is never counted in Live reports, attributed, forwarded to ad networks or billed.
The install is remembered per mode, so a Live app installed over a Test one on the same
device still reports its own install.

Not detected:

- **Play internal, closed and open tracks.** No Android API names the track an app was
  installed from: these installs report `production`. Pass `environment: "sandbox"` in a
  build you only give to testers.
- **TestFlight or App Review.** Apple gives the same answer for both, `sandbox`.
- On iOS this SDK reads the App Store receipt's file name only: StoreKit's `AppTransaction`
  is a Swift API that Unity cannot call.

```csharp
TraqioSdk.Init("YOUR_SDK_KEY", "https://api.traqio.app", environment: "sandbox"); // overrides the detection
string mode = TraqioSdk.Environment; // "production", "sandbox" or "debug"
```

`debug: true` is short for `environment: "debug"`, `debug: false` for
`environment: "production"`; `environment` wins when both are set. `TraqioSdk.IsDebug` is
true in Test mode.

When the store says one purchase is a test, mark that event: it goes to Test and never
counts as revenue, whatever the app runs as.

```csharp
TraqioSdk.Track("purchase", 4.99f, "EUR", transactionId: product.transactionID, sandbox: true);
```

## Errors and crashes (opt-in)

```csharp
TraqioSdk.Init("YOUR_SDK_KEY", "https://api.traqio.app",
    captureErrors: true,   // C# exceptions Unity reports
    captureCrashes: true); // native crashes on iOS / Android, sent at the next launch
```

Both default to `false`. They send `$error` events, read in the console under Analytics › Errors.

- `captureErrors` listens to `Application.logMessageReceivedThreaded` for `LogType.Exception`: an
  unhandled exception in a `MonoBehaviour`, a coroutine or a thread, and any `Debug.LogException`.
  A listener is added beside the others — Unity's log and your own handlers still get every exception.
  The same error (type + stack) is sent once per launch; 20 distinct errors per launch at most.
- `captureCrashes` installs native handlers, chained in front of those already installed (Unity's crash
  reporting, another crash SDK, the system's — they still run): on iOS fatal signals (SIGSEGV, SIGABRT,
  SIGBUS, SIGILL, SIGFPE, SIGTRAP) and uncaught `NSException` (`Plugins/iOS/TraqioCrash.m`); on Android
  uncaught Java / Kotlin exceptions on any thread (`Plugins/Android/TraqioCrashReporter.java`, kept from R8
  by the Editor script). A small report is written to disk at crash time and sent as
  `kind: "native_crash"` at the next launch. A signal inside the engine's own native code on Android
  (libunity, libil2cpp) is not captured. Call `Init` in your first scene's `Awake`.
- Sent: the exception's type and the method it was thrown from
  (`NullReferenceException at PlayerController.Update`) or the signal's name, the stack, the platform,
  the app version and build. **Never an exception's message**, nothing about the player.

## Requirements

- Unity 2021.3+. Attribution is only observable on device builds installed from a store.
- Not in this SDK yet: iOS conversion values and Apple Ads attribution.

## Documentation

**https://traqio.app/docs/sdks/unity**

## License

MIT
