# Changelog — app.traqio.sdk

## 0.5.0 (unreleased)

### Added

- **Error capture, opt-in** — `TraqioSdk.Init(…, captureErrors: true)`: the C# exceptions Unity reports (unhandled in a `MonoBehaviour`, a coroutine or a thread, and `Debug.LogException`), from `Application.logMessageReceivedThreaded`. A listener added beside the others — nothing is swallowed. Sent as `$error` (`kind: "js_error"`, the script-error kind) with the platform, the app version and build. The same error once per launch, 20 distinct errors per launch at most. Default `false`.
- **Native crash capture, opt-in** — `TraqioSdk.Init(…, captureCrashes: true)`: iOS fatal signals and uncaught `NSException`, Android uncaught Java / Kotlin exceptions, through handlers chained in front of the ones already installed (Unity's crash reporting and any other crash SDK still run). A minimal report is written to disk at crash time and sent at the next launch as `$error` with `kind: "native_crash"`, at the crash's own instant. Default `false`.
- The Editor script adds `-keep class app.traqio.unity.** { *; }` to `proguard-unity.txt` (the crash reporter is reached through JNI only).

### Privacy

- Only the exception's type, the method it was thrown from and the stack leave the device — never the exception's message (a `Rethrow as` line keeps the outer type only), never anything about the player.

### Not covered

- A native signal inside the engine's own code on Android (libunity, libil2cpp).
