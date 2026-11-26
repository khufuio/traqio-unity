using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

// Ad revenue (HQ cmwfo9pd). Plain C# — no UnityEngine — so Tests~ runs it on dotnet.
//
// Neither ad plugin is referenced: an asmdef reference would break every game that
// does not ship it (and GoogleMobileAds is often imported as a .unitypackage, which
// version defines cannot see). Both are found by type name at run time.
namespace Traqio
{
    /// <summary>Which ad SDKs <c>TraqioSdk.Init</c> listens to. Turn one on and call
    /// nothing else by hand for that SDK: <c>TrackAdRevenue</c> (AdMob) and
    /// <c>TrackMaxAdRevenue</c> (MAX) are then ignored, with one warning in the log,
    /// so an impression can never count twice (HQ cmwfq3ij).</summary>
    public sealed class TraqioAdRevenue
    {
        /// <summary>Google Mobile Ads: <c>OnAdPaid</c> exists per ad and nowhere
        /// app-wide, so each ad takes ONE line — <c>TraqioSdk.WatchAdMob(ad)</c> — and
        /// that line IS the capture.</summary>
        public bool AdMob;

        /// <summary>AppLovin MAX: AUTOMATIC. <c>MaxSdkCallbacks.*.OnAdRevenuePaidEvent</c>
        /// are static, app-wide events — Traqio subscribes to every format at
        /// <c>Init</c>, beside the game's own handlers.</summary>
        public bool AppLovinMax;

        public TraqioAdRevenue(bool adMob = false, bool appLovinMax = false)
        {
            AdMob = adMob;
            AppLovinMax = appLovinMax;
        }
    }

    /// <summary>Keeps the reflection targets alive through Unity's managed code
    /// stripping — the linker honours any attribute with this name.</summary>
    [AttributeUsage(AttributeTargets.All)]
    internal sealed class PreserveAttribute : Attribute
    {
    }

    /// <summary>The rule against double counting (HQ cmwfq3ij), the same as
    /// @traqio/core's <c>AdRevenueGate</c>: once <c>adRevenue</c> captures a network, a
    /// manual call for it is ignored with one warning. Ignoring rather than
    /// deduplicating per impression: neither <c>AdValue</c> nor MAX's <c>AdInfo</c>
    /// carries an impression id, and a key made of amount + ad unit + time would merge
    /// two real banners paying the same in the same second — a silent undercount.</summary>
    public sealed class TraqioAdRevenueGate
    {
        public const string AdMob = "admob";
        public const string AppLovinMax = "applovinMax";

        private readonly object _lock = new object();
        private readonly HashSet<string> _captured = new HashSet<string>();
        private readonly HashSet<string> _warned = new HashSet<string>();
        private readonly Action<string> _warn;

        public TraqioAdRevenueGate(Action<string> warn)
        {
            _warn = warn;
        }

        /// <summary>The capture of <paramref name="network"/> is live: its manual calls
        /// are refused from now on.</summary>
        public void Arm(string network)
        {
            lock (_lock) _captured.Add(network);
        }

        public bool Captures(string network)
        {
            lock (_lock) return _captured.Contains(network);
        }

        /// <summary>A public manual tracker: allowed only for a network nothing captures.</summary>
        public bool AllowsManual(string network, string call)
        {
            bool firstWarning;
            lock (_lock)
            {
                if (!_captured.Contains(network)) return true;
                firstWarning = _warned.Add(network);
            }
            if (firstWarning)
            {
                try
                {
                    _warn("[traqio] adRevenue." + network + " is on: manual " + call + "() ignored — Traqio already captures this network, remove the call.");
                }
                catch
                {
                    // A logger that throws is not ours to crash on.
                }
            }
            return false;
        }
    }

    /// <summary>The pure half: mapping, JSON and batching rules (same as @traqio/core),
    /// plus the reflective readers of the two ad plugins.</summary>
    public static class TraqioAdRules
    {
        public const string SourceAdMob = "admob";
        public const string SourceMax = "applovin_max";
        /// <summary>How an impression reached the queue — read by the server's dedup net.</summary>
        public const string OriginAuto = "auto";
        public const string OriginManual = "manual";
        public const int MaxAdBatch = 100;
        public const int MaxAdQueue = 1000;

