using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Networking;
#if UNITY_IOS && !UNITY_EDITOR
using System.Runtime.InteropServices;
#endif

namespace Traqio
{
    /// How a deep link was resolved. `IpMatch` is a probabilistic guess, opt-in
    /// per app in the console (docs/DEEP_LINKING.md §3).
    public enum TraqioDeepLinkVia
    {
        Referrer,
        IpMatch,
        Link,
    }

    /// Where a link wants the app to land (docs/DEEP_LINKING.md).
    public sealed class TraqioDeepLink
    {
        /// The destination set on the link — an in-app path ("/product/42") or an
        /// app URL ("myapp://product/42"). Null when the link carries none: the app
        /// still learns WHICH link brought the user (`Code`).
        public string DeepLink { get; internal set; }

        /// The link's slug (the `<code>` of `/c/<code>`).
        public string Code { get; internal set; }

        /// True when the link was tapped BEFORE the install; false when it opened the app.
        public bool Deferred { get; internal set; }

        public TraqioDeepLinkVia Via { get; internal set; }

        /// The URL that opened the app (direct opens only).
        public string Url { get; internal set; }
    }

    /// Traqio Unity SDK. Android reads the Play Install Referrer (deterministic);
    /// iOS registers SKAN. Persisted offline queue (PlayerPrefs) + batching +
    /// backoff retries. deviceId is a first-party id. No IDFA/GAID, no pasteboard.
    ///
    ///   TraqioSdk.Init("SDK_KEY", "https://api.traqio.app", userId);
    ///   TraqioSdk.Track("purchase", 9.99f, "USD");
    ///   TraqioSdk.Capture("level_completed", new Dictionary<string, object> { ["level"] = 3 });
    ///   TraqioSdk.OnDeepLink(link => { if (link.DeepLink != null) Route(link.DeepLink); });
    public static class TraqioSdk
    {
        private const string SdkVersion = "0.5.0";
        private const string InstallSentKey = "traq_install_sent";
        private const string QueueKey = "traq_queue";
        private const string DeviceIdKey = "traq_device_id";
        private const string LastSessionKey = "traq_last_session";
        private const string ConsentKey = "traq_consent";
        // Ad impressions (HQ cmwfo9pd): newline-joined "source\tjson" lines, and the
        // batch id beside them so a retry after a crash reuses it (server dedup).
        private const string AdQueueKey = "traq_ad_queue";
        private const string AdBatchKey = "traq_ad_batch";
        // The deferred deep link, once the server has answered for this install
        // ("null" when it answered "no link"). Persisted so it is asked exactly once.
        private const string DeferredKey = "traq_deferred_link";
        private const string DeferredPendingKey = "traq_deferred_link_pending";

        // Mirrors `parseTrackingUrl` in apps/api/src/tracking/link-rules.ts. Checked
        // on the device so the app's OWN URLs never leave it.
        private static readonly Regex UrlPrefix = new Regex(@"^https?://[^/?#]+(/[^?#]*)?", RegexOptions.IgnoreCase);
        private static readonly Regex TrackingPath = new Regex(@"^/c/[A-Za-z0-9_-]{1,50}/?$");
        private const int MaxBatch = 20;
        private const int MaxQueue = 500;
        private const float BaseFlushWait = 3f;
        private const float MaxFlushWait = 300f;

        /// How long the app must have been away before coming back counts as a NEW
        /// session. 30 minutes is the near-universal convention (GA4, Adjust,
        /// AppsFlyer), and it is also the debounce: without it every resume posts.
        private const long SessionTimeoutMs = 30 * 60 * 1000;

        private static string _sdkKey = "";
        private static string _endpoint = "";
        private static string _userId;
        private static string _metaAppId;
        private static string _context = "{}";
        private static bool _started;
        private static float _flushWait = BaseFlushWait;
        private static Runner _runner;
        private static bool _deepLinking = true;
        private static TraqioDetectedEnvironment _detected = TraqioDetectedEnvironment.Production;
        private static bool _testAds;
        // Once adRevenue captures a network, its manual calls are ignored (HQ cmwfq3ij).
        private static readonly TraqioAdRevenueGate AdGate = new TraqioAdRevenueGate(m => Debug.LogWarning(m));
        // Ad callbacks may come off the main thread (GoogleMobileAds does unless
        // RaiseAdEventsOnUnityMainThread is set) and PlayerPrefs is main-thread only:
        // impressions wait here until the runner persists them.
        private static readonly ConcurrentQueue<string> PendingAds = new ConcurrentQueue<string>();
        private static readonly List<Action<TraqioDeepLink>> DeepLinkListeners = new List<Action<TraqioDeepLink>>();
        // Links resolved before anyone subscribed — a cold start resolves the opening
        // URL before the scene that registers OnDeepLink has loaded.
        private static readonly List<TraqioDeepLink> Undelivered = new List<TraqioDeepLink>();
        private static bool _deferredSettled;
        private static TraqioDeepLink _deferredLink;
        private static readonly List<Action<TraqioDeepLink>> DeferredWaiters = new List<Action<TraqioDeepLink>>();

#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")] private static extern void traq_registerSkan();
        [DllImport("__Internal")] private static extern void traq_updateConversionValue(int value);
        [DllImport("__Internal")] private static extern int traq_isSimulator();
        [DllImport("__Internal")] private static extern string traq_receiptName();
        [DllImport("__Internal")] private static extern string traq_bundleVersion();
        [DllImport("__Internal")] private static extern int traq_crash_install(string header);
        [DllImport("__Internal")] private static extern string traq_crash_take_pending();
#endif

#if UNITY_ANDROID && !UNITY_EDITOR
        private static volatile string _referrer;
        private static volatile bool _referrerReady;
        // Meta's Install Referrer (TraqioMetaReferrer.cs), read on a worker thread.
        private static volatile string _metaField = "";
        private static volatile bool _metaReady;
#endif