        private static readonly string[] Precisions = { "unknown", "estimated", "publisher_provided", "precise" };

        /// <summary>AdValue.PrecisionType (Unknown = 0 … Precise = 3) → the server's name.</summary>
        public static string PrecisionOf(int index) => index >= 0 && index < Precisions.Length ? Precisions[index] : "unknown";

        private static readonly Dictionary<string, string> MaxPrecisions = new Dictionary<string, string>
        {
            { "exact", "precise" }, { "publisher_defined", "publisher_provided" }, { "estimated", "estimated" },
        };

        private static readonly Dictionary<string, string> MaxFormats = new Dictionary<string, string>
        {
            { "BANNER", "banner" }, { "LEADER", "banner" }, { "LEADERBOARD", "banner" }, { "MREC", "banner" },
            { "INTER", "interstitial" }, { "INTERSTITIAL", "interstitial" }, { "REWARDED", "rewarded" },
            { "REWARDED_INTER", "rewarded_interstitial" }, { "NATIVE", "native" }, { "APPOPEN", "app_open" }, { "APP_OPEN", "app_open" },
        };

        public static string MaxFormat(string label) =>
            label != null && MaxFormats.TryGetValue(label.ToUpperInvariant(), out var f) ? f : null;

        /// <summary>GoogleMobileAds.Api class name → the server's format.</summary>
        private static readonly Dictionary<string, string> AdMobFormats = new Dictionary<string, string>
        {
            { "BannerView", "banner" }, { "AdManagerBannerView", "banner" }, { "InterstitialAd", "interstitial" },
            { "AdManagerInterstitialAd", "interstitial" }, { "RewardedAd", "rewarded" },
            { "RewardedInterstitialAd", "rewarded_interstitial" }, { "AppOpenAd", "app_open" }, { "NativeOverlayAd", "native" },
        };

        public static string AdMobFormat(object ad) =>
            ad != null && AdMobFormats.TryGetValue(ad.GetType().Name, out var f) ? f : null;

        private static string Esc(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");

        /// <summary>One impression as the server's JSON (apps/api/src/admob/dto.ts), or
        /// null when it is not billable.</summary>
        public static string ImpressionJson(long valueMicros, string currency, string precision, string adUnitId,
            string adFormat, string adSourceName, long ts, string impressionId, string origin = null)
        {
            if (valueMicros < 0 || string.IsNullOrEmpty(currency)) return null;
            var sb = new StringBuilder();
            sb.Append("{\"impressionId\":\"").Append(Esc(impressionId)).Append('"');
            sb.Append(",\"valueMicros\":").Append(valueMicros.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"currency\":\"").Append(Esc(currency)).Append('"');
            sb.Append(",\"precision\":\"").Append(Esc(precision ?? "unknown")).Append('"');
            if (!string.IsNullOrEmpty(adUnitId)) sb.Append(",\"adUnitId\":\"").Append(Esc(adUnitId)).Append('"');
            if (!string.IsNullOrEmpty(adFormat)) sb.Append(",\"adFormat\":\"").Append(Esc(adFormat)).Append('"');
            if (!string.IsNullOrEmpty(adSourceName)) sb.Append(",\"adSourceName\":\"").Append(Esc(adSourceName)).Append('"');
            if (!string.IsNullOrEmpty(origin)) sb.Append(",\"origin\":\"").Append(Esc(origin)).Append('"');
            sb.Append(",\"ts\":").Append(ts.ToString(CultureInfo.InvariantCulture)).Append('}');
            return sb.ToString();
        }

        /// <summary>MAX reports USD; -1 means "no value" and is skipped, never a zero.
        /// Rounded to the micro, never earlier: a banner is worth ~0.00002 USD.</summary>
        public static string MaxImpressionJson(double revenue, string revenuePrecision, string adUnitId, string format,
            string networkName, long ts, string impressionId, string origin = null)
        {
            if (double.IsNaN(revenue) || double.IsInfinity(revenue) || revenue < 0) return null;
            MaxPrecisions.TryGetValue(revenuePrecision ?? "", out var precision);
            return ImpressionJson((long)Math.Round(revenue * 1_000_000), "USD", precision ?? "unknown", adUnitId,
                MaxFormat(format), networkName, ts, impressionId, origin);
        }

        /// <summary>How many queued impressions go in the next batch: the run of the
        /// head's source (the server files a batch under ONE source), capped.</summary>
        public static int NextBatchSize(IList<string> sources, int max = MaxAdBatch)
        {
            var n = 0;
            while (n < sources.Count && n < max && sources[n] == sources[0]) n++;
            return n;
        }

        // ── reflection ──────────────────────────────────────

        /// <summary>A property, field or parameterless getter method, or null.</summary>
        internal static object Read(object target, params string[] names)
        {
            if (target == null) return null;
            var t = target.GetType();
            foreach (var name in names)
            {
                try
                {
                    var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                    if (p != null) return p.GetValue(target, null);
                    var f = t.GetField(name, BindingFlags.Public | BindingFlags.Instance);
                    if (f != null) return f.GetValue(target);
                    var m = t.GetMethod(name, BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                    if (m != null) return m.Invoke(target, null);
                }
                catch
                {
                    // a member that throws is a member we do not have
                }
            }
            return null;
        }

        internal static Type FindType(string fullName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    var t = asm.GetType(fullName, false);
                    if (t != null) return t;
                }
                catch
                {
                    // dynamic / unloadable assembly
                }
            }
            return null;
        }

        /// <summary>The five formats whose static <c>OnAdRevenuePaidEvent</c> the MAX
        /// Unity plugin declares (MaxSdkCallbacks.cs, 8.x).</summary>
        public static readonly string[] MaxCallbackClasses = { "Banner", "MRec", "Interstitial", "Rewarded", "AppOpen" };

        /// <summary>Subscribes <paramref name="report"/> to every MAX format's revenue
        /// event. Returns how many it subscribed to: 0 = no MAX plugin in this game.</summary>
        public static int SubscribeMax(Action<string> report, Func<string> newId, Func<long> now)
        {
            var callbacks = FindType("MaxSdkCallbacks");
            if (callbacks == null) return 0;
            var count = 0;
            foreach (var name in MaxCallbackClasses)
            {
                try
                {
                    var nested = callbacks.GetNestedType(name, BindingFlags.Public | BindingFlags.Static);
                    var ev = nested?.GetEvent("OnAdRevenuePaidEvent", BindingFlags.Public | BindingFlags.Static);
                    var args = ev?.EventHandlerType.GetGenericArguments();
                    if (args == null || args.Length != 2 || args[0] != typeof(string)) continue;
                    var sink = new MaxSink(report, newId, now);
                    var method = typeof(MaxSink).GetMethod(nameof(MaxSink.OnRevenuePaid)).MakeGenericMethod(args[1]);
                    ev.AddEventHandler(null, Delegate.CreateDelegate(ev.EventHandlerType, sink, method));
                    count++;
                }
                catch
                {
                    // a format this plugin version does not declare
                }
            }
            return count;
        }

        // The ads already watched: OnAdPaid is a multicast event, so a second
        // WatchAdMob on the same ad would otherwise report each impression twice.
        private static readonly ConditionalWeakTable<object, object> Watched = new ConditionalWeakTable<object, object>();