        /// <param name="deepLinking">Deep linking (docs/DEEP_LINKING.md). On the first
        /// launch of a fresh install, asks once where the link that brought the user
        /// wanted them to land; and listens to <c>Application.deepLinkActivated</c> for
        /// universal / App Links that open the app. Default true.</param>
        /// <param name="consent">The user's ad-sharing consent, when your consent UI
        /// already knows it; null = not collected (nothing is sent). See SetConsent.</param>
        /// <param name="debug">Shorthand for <paramref name="environment"/>: true =
        /// <c>debug</c>, false = <c>production</c>.</param>
        /// <param name="testAds">True while the game serves AdMob / MAX TEST ad units:
        /// their revenue is logged by the API but never counted.</param>
        /// <param name="adRevenue">Ad revenue capture (HQ cmwfo9pd) — see
        /// <see cref="TraqioAdRevenue"/>. MAX: automatic. AdMob: one line per ad.</param>
        /// <param name="metaAppId">Android: your Facebook app id, to read Meta's Install
        /// Referrer (Facebook / Instagram app clicks AND views — see TraqioMetaReferrer.cs).
        /// Null = read from the manifest's <c>com.facebook.sdk.ApplicationId</c>; neither = skipped.</param>
        /// <param name="environment">Null (default) = detected: <c>debug</c> in
        /// the Editor, a Development Build, an emulator or the simulator; <c>sandbox</c> on
        /// TestFlight, in App Review and on Google's test robots; else <c>production</c>.
        /// <c>production</c> is the product's Live mode; <c>sandbox</c> and <c>debug</c> are its
        /// Test mode, never counted in Live, attributed, forwarded to ad networks or billed. A
        /// Play internal / closed track is NOT detected — no Android API names the track — so
        /// pass <c>sandbox</c> for a build you only give to testers.</param>
        /// <param name="captureErrors">Default false. True sends the C# exceptions Unity reports
        /// (an unhandled one in a MonoBehaviour, a coroutine or a thread, and any
        /// <c>Debug.LogException</c>) as <c>$error</c> events, read in the console under
        /// Analytics › Errors: the exception's type, the method it was thrown from and the
        /// stack — never the exception's message. Listens to
        /// <c>Application.logMessageReceivedThreaded</c> beside every other listener (nothing is
        /// swallowed); the same error is sent once per launch, 20 distinct ones at most.</param>
        /// <param name="captureCrashes">Default false. True installs native crash capture on
        /// iOS (fatal signals and uncaught NSException) and Android (uncaught Java / Kotlin
        /// exceptions), CHAINED in front of the handlers already installed — Unity's own crash
        /// reporting and any other crash SDK still run. A minimal report is written to disk at
        /// crash time and sent as <c>$error</c> (<c>kind: "native_crash"</c>) at the next launch.
        /// Call <c>Init</c> as early as possible (the first scene's <c>Awake</c>).</param>
        public static void Init(string sdkKey, string endpoint, string userId = null, bool deepLinking = true, bool? consent = null, bool? debug = null,
            bool testAds = false, TraqioAdRevenue adRevenue = null, string metaAppId = null, string environment = null,
            bool captureErrors = false, bool captureCrashes = false)
        {
            if (_started) return;
            _started = true;
            _testAds = testAds;
            // At Init, before the first ad shows: an impression paid before the
            // subscription is not replayed.
            if (adRevenue != null && adRevenue.AppLovinMax)
            {
                if (TraqioAdRules.SubscribeMax(QueueMaxJson, NewId, NowSeconds) == 0)
                    Debug.LogWarning("[traqio] adRevenue.AppLovinMax is on but the AppLovin MAX plugin was not found.");
                else
                    AdGate.Arm(TraqioAdRevenueGate.AppLovinMax); // captured: manual MAX calls are ignored from now on
            }
            // WatchAdMob is the AdMob capture: with the flag on, it is the only AdMob
            // path — as long as GoogleMobileAds is in the game.
            if (adRevenue != null && adRevenue.AdMob && TraqioAdRules.FindType("GoogleMobileAds.Api.AdValue") != null)
                AdGate.Arm(TraqioAdRevenueGate.AdMob);
            _sdkKey = sdkKey;
            _endpoint = endpoint.TrimEnd('/');
            _userId = userId;
            _metaAppId = metaAppId;
            _deepLinking = deepLinking;
            // Synchronous, before the runner starts: the first request already carries it.
            _detected = TraqioEnvironmentRules.Chosen(environment, debug) ?? DetectEnvironment();
            if (consent.HasValue) SetConsent(consent.Value);
            _context = BuildContext();
            // The last run's crash first, then this run's handlers (HQ cmxs8rtu).
            if (captureCrashes) WireCrashCapture();
            if (captureErrors) WireErrorCapture();

            var go = new GameObject("Traqio");
            UnityEngine.Object.DontDestroyOnLoad(go);
            _runner = go.AddComponent<Runner>();
            _runner.StartCoroutine(_runner.Startup());
        }

        public static void SetUserId(string id) => _userId = id;

        /// `production`, `sandbox` or `debug` — see Init's `environment`, which settles it.
        public static string Environment => _detected.Environment;

        /// Whether this app reports to the product's Test mode: any environment but `production`.
        public static bool IsDebug => _detected.IsDebug;

        private static TraqioDetectedEnvironment DetectEnvironment()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            // Google's robots first: some of them are emulators.
            try
            {
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                using var resolver = activity.Call<AndroidJavaObject>("getContentResolver");
                using var settings = new AndroidJavaClass("android.provider.Settings$System");
                // https://firebase.google.com/docs/test-lab/android/android-studio
                if (settings.CallStatic<string>("getString", resolver, "firebase.test.lab") == "true")
                    return new TraqioDetectedEnvironment("sandbox", "test_lab");
            }
            catch { /* no answer: the next signal decides */ }
            try
            {
                using var build = new AndroidJavaClass("android.os.Build");
                if (TraqioEnvironmentRules.IsEmulator(build.GetStatic<string>("FINGERPRINT"), build.GetStatic<string>("MODEL"),
                    build.GetStatic<string>("HARDWARE"), build.GetStatic<string>("PRODUCT")))
                    return new TraqioDetectedEnvironment("debug", "emulator");
            }
            catch { /* same */ }
#elif UNITY_IOS && !UNITY_EDITOR
            if (traq_isSimulator() != 0) return new TraqioDetectedEnvironment("debug", "simulator");
#endif
            // isDebugBuild is true in the Editor and in a "Development Build" player.
            if (Debug.isDebugBuild || Application.isEditor) return new TraqioDetectedEnvironment("debug", "debug_build");
#if UNITY_IOS && !UNITY_EDITOR
            return TraqioEnvironmentRules.FromReceipt(traq_receiptName());
#else
            return TraqioDetectedEnvironment.Production;
#endif
        }

        /// The store's build number (versionCode / CFBundleVersion), or null.
        private static string AppBuild()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                using var packages = activity.Call<AndroidJavaObject>("getPackageManager");
                using var info = packages.Call<AndroidJavaObject>("getPackageInfo", activity.Call<string>("getPackageName"), 0);
                using var version = new AndroidJavaClass("android.os.Build$VERSION");
                var code = version.GetStatic<int>("SDK_INT") >= 28 ? info.Call<long>("getLongVersionCode") : info.Get<int>("versionCode");
                return code.ToString(CultureInfo.InvariantCulture);
            }
            catch { return null; }