        /// <summary>Subscribes to one GoogleMobileAds ad's <c>OnAdPaid</c>
        /// (<c>Action&lt;AdValue&gt;</c>), once per ad. False when the object has no such event.</summary>
        public static bool WatchAdMob(object ad, Action<string> report, Func<string> newId, Func<long> now)
        {
            if (ad == null) return false;
            if (Watched.TryGetValue(ad, out _)) return true;
            try
            {
                var ev = ad.GetType().GetEvent("OnAdPaid", BindingFlags.Public | BindingFlags.Instance);
                var args = ev?.EventHandlerType.GetGenericArguments();
                if (args == null || args.Length != 1) return false;
                var sink = new AdMobSink(ad, report, newId, now);
                var method = typeof(AdMobSink).GetMethod(nameof(AdMobSink.OnPaid)).MakeGenericMethod(args[0]);
                ev.AddEventHandler(ad, Delegate.CreateDelegate(ev.EventHandlerType, sink, method));
                Watched.Add(ad, sink);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>A GoogleMobileAds <c>AdValue</c> (<c>long Value</c> micros,
        /// <c>CurrencyCode</c>, <c>Precision</c>) seen on <paramref name="ad"/>.</summary>
        public static string AdMobImpressionJson(object ad, object adValue, string impressionId, long ts)
        {
            var value = Read(adValue, "Value");
            if (value == null) return null;
            long micros;
            try
            {
                micros = Convert.ToInt64(value, CultureInfo.InvariantCulture);
            }
            catch
            {
                return null;
            }
            var precision = Read(adValue, "Precision");
            var precisionIndex = precision == null ? 0 : Convert.ToInt32(precision, CultureInfo.InvariantCulture);
            var source = Read(Read(Read(ad, "GetResponseInfo"), "GetLoadedAdapterResponseInfo"), "AdSourceName") as string;
            return ImpressionJson(micros, Read(adValue, "CurrencyCode") as string, PrecisionOf(precisionIndex),
                Read(ad, "GetAdUnitID") as string, AdMobFormat(ad), source, ts, impressionId, OriginAuto);
        }

        /// <summary>A MAX <c>MaxSdkBase.AdInfo</c> as the server's JSON.</summary>
        public static string MaxAdInfoJson(string adUnitId, object adInfo, string impressionId, long ts)
        {
            var revenue = Read(adInfo, "Revenue");
            if (revenue == null) return null;
            return MaxImpressionJson(Convert.ToDouble(revenue, CultureInfo.InvariantCulture), Read(adInfo, "RevenuePrecision") as string,
                adUnitId ?? Read(adInfo, "AdUnitIdentifier") as string, Read(adInfo, "AdFormat") as string,
                Read(adInfo, "NetworkName") as string, ts, impressionId, OriginAuto);
        }

        /// <summary>Never called. IL2CPP compiles ahead of time: a generic method only
        /// closed by MakeGenericMethod at run time needs a reference-type instantiation
        /// to exist in the build, and this one makes the shared code that AdInfo and
        /// AdValue (both classes) run on.</summary>
        [Preserve]
        internal static void AotHint()
        {
            new MaxSink(_ => { }, () => "", () => 0).OnRevenuePaid<object>("", null);
            new AdMobSink(null, _ => { }, () => "", () => 0).OnPaid<object>(null);
        }

        [Preserve]
        private sealed class MaxSink
        {
            private readonly Action<string> _report;
            private readonly Func<string> _newId;
            private readonly Func<long> _now;

            public MaxSink(Action<string> report, Func<string> newId, Func<long> now)
            {
                _report = report;
                _newId = newId;
                _now = now;
            }

            [Preserve]
            public void OnRevenuePaid<TInfo>(string adUnitId, TInfo info)
            {
                try
                {
                    var json = MaxAdInfoJson(adUnitId, info, _newId(), _now());
                    if (json != null) _report(json);
                }
                catch
                {
                    // Measurement is never worth a crash in the game's ad callback.
                }
            }
        }

        [Preserve]
        private sealed class AdMobSink
        {
            private readonly WeakReference _ad;
            private readonly Action<string> _report;
            private readonly Func<string> _newId;
            private readonly Func<long> _now;

            public AdMobSink(object ad, Action<string> report, Func<string> newId, Func<long> now)
            {
                _ad = new WeakReference(ad);
                _report = report;
                _newId = newId;
                _now = now;
            }

            [Preserve]
            public void OnPaid<TValue>(TValue value)
            {
                try
                {
                    var json = AdMobImpressionJson(_ad.Target, value, _newId(), _now());
                    if (json != null) _report(json);
                }
                catch
                {
                    // Measurement is never worth a crash in the game's ad callback.
                }
            }
        }
    }
}