#elif UNITY_IOS && !UNITY_EDITOR
            return traq_bundleVersion();
#else
            return null;
#endif
        }

        // The install flag is kept per mode, so a release build installed over a
        // development build (or the reverse) still reports its own install.
        private static string InstallKey => IsDebug ? InstallSentKey + "_debug" : InstallSentKey;

        /// The user's consent to SHARING their data with ad networks (Meta, TikTok,
        /// outbound postbacks). "Denied" keeps first-party measurement — installs,
        /// events and sessions still reach Traqio — but the server forwards nothing.
        /// Not a CMP: call this from your own consent UI. Persisted, and sent with
        /// every later request; never sent while it has never been set.
        public static void SetConsent(bool granted)
        {
            PlayerPrefs.SetString(ConsentKey, granted ? "granted" : "denied");
            PlayerPrefs.Save();
        }

        /// True when `url` is one of our tracking links (`http(s)://<host>/c/<code>`).
        public static bool IsTrackingUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;
            var m = UrlPrefix.Match(url);
            return m.Success && TrackingPath.IsMatch(m.Groups[1].Value);
        }

        /// Subscribe to deep links — direct opens AND the one deferred link of a fresh
        /// install. Links resolved before the first subscriber are delivered to it on
        /// subscription, so a cold start does not lose the link that opened the app.
        /// Called on the main thread. Returns the unsubscribe action.
        public static Action OnDeepLink(Action<TraqioDeepLink> listener)
        {
            if (listener == null) return () => { };
            DeepLinkListeners.Add(listener);
            var pending = Undelivered.ToList();
            Undelivered.Clear();
            foreach (var link in pending) Deliver(listener, link);
            return () => DeepLinkListeners.Remove(listener);
        }

        /// A URL opened the app. Universal / App Links are wired automatically
        /// (<c>Application.deepLinkActivated</c>); call this only for URLs that reach
        /// the game another way. Only our tracking URLs leave the device; anything
        /// else resolves to null without a request. Resolving also records the click,
        /// which the OS skipped by opening the app directly.
        public static void HandleUrl(string url, Action<TraqioDeepLink> done = null)
        {
            if (!_started || !_deepLinking || _runner == null || !IsTrackingUrl(url))
            {
                done?.Invoke(null);
                return;
            }
            _runner.StartCoroutine(_runner.ResolveOpen(url, done));
        }

        /// The deferred deep link of this install, if it came from one — resolved
        /// once, on the first launch, and remembered. Null on every install that did
        /// not come from a link (and on iOS unless the IP match is on for this app).
        public static void GetDeferredDeepLink(Action<TraqioDeepLink> done)
        {
            if (done == null) return;
            if (!_started || !_deepLinking || _deferredSettled) done(_deferredLink);
            else DeferredWaiters.Add(done);
        }

        private static void SettleDeferred(TraqioDeepLink link)
        {
            _deferredSettled = true;
            _deferredLink = link;
            var waiters = DeferredWaiters.ToList();
            DeferredWaiters.Clear();
            foreach (var w in waiters)
            {
                try { w(link); } catch (Exception e) { Debug.LogException(e); }
            }
        }

        private static void EmitDeepLink(TraqioDeepLink link)
        {
            if (DeepLinkListeners.Count == 0)
            {
                Undelivered.Add(link);
                return;
            }
            foreach (var listener in DeepLinkListeners.ToList()) Deliver(listener, link);
        }

        // A throwing listener must not stop the others.
        private static void Deliver(Action<TraqioDeepLink> listener, TraqioDeepLink link)
        {
            try { listener(link); } catch (Exception e) { Debug.LogException(e); }
        }

        /// `,"consent":"granted|denied"` — or nothing, while it has never been set.
        /// Read at send time, so a queued event travels with the CURRENT consent.
        private static string ConsentField()
        {
            var c = PlayerPrefs.GetString(ConsentKey, "");
            return c == "granted" || c == "denied" ? ",\"consent\":\"" + c + "\"" : "";
        }

        // ── deep-link JSON (what /deeplink/* answer, and what is persisted) ──
        [Serializable]
        private class LinkJson
        {
            public bool matched;
            public string via;
            public string code;
            public string deepLink;
        }

        private static string NullIfEmpty(string s) => string.IsNullOrEmpty(s) ? null : s;

        /// An API answer → the callback's shape, or null when nothing matched.
        private static TraqioDeepLink ToDeepLink(string json, bool deferred, string url)
        {
            LinkJson a;
            try { a = JsonUtility.FromJson<LinkJson>(json); } catch { return null; }
            if (a == null || !a.matched) return null;
            TraqioDeepLinkVia via;
            switch (a.via)
            {
                case "referrer": via = TraqioDeepLinkVia.Referrer; break;
                case "ip_match": via = TraqioDeepLinkVia.IpMatch; break;
                case "link": via = TraqioDeepLinkVia.Link; break;
                default: return null;
            }
            return new TraqioDeepLink
            {
                DeepLink = NullIfEmpty(a.deepLink),
                Code = NullIfEmpty(a.code),
                Deferred = deferred,
                Via = via,
                Url = url,
            };
        }

        private static string ViaName(TraqioDeepLinkVia via) =>
            via == TraqioDeepLinkVia.Referrer ? "referrer" : via == TraqioDeepLinkVia.IpMatch ? "ip_match" : "link";

        // Stored in the answer's own shape, so ToDeepLink reads both.
        private static string Serialize(TraqioDeepLink link) =>
            link == null
                ? "null"
                : JsonUtility.ToJson(new LinkJson
                {
                    matched = true,
                    via = ViaName(link.Via),
                    code = link.Code,
                    deepLink = link.DeepLink,
                });

        // ── errors and native crashes (HQ cmxs8rtu) — TraqioErrors.cs holds the rules ──

        // Unity's log callback runs on any thread, and PlayerPrefs is main-thread only:
        // captured errors wait here until the runner queues them (next frame).
        private static readonly ConcurrentQueue<Dictionary<string, object>> PendingErrors = new ConcurrentQueue<Dictionary<string, object>>();
        private static TraqioErrorCapture _errorCapture;

        /// "ios" / "android" on a device; null in the Editor and on other platforms.
        private static string ErrorPlatform()
        {
#if UNITY_IOS && !UNITY_EDITOR
            return "ios";
#elif UNITY_ANDROID && !UNITY_EDITOR
            return "android";
#else
            return null;
#endif
        }

        private static void WireErrorCapture()
        {
            if (_errorCapture != null) return;
            // Read once, on the main thread: Application.version is not safe off it.
            var ctx = new TraqioErrorContext(ErrorPlatform(), Application.version, AppBuild());
            _errorCapture = new TraqioErrorCapture(() => ctx, props => PendingErrors.Enqueue(props));
            // ADDED beside every other listener: Unity's own log and the game's handlers still run.
            Application.logMessageReceivedThreaded += (condition, stackTrace, type) =>
                _errorCapture.Offer(condition, stackTrace, type == LogType.Exception);
        }

        private static void QueuePendingErrors()
        {
            while (PendingErrors.TryDequeue(out var props))
            {
                try { AnalyticsEngine.Error(props); }
                catch { /* never the game's error */ }
            }
        }

        /// The crash an earlier run left on disk — read, removed, queued at its own instant —
        /// then this run's native handlers. Never throws into Init.
        private static void WireCrashCapture()
        {
            string pending = null;
            try
            {
                var header = TraqioErrorRules.CrashHeader(ErrorPlatform() ?? "unknown", Application.version, AppBuild());
#if UNITY_IOS && !UNITY_EDITOR
                pending = traq_crash_take_pending();
                if (traq_crash_install(header) < 0) Debug.LogWarning("[traqio] captureCrashes: the crash handlers could not be installed.");
#elif UNITY_ANDROID && !UNITY_EDITOR
                using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                using (var activity = player.GetStatic<AndroidJavaObject>("currentActivity"))
                using (var reporter = new AndroidJavaClass("app.traqio.unity.TraqioCrashReporter"))
                {
                    pending = reporter.CallStatic<string>("takePending", activity);
                    reporter.CallStatic<bool>("install", activity, header);
                }
#else
                _ = header; // The Editor and desktop players: no native crash capture.
#endif
            }
            catch (Exception e)
            {
                Debug.LogWarning("[traqio] captureCrashes unavailable: " + e.Message);
            }
            if (pending == null) return;
            try
            {
                var crash = TraqioErrorRules.NativeCrash(TraqioErrorRules.ParseCrashReport(pending));
                if (crash != null) AnalyticsEngine.Error(crash.Props, crash.Ts);
            }
            catch { /* a malformed report is dropped */ }
        }

        // ── product analytics (HQ cmwux580) — TraqioAnalytics.cs holds the rules ──

        // PlayerPrefs is written in memory on every call and saved to disk by the flush
        // and on pause (Unity also saves on quit): a Save() per event would hit the disk.
        private static TraqioAnalyticsEngine _analytics;

        private static TraqioAnalyticsEngine AnalyticsEngine =>
            _analytics ??= new TraqioAnalyticsEngine(
                k => PlayerPrefs.HasKey(k) ? PlayerPrefs.GetString(k) : null,
                (k, v) => PlayerPrefs.SetString(k, v),
                () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                NewId);

        /// <summary>A product-analytics event — <c>level_completed</c>, <c>shop_opened</c>… —
        /// read in the console's Analytics section (events, funnels, property splits).
        /// NOT a conversion: never billed, never sent to an ad network (that is
        /// <c>Track</c>). Batched to <c>/ingest/analytics</c>, kept offline and retried;
        /// never throws. Names starting with <c>$</c> are reserved; properties must be
        /// JSON (text, numbers, booleans, lists, dictionaries) under 4 KB, else they are
        /// dropped and the event kept. Ignored before <c>Init</c>, like <c>Track</c>.
        /// <code>TraqioSdk.Capture("level_completed", new Dictionary&lt;string, object&gt; { ["level"] = 3 });</code></summary>
        public static void Capture(string name, IDictionary<string, object> props = null)
        {
            if (!_started) return;
            try { AnalyticsEngine.Capture(name, props); }
            catch (Exception e) { Debug.LogWarning("[traqio] capture failed: " + e.Message); }
        }

        /// <summary>A screen view — the game's page view, read under « Top pages » and
        /// usable as a funnel step. Call it when a scene or menu is shown. The same screen
        /// twice in a row inside a session counts once; custom events captured afterwards
        /// carry it as their page.
        /// <code>TraqioSdk.Screen("Shop");</code></summary>
        public static void Screen(string name, IDictionary<string, object> props = null)
        {
            if (!_started) return;
            try { AnalyticsEngine.Screen(name, props); }
            catch (Exception e) { Debug.LogWarning("[traqio] screen failed: " + e.Message); }
        }

        /// <summary>Who the player is, and what they are: sets the user id (like
        /// <c>SetUserId</c>) and, with traits, the user's PROPERTIES — read in the console
        /// as a breakdown and a cohort condition. <paramref name="traits"/> overwrite;
        /// <paramref name="traitsOnce"/> are written only where the user has none yet.
        /// Values are text, numbers or booleans — never an email or a name. At most 50 keys.
        /// <code>TraqioSdk.Identify("u_123", new Dictionary&lt;string, object&gt; { ["plan"] = "vip" });</code></summary>
        public static void Identify(string userId, IDictionary<string, object> traits = null, IDictionary<string, object> traitsOnce = null)
        {
            if (!_started || string.IsNullOrWhiteSpace(userId)) return;
            try
            {
                _userId = userId.Trim();
                AnalyticsEngine.Identify(_userId, traits, traitsOnce);
            }
            catch (Exception e) { Debug.LogWarning("[traqio] identify failed: " + e.Message); }
        }

        /// <summary>Super-properties: added to every later analytics event (and across
        /// launches) — a build flavour, an A/B arm. An event's own property of the same
        /// name wins. <c>Unregister(key)</c> removes one.</summary>
        public static void Register(IDictionary<string, object> props)
        {
            if (!_started) return;
            try { AnalyticsEngine.Register(props); }
            catch (Exception e) { Debug.LogWarning("[traqio] register failed: " + e.Message); }
        }

        /// <summary>Stop adding one super-property to the events.</summary>
        public static void Unregister(string key)
        {
            if (!_started) return;
            try { AnalyticsEngine.Unregister(key); }
            catch (Exception e) { Debug.LogWarning("[traqio] unregister failed: " + e.Message); }
        }

        /// <summary>The super-properties <c>Register</c> set — a copy.</summary>
        public static Dictionary<string, object> GetSuperProperties() => _started ? AnalyticsEngine.SuperProperties() : new Dictionary<string, object>();

        /// <summary>The account (B2B) the player belongs to — a guild, a studio, a
        /// company: every later analytics event counts for that account, so the
        /// console's Analytics can count accounts (funnels, retention, unique accounts).
        /// The type is lowercase (<c>company</c>, <c>guild</c>), the key your own account
        /// id (never an email); at most 5 types. Kept across launches;
        /// <c>ResetGroups()</c> on sign-out. Traits follow <c>Identify</c>'s rules — never
        /// an email or a person's name.
        /// <code>TraqioSdk.Group("company", accountId, new Dictionary&lt;string, object&gt; { ["plan"] = "pro", ["seats"] = 12 });</code></summary>
        public static void Group(string groupType, string groupKey, IDictionary<string, object> traits = null, IDictionary<string, object> traitsOnce = null)
        {
            if (!_started) return;
            try { AnalyticsEngine.Group(groupType, groupKey, traits, traitsOnce); }
            catch (Exception e) { Debug.LogWarning("[traqio] group failed: " + e.Message); }
        }

        /// <summary>Forget every group (sign-out): later events count for no account.</summary>
        public static void ResetGroups()
        {
            if (!_started) return;
            try { AnalyticsEngine.ResetGroups(); }
            catch (Exception e) { Debug.LogWarning("[traqio] resetGroups failed: " + e.Message); }
        }

        /// <summary>The groups <c>Group</c> set (type → key) — a copy.</summary>
        public static Dictionary<string, string> GetGroups() => _started ? AnalyticsEngine.Groups() : new Dictionary<string, string>();

        /// <summary>Two ids, one person: the player known so far as
        /// <paramref name="previousId"/> (a guest id, an id from before sign-up) IS the
        /// current user (<c>SetUserId</c> / <c>Identify</c>). Their analytics history and
        /// properties are merged under the current id — from a game, only what THIS
        /// device sent under <paramref name="previousId"/>. Ignored without a current
        /// user id, when <paramref name="previousId"/> is the current one, and before
        /// <c>Init</c>, like <c>Identify</c>.
        /// <code>TraqioSdk.Identify("u_123"); TraqioSdk.Alias("guest_8f2c");</code></summary>
        public static void Alias(string previousId)
        {
            if (!_started) return;
            try { AnalyticsEngine.Alias(_userId, previousId); }
            catch (Exception e) { Debug.LogWarning("[traqio] alias failed: " + e.Message); }
        }

        /// <summary>Sign-out: forget who the player was on this device — the user id
        /// (also the one <c>Track</c> sends), the super-properties, the groups, the
        /// current screen — and end the analytics session. Events already queued keep
        /// the user they were captured under. The device id, the consent and the
        /// conversion queue are KEPT: the device id is the install's attribution
        /// identity. Works before <c>Init</c> too. Main thread (PlayerPrefs).</summary>
        public static void Reset()
        {
            try
            {
                AnalyticsEngine.Reset(_userId);
                // A sign-out is rare and must not come back after a crash: saved now.
                PlayerPrefs.Save();
            }
            catch (Exception e) { Debug.LogWarning("[traqio] reset failed: " + e.Message); }
            _userId = null;
        }

        /// <summary>An experiment exposure: the player SAW <paramref name="variant"/> of
        /// <paramref name="experiment"/> — what the console's experiment analysis reads.
        /// Your game assigns the variant; call this where the player first meets it.
        /// Sends <c>$exposure { ...props, experiment, variant }</c>; both are 1–200
        /// characters, else ignored.
        /// <code>TraqioSdk.Exposure("shop_layout", "b");</code></summary>
        public static void Exposure(string experiment, string variant, IDictionary<string, object> props = null)
        {
            if (!_started) return;
            try { AnalyticsEngine.Exposure(experiment, variant, props); }
            catch (Exception e) { Debug.LogWarning("[traqio] exposure failed: " + e.Message); }
        }

        /// <summary>A conversion event — a purchase, a sign-up — attributed to the install's
        /// source and forwarded to the ad networks. <paramref name="value"/> is revenue DECLARED by the app.
        /// <paramref name="transactionId"/> is the STORE's id for this purchase — Unity IAP's
        /// <c>product.transactionID</c> (StoreKit's transaction id on iOS, Play's order id GPA.… on
        /// Android). With it, the server keys the event on the same id RevenueCat / App Store
        /// Server Notifications / Play RTDN produce for that transaction, so a purchase they
        /// also report is counted once; without it, twice. <paramref name="store"/> defaults to
        /// <c>app_store</c> on iOS, <c>play_store</c> on Android (<c>mac_app_store</c>, <c>amazon</c>, <c>stripe</c>).
        /// <paramref name="sandbox"/>: true when the store or RevenueCat (<c>entitlement.isSandbox</c>)
        /// says this purchase is a test: it goes to Test mode and never counts as revenue,
        /// whatever environment the app runs in.
        /// <code>TraqioSdk.Track("purchase", 4.99f, "EUR", transactionId: product.transactionID);</code></summary>
        public static void Track(string name, float? value = null, string currency = null, string transactionId = null, string store = null,
            bool sandbox = false)
        {
            if (!_started) return;
            var sb = new StringBuilder();
            sb.Append("{\"name\":\"").Append(Esc(name)).Append("\",\"eventId\":\"").Append(Guid.NewGuid().ToString()).Append('"');
            if (value.HasValue) sb.Append(",\"value\":").Append(value.Value.ToString(CultureInfo.InvariantCulture));
            if (currency != null) sb.Append(",\"currency\":\"").Append(Esc(currency)).Append('"');
#if UNITY_IOS
            sb.Append(TraqioRevenueKey.JsonFields(transactionId, store, "ios"));
#else
            // Same platform the install is filed under (PlatformName): Android outside iOS builds.
            sb.Append(TraqioRevenueKey.JsonFields(transactionId, store, "android"));
#endif
            if (sandbox) sb.Append(",\"sandbox\":true");
            sb.Append('}');
            Enqueue(sb.ToString());
        }

        // ── ad revenue (HQ cmwfo9pd) ──

        /// <summary>AdMob in ONE line per ad — GoogleMobileAds has no app-wide paid
        /// event. Call it once the ad is loaded (any format):
        /// <code>TraqioSdk.WatchAdMob(interstitialAd);</code>
        /// Subscribes to the ad's <c>OnAdPaid</c> beside your own handlers. Typed
        /// <c>object</c> so this package never references GoogleMobileAds.</summary>
        public static bool WatchAdMob(object ad) => _started && TraqioAdRules.WatchAdMob(ad, QueueAdMobJson, NewId, NowSeconds);

        /// <summary>Report one AdMob impression by hand, from your own <c>OnAdPaid</c>:
        /// <c>ad.OnAdPaid += v => TraqioSdk.TrackAdRevenue(v.Value, v.CurrencyCode, "estimated", unitId, "rewarded");</c>
        /// Ignored (one warning) once <c>adRevenue: new TraqioAdRevenue(adMob: true)</c>
        /// makes <c>WatchAdMob</c> the AdMob path.</summary>
        public static void TrackAdRevenue(long valueMicros, string currency, string precision = "unknown", string adUnitId = null,
            string adFormat = null, string adSourceName = null)
        {
            if (!_started || !AdGate.AllowsManual(TraqioAdRevenueGate.AdMob, "TrackAdRevenue")) return;
            QueueAdMobJson(TraqioAdRules.ImpressionJson(valueMicros, currency, precision, adUnitId, adFormat, adSourceName, NowSeconds(), NewId(),
                TraqioAdRules.OriginManual));
        }

        /// <summary>Report one AppLovin MAX impression by hand (revenue in USD, as MAX
        /// reports it). Unneeded — and ignored, with one warning — once
        /// <c>adRevenue: new TraqioAdRevenue(appLovinMax: true)</c> captures MAX.</summary>
        public static void TrackMaxAdRevenue(double revenue, string revenuePrecision = null, string adUnitId = null, string format = null,
            string networkName = null)
        {
            if (!_started || !AdGate.AllowsManual(TraqioAdRevenueGate.AppLovinMax, "TrackMaxAdRevenue")) return;
            QueueMaxJson(TraqioAdRules.MaxImpressionJson(revenue, revenuePrecision, adUnitId, format, networkName, NowSeconds(), NewId(),
                TraqioAdRules.OriginManual));
        }

        private static string NewId() => Guid.NewGuid().ToString();

        private static long NowSeconds() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Any thread: only the concurrent queue is touched here.
        private static void QueueAdMobJson(string json)
        {
            if (json != null) PendingAds.Enqueue(TraqioAdRules.SourceAdMob + "\t" + json);
        }

        private static void QueueMaxJson(string json)
        {
            if (json != null) PendingAds.Enqueue(TraqioAdRules.SourceMax + "\t" + json);
        }

        // Main thread: move what the callbacks queued into PlayerPrefs.
        private static void PersistPendingAds()
        {
            if (PendingAds.IsEmpty) return;
            var lines = LoadAdQueue();
            while (PendingAds.TryDequeue(out var line)) lines.Add(line);
            if (lines.Count > TraqioAdRules.MaxAdQueue) lines = lines.Skip(lines.Count - TraqioAdRules.MaxAdQueue).ToList();
            SaveAdQueue(lines);
        }

        private static List<string> LoadAdQueue()
        {
            var raw = PlayerPrefs.GetString(AdQueueKey, "");
            return raw.Length == 0 ? new List<string>() : raw.Split('\n').ToList();
        }

        private static void SaveAdQueue(List<string> lines)
        {
            PlayerPrefs.SetString(AdQueueKey, string.Join("\n", lines));
            PlayerPrefs.Save();
        }

        // ── queue (newline-joined event JSON strings in PlayerPrefs) ──
        private static void Enqueue(string eventJson)
        {
            var lines = LoadQueue();
            lines.Add(eventJson);
            while (lines.Count > MaxQueue) lines.RemoveAt(0);
            SaveQueue(lines);
        }

        private static List<string> LoadQueue()
        {
            var raw = PlayerPrefs.GetString(QueueKey, "");
            if (string.IsNullOrEmpty(raw)) return new List<string>();
            return raw.Split('\n').Where(s => s.Length > 0).ToList();
        }

        private static void SaveQueue(List<string> lines)
        {
            PlayerPrefs.SetString(QueueKey, string.Join("\n", lines));
            PlayerPrefs.Save();
        }

        private static string BuildContext()
        {
            var sb = new StringBuilder();
            sb.Append("{\"deviceId\":\"").Append(Esc(GetOrCreateDeviceId())).Append('"');
            sb.Append(",\"deviceModel\":\"").Append(Esc(SystemInfo.deviceModel)).Append('"');
            sb.Append(",\"osVersion\":\"").Append(Esc(SystemInfo.operatingSystem)).Append('"');
            sb.Append(",\"appVersion\":\"").Append(Esc(Application.version)).Append('"');
            var appBuild = AppBuild();
            if (!string.IsNullOrEmpty(appBuild)) sb.Append(",\"appBuild\":\"").Append(Esc(appBuild)).Append('"');
            sb.Append(",\"locale\":\"").Append(Esc(CultureInfo.CurrentCulture.Name)).Append('"');
            sb.Append(",\"sdkVersion\":\"").Append(SdkVersion).Append("\"}");
            return sb.ToString();
        }

        private static string GetOrCreateDeviceId()
        {
            var existing = PlayerPrefs.GetString(DeviceIdKey, "");
            if (!string.IsNullOrEmpty(existing)) return existing;
            var id = Guid.NewGuid().ToString();
            PlayerPrefs.SetString(DeviceIdKey, id);
            PlayerPrefs.Save();
            return id;
        }

        private static string Esc(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");

        // ── coroutine runner ──
        private class Runner : MonoBehaviour
        {
            // Flush when the app goes to the background; record a session when it
            // comes back. Debounced inside StartSession, so a quick alt-tab posts
            // nothing.
            private void Update()
            {
                PersistPendingAds();
                QueuePendingErrors();
            }

            private void OnApplicationPause(bool paused)
            {
                if (paused)
                {
                    PlayerPrefs.Save();
                    StartCoroutine(Flush());
                }
                else if (_started) StartCoroutine(StartSession(false));
            }

            public IEnumerator Startup()
            {
                // Read BEFORE the install is marked sent: only a fresh install may ask
                // for a deferred link. An existing user updating to this SDK version
                // must not be routed by somebody else's click from the same address.
                var freshInstall = PlayerPrefs.GetInt(InstallKey, 0) == 0;
                string referrer = null;
                var referrerRead = false;
                var metaField = "";
                if (freshInstall)
                {
#if UNITY_ANDROID && !UNITY_EDITOR
                    yield return ReadReferrer(r => referrer = r);
                    referrerRead = true;
                    yield return ReadMetaReferrers(f => metaField = f);
#elif UNITY_IOS && !UNITY_EDITOR
                    traq_registerSkan();
#endif
                    yield return SendInstall(referrer, metaField);
                }

                if (_deepLinking)
                {
                    WireDeepLinks();
                    yield return ResolveDeferredOnce(freshInstall, referrer, referrerRead);
                }
                else
                {
                    SettleDeferred(null);
                }

                // Always, not debounced: Init() means the app was opened, and the
                // first open of a day is what the whole retention number rests on.
                yield return StartSession(true);

                while (true)
                {
                    yield return new WaitForSeconds(_flushWait);
                    yield return Flush();
                }
            }

            /// One app open - the signal that makes "did the user come back on day
            /// n" answerable at all. See docs/SESSIONS.md.
            ///
            /// No queue, deliberately: the marker is written only on success, so a
            /// failed post is retried by the next resume. The signal is read at DAY
            /// granularity, so a post lost at 09:00 is recovered by any open before
            /// midnight.
            private IEnumerator StartSession(bool force)
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (!force)
                {
                    // PlayerPrefs has no long; the millisecond epoch is stored as a
                    // string for exactly that reason.
                    long.TryParse(PlayerPrefs.GetString(LastSessionKey, "0"), out var last);
                    if (last != 0L && now - last < SessionTimeoutMs) yield break;
                }

                var sb = new StringBuilder();
                sb.Append("{\"sdkKey\":\"").Append(Esc(_sdkKey)).Append('"');
                sb.Append(",\"deviceId\":\"").Append(Esc(GetOrCreateDeviceId())).Append('"');
                sb.Append(",\"sessionId\":\"").Append(Guid.NewGuid().ToString()).Append('"');
                sb.Append(",\"ts\":").Append((now / 1000).ToString(CultureInfo.InvariantCulture));
                if (_userId != null) sb.Append(",\"appUserId\":\"").Append(Esc(_userId)).Append('"');
                sb.Append(ConsentField());
                sb.Append(",\"context\":").Append(_context);
                sb.Append('}');

                var ok = false;
                yield return Post(sb.ToString(), r => ok = r, "/ingest/session");
                if (ok)
                {
                    PlayerPrefs.SetString(LastSessionKey, now.ToString(CultureInfo.InvariantCulture));
                    PlayerPrefs.Save();
                }
            }

            /// <param name="metaField">The `,"metaInstallReferrers":[…]` fragment, or "".</param>
            private IEnumerator SendInstall(string referrer, string metaField)
            {
                var sb = new StringBuilder();
                sb.Append("{\"sdkKey\":\"").Append(Esc(_sdkKey)).Append('"').Append(ConsentField())
                  .Append(",\"install\":{\"platform\":\"")
                  .Append(PlatformName()).Append("\",\"context\":").Append(_context);
                if (referrer != null) sb.Append(",\"installReferrer\":\"").Append(Esc(referrer)).Append('"');
                sb.Append(metaField ?? "");
                if (_userId != null) sb.Append(",\"appUserId\":\"").Append(Esc(_userId)).Append('"');
                sb.Append("}}");
                var ok = false;
                yield return Post(sb.ToString(), r => ok = r);
                if (ok) { PlayerPrefs.SetInt(InstallKey, 1); PlayerPrefs.Save(); }
            }

            private IEnumerator Flush()
            {
                var lines = LoadQueue();
                if (lines.Count == 0)
                {
                    // Events first, then ad impressions, then analytics: neither queue
                    // ever holds an event back, and analytics waits on a failing ad batch.
                    var adsOk = false;
                    yield return FlushAds(r => adsOk = r);
                    if (adsOk) yield return FlushAnalytics();
                    yield break;
                }
                var batch = lines.Take(MaxBatch).ToList();
                // Identity travels with every batch, not just the install: it is how the
                // API attaches these events (and their revenue) to this device's install,
                // and Meta/TikTok reject forwarded events with no user id. First-party only.
                var body = "{\"sdkKey\":\"" + Esc(_sdkKey) + "\",\"events\":[" + string.Join(",", batch) + "]"
                    + ",\"deviceId\":\"" + Esc(GetOrCreateDeviceId()) + "\""
                    + (_userId != null ? ",\"appUserId\":\"" + Esc(_userId) + "\"" : "")
                    + ConsentField()
                    + "}";
                var ok = false;
                yield return Post(body, r => ok = r);
                if (ok)
                {
                    var current = LoadQueue();
                    SaveQueue(current.Skip(batch.Count).ToList());
                    _flushWait = BaseFlushWait;
                }
                else
                {
                    _flushWait = Mathf.Min(_flushWait * 2f, MaxFlushWait);
                }
            }

            /// One batch of ad impressions — one source per batch — to /ingest/ad-revenue.
            private IEnumerator FlushAds(Action<bool> done)
            {
                PersistPendingAds();
                var lines = LoadAdQueue();
                if (lines.Count == 0)
                {
                    done(true);
                    yield break;
                }
                var sources = lines.Select(l => l.Split('\t')[0]).ToList();
                var count = TraqioAdRules.NextBatchSize(sources);
                // Minted BEFORE the request and persisted: a crash mid-flight retries
                // under the same id, and the server dedups instead of counting twice.
                var batchId = PlayerPrefs.GetString(AdBatchKey, "");
                if (batchId.Length == 0)
                {
                    batchId = NewId();
                    PlayerPrefs.SetString(AdBatchKey, batchId);
                    PlayerPrefs.Save();
                }
                var impressions = lines.Take(count).Select(l => l.Substring(l.IndexOf('\t') + 1));
                var body = "{\"sdkKey\":\"" + Esc(_sdkKey) + "\",\"batchId\":\"" + Esc(batchId) + "\""
                    + ",\"source\":\"" + Esc(sources[0]) + "\""
                    + ",\"environment\":\"" + (_testAds ? "TEST" : "PRODUCTION") + "\""
                    + ",\"deviceId\":\"" + Esc(GetOrCreateDeviceId()) + "\""
                    + (_userId != null ? ",\"appUserId\":\"" + Esc(_userId) + "\"" : "")
                    + ",\"impressions\":[" + string.Join(",", impressions) + "]}";
                var ok = false;
                yield return Post(body, r => ok = r, "/ingest/ad-revenue");
                if (ok)
                {
                    SaveAdQueue(LoadAdQueue().Skip(count).ToList());
                    PlayerPrefs.DeleteKey(AdBatchKey);
                    PlayerPrefs.Save();
                    _flushWait = BaseFlushWait;
                }
                else
                {
                    _flushWait = Mathf.Min(_flushWait * 2f, MaxFlushWait);
                }
                done(ok);
            }

            /// Product analytics to /ingest/analytics, 50 per request. A malformed batch
            /// (400/413/422) is dropped — the same body would be refused for ever; any
            /// other failure keeps it and backs off.
            private IEnumerator FlushAnalytics()
            {
                while (true)
                {
                    var batch = AnalyticsEngine.NextBatch(_sdkKey, GetOrCreateDeviceId(), _userId, PlatformName());
                    if (batch == null) yield break;
                    long status = 0;
                    yield return PostStatus(batch.Body, r => status = r, TraqioAnalyticsRules.Path);
                    if (!AnalyticsEngine.Settle(batch, status))
                    {
                        _flushWait = Mathf.Min(_flushWait * 2f, MaxFlushWait);
                        yield break;
                    }
                    PlayerPrefs.Save();
                    if (TraqioAnalyticsRules.OutcomeOf(status) == TraqioAnalyticsOutcome.Refused)
                        Debug.LogWarning("[traqio] the server refused " + batch.Count + " analytics event(s) as malformed — dropped, not retried");
                    _flushWait = BaseFlushWait;
                }
            }

            /// Like Post, with the HTTP status (0 = no answer) — analytics tells a
            /// malformed batch from a failed one.
            private IEnumerator PostStatus(string json, Action<long> done, string path)
            {
                json = TraqioEnvironmentRules.WithFields(json, _detected);
                using var req = new UnityWebRequest(_endpoint + path, "POST");
                req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json));
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/json");
                req.timeout = 10;
                yield return req.SendWebRequest();
                done(req.result == UnityWebRequest.Result.Success || req.result == UnityWebRequest.Result.ProtocolError ? req.responseCode : 0);
            }

            private IEnumerator Post(string json, Action<bool> done, string path = "/ingest")
            {
                yield return PostForBody(json, body => done(body != null), path);
            }

            /// Like Post, for the calls whose ANSWER matters. Null on any failure.
            private IEnumerator PostForBody(string json, Action<string> done, string path)
            {
                json = TraqioEnvironmentRules.WithFields(json, _detected);
                using var req = new UnityWebRequest(_endpoint + path, "POST");
                req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json));
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/json");
                req.timeout = 10;
                yield return req.SendWebRequest();
                done(req.result == UnityWebRequest.Result.Success ? req.downloadHandler.text ?? "" : null);
            }

            // ── deep links ──

            // Universal links (iOS) and App Links (Android) both arrive through
            // Application: absoluteURL on a cold start, deepLinkActivated after.
            private void WireDeepLinks()
            {
                Application.deepLinkActivated += url => HandleUrl(url);
                if (!string.IsNullOrEmpty(Application.absoluteURL)) HandleUrl(Application.absoluteURL);
            }

            public IEnumerator ResolveOpen(string url, Action<TraqioDeepLink> done)
            {
                var body = "{\"sdkKey\":\"" + Esc(_sdkKey) + "\",\"url\":\"" + Esc(url) + "\"}";
                string answer = null;
                yield return PostForBody(body, r => answer = r, "/deeplink/open");
                var link = answer == null ? null : ToDeepLink(answer, false, url);
                if (link != null) EmitDeepLink(link);
                done?.Invoke(link);
            }

            /// Asks /deeplink/deferred once per install. A settled answer — link or no
            /// link — is persisted; a failed request is not, so the next launch retries
            /// (the pending flag keeps it counted as fresh).
            private IEnumerator ResolveDeferredOnce(bool freshInstall, string referrer, bool referrerRead)
            {
                var cached = PlayerPrefs.GetString(DeferredKey, "");
                if (cached.Length > 0)
                {
                    SettleDeferred(cached == "null" ? null : ToDeepLink(cached, true, null));
                    yield break;
                }
                if (!freshInstall && PlayerPrefs.GetInt(DeferredPendingKey, 0) == 0)
                {
                    SettleDeferred(null);
                    yield break;
                }

                var platform = PlatformName();
#if UNITY_ANDROID && !UNITY_EDITOR
                // A retry launch: the install already went out, so the referrer was not read.
                if (!referrerRead) yield return ReadReferrer(r => referrer = r);
#endif
                PlayerPrefs.SetInt(DeferredPendingKey, 1);
                PlayerPrefs.Save();

                var sb = new StringBuilder();
                sb.Append("{\"sdkKey\":\"").Append(Esc(_sdkKey)).Append("\",\"platform\":\"").Append(platform).Append('"');
                if (platform == "android" && referrer != null) sb.Append(",\"installReferrer\":\"").Append(Esc(referrer)).Append('"');
                sb.Append('}');
                string answer = null;
                yield return PostForBody(sb.ToString(), r => answer = r, "/deeplink/deferred");
                if (answer == null)
                {
                    // Unreachable — the pending flag makes the next launch retry.
                    SettleDeferred(null);
                    yield break;
                }
                var link = ToDeepLink(answer, true, null);
                PlayerPrefs.SetString(DeferredKey, Serialize(link));
                PlayerPrefs.Save();
                SettleDeferred(link);
                if (link != null) EmitDeepLink(link);
            }

#if UNITY_ANDROID && !UNITY_EDITOR
            private IEnumerator ReadReferrer(Action<string> done)
            {
                _referrerReady = false;
                _referrer = null;
                RequestReferrer();
                float t = 0f;
                while (!_referrerReady && t < 5f) { t += Time.deltaTime; yield return null; }
                done(_referrer);
            }

            /// Meta's own Install Referrer, once on first launch as Meta asks
            /// (https://developers.facebook.com/docs/app-ads/meta-install-referrer).
            /// Three content-provider queries on a worker thread; waited for 3 s at most.
            private IEnumerator ReadMetaReferrers(Action<string> done)
            {
                _metaReady = false;
                _metaField = "";
                var appId = _metaAppId;
                new System.Threading.Thread(() =>
                {
                    try { _metaField = TraqioMetaReferrerRules.InstallField(TraqioMetaReferrerReader.Read(appId)); }
                    catch { /* no Meta attribution */ }
                    finally { _metaReady = true; }
                }) { IsBackground = true }.Start();
                float t = 0f;
                while (!_metaReady && t < 3f) { t += Time.deltaTime; yield return null; }
                done(_metaReady ? _metaField : "");
            }
#endif

            private string PlatformName()
            {
#if UNITY_IOS
                return "ios";
#else
                return "android";
#endif
            }
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        private static void RequestReferrer()
        {
            try
            {
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                var clientClass = new AndroidJavaClass("com.android.installreferrer.api.InstallReferrerClient");
                var builder = clientClass.CallStatic<AndroidJavaObject>("newBuilder", activity);
                var client = builder.Call<AndroidJavaObject>("build");
                client.Call("startConnection", new ReferrerListener(client));
            }
            catch
            {
                _referrerReady = true;
            }
        }

        private class ReferrerListener : AndroidJavaProxy
        {
            private readonly AndroidJavaObject _client;

            public ReferrerListener(AndroidJavaObject client)
                : base("com.android.installreferrer.api.InstallReferrerStateListener")
            {
                _client = client;
            }

            private void onInstallReferrerSetupFinished(int responseCode)
            {
                try
                {
                    if (responseCode == 0)
                    {
                        var details = _client.Call<AndroidJavaObject>("getInstallReferrer");
                        _referrer = details.Call<string>("getInstallReferrer");
                    }
                }
                catch { /* unavailable */ }
                finally { try { _client.Call("endConnection"); } catch { } _referrerReady = true; }
            }

            private void onInstallReferrerServiceDisconnected() => _referrerReady = true;
        }
#endif
    }
}
