#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

// Error and crash capture on a Unity game (HQ cmxs8rtu, after cmxs7iy8 on React Native,
// iOS and Android) — both OPT-IN, default off:
//
// - `captureErrors`: the C# exceptions Unity reports — an unhandled one in a MonoBehaviour,
//   a coroutine or a thread, and any `Debug.LogException` — read from
//   `Application.logMessageReceivedThreaded` (LogType.Exception). A subscriber is ADDED:
//   Unity's own log, the console and every other listener still get it, nothing is swallowed.
// - `captureCrashes`: native crashes of the player — iOS fatal signals + uncaught
//   NSException (Plugins/iOS/TraqioCrash.m), Android uncaught Java/Kotlin exceptions
//   (Plugins/Android/TraqioCrashReporter.java). The plugin writes a minimal report to disk
//   at crash time; the next launch reads it back here and sends it as `$error` with
//   `kind: "native_crash"`.
//
// Both become the SAME `$error` @traqio/core sends (packages/sdk-core/src/errors.ts):
// `{ message, stack?, kind, platform?, appVersion?, appBuild? }`, plus `fatal`,
// `crashType` and `osVersion` for a crash. Privacy, as on the native SDKs: the message is
// the exception's TYPE and the method it was thrown from — never the exception's own
// message, which can carry player data (a key, an e-mail, a server answer).
//
// Plain C# — no UnityEngine — so the plain-dotnet tests in Tests~ run every rule.
namespace Traqio
{
    /// <summary>Where an error happened — stamped on every error event.</summary>
    public sealed class TraqioErrorContext
    {
        public string? Platform { get; }
        public string? AppVersion { get; }
        public string? AppBuild { get; }

        public TraqioErrorContext(string? platform, string? appVersion, string? appBuild)
        {
            Platform = platform == "ios" || platform == "android" ? platform : null;
            AppVersion = appVersion;
            AppBuild = appBuild;
        }
    }

    /// <summary>A crash read back from disk: its `$error` properties and the crash's own instant (epoch ms), if known.</summary>
    public sealed class TraqioNativeCrash
    {
        public Dictionary<string, object?> Props { get; }
        public long? Ts { get; }

        public TraqioNativeCrash(Dictionary<string, object?> props, long? ts)
        {
            Props = props;
            Ts = ts;
        }
    }

    public static class TraqioErrorRules
    {
        /// <summary>Cut like the web snippet: a message at 300, a stack at 1500 characters.</summary>
        public const int MaxMessage = 300;
        public const int MaxStack = 1500;
        /// <summary>Distinct errors one launch reports at most — an Update() throwing every frame is one bug, not 60 events a second.</summary>
        public const int MaxErrorsPerLaunch = 20;
        /// <summary>The report the native plugins write, in their own directory.</summary>
        public const string CrashFileName = "traqio-crash.report";

        // A .NET type name: `NullReferenceException`, `System.Collections.Generic.KeyNotFoundException`,
        // `MyGame.Errors+SaveFailed`, `Foo`1`.
        private static readonly Regex TypeName = new Regex(@"^[A-Za-z_][A-Za-z0-9_.`+]*$");

        /// <summary>
        /// The exception's type from Unity's log line (`condition`), which reads
        /// `NullReferenceException: Object reference not set…`. Only what precedes the first
        /// `": "` is kept, and only when it is a type name; else `Exception`.
        /// </summary>
        public static string ExceptionName(string? condition)
        {
            var head = (condition ?? "").Trim();
            var cut = head.IndexOf(": ", StringComparison.Ordinal);
            if (cut >= 0) head = head.Substring(0, cut);
            else if (head.EndsWith(":", StringComparison.Ordinal)) head = head.Substring(0, head.Length - 1);
            head = head.Trim();
            return head.Length > 0 && head.Length <= 200 && TypeName.IsMatch(head) ? head : "Exception";
        }

        /// <summary>
        /// The method the exception was thrown from: the first frame of Unity's stack —
        /// `PlayerController.Update () (at Assets/Scripts/PlayerController.cs:42)` in the Editor,
        /// `PlayerController.Update () [0x00000] in &lt;hash&gt;:0` in a player,
        /// `UnityEngine.Debug:LogException(Exception)` for a log stack — without arguments,
        /// file or line (they move with every build). Null when there is none.
        /// </summary>
        public static string? TopFrame(string? stackTrace)
        {
            foreach (var raw in (stackTrace ?? "").Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("Rethrow as ", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal)) continue;
                if (line.StartsWith("at ", StringComparison.Ordinal)) line = line.Substring(3).Trim();
                var paren = line.IndexOf('(');
                if (paren >= 0) line = line.Substring(0, paren);
                line = line.Trim().Replace(':', '.');
                if (line.Length == 0) continue;
                return line.Length > 200 ? line.Substring(0, 200) : line;
            }
            return null;
        }

        /// <summary>
        /// Unity's stack, kept for the console's « stack head ». Frames only: a
        /// `Rethrow as Outer: message` line keeps `Rethrow as Outer` — the outer exception's
        /// message stays on the device, like every other one. Cut at 1500.
        /// </summary>
        public static string? CleanStack(string? stackTrace)
        {
            var lines = new List<string>();
            foreach (var raw in (stackTrace ?? "").Replace("\r", "").Split('\n'))
            {
                var line = raw.TrimEnd();
                if (line.Trim().Length == 0) continue;
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith("Rethrow as ", StringComparison.Ordinal))
                    line = "Rethrow as " + ExceptionName(trimmed.Substring("Rethrow as ".Length));
                lines.Add(line);
            }
            if (lines.Count == 0) return null;
            var stack = string.Join("\n", lines);
            return stack.Length > MaxStack ? stack.Substring(0, MaxStack) : stack;
        }

        /// <summary>The message a C# exception is grouped under: `NullReferenceException at PlayerController.Update`.</summary>
        public static string ScriptErrorMessage(string? condition, string? stackTrace)
        {
            var name = ExceptionName(condition);
            var top = TopFrame(stackTrace);
            var message = top != null ? name + " at " + top : name;
            return message.Length > MaxMessage ? message.Substring(0, MaxMessage) : message;
        }

        /// <summary>
        /// One C# exception Unity logged, as `$error` properties — `kind: "js_error"`, the
        /// kind every script error has (the console tells it from a native crash). Never the
        /// exception's message. Not `fatal`: Unity logs it and the game goes on.
        /// </summary>
        public static Dictionary<string, object?> ScriptErrorProps(string? condition, string? stackTrace, TraqioErrorContext ctx)
        {
            var props = new Dictionary<string, object?> { ["message"] = ScriptErrorMessage(condition, stackTrace) };
            var stack = CleanStack(stackTrace);
            if (stack != null) props["stack"] = stack;
            props["kind"] = "js_error";
            Where(props, ctx.Platform, ctx.AppVersion, ctx.AppBuild);
            return props;
        }

        /// <summary>
        /// The `key=value` lines every crash report starts with, after the crash's own
        /// lines: where it happened. The native plugin appends `osVersion` (and on iOS
        /// the image the frames are relative to). Newlines are never part of a value.
        /// </summary>
        public static string CrashHeader(string platform, string? appVersion, string? appBuild)
        {
            static string Clean(string v)
            {
                var s = v.Replace('\n', ' ').Replace('\r', ' ');
                return s.Length > 128 ? s.Substring(0, 128) : s;
            }
            var lines = new List<string> { "platform=" + Clean(platform) };
            if (!string.IsNullOrEmpty(appVersion)) lines.Add("appVersion=" + Clean(appVersion!));
            if (!string.IsNullOrEmpty(appBuild)) lines.Add("appBuild=" + Clean(appBuild!));
            return string.Join("\n", lines) + "\n";
        }

        /// <summary>
        /// A crash report read back (the native SDKs' format): `type`, `name`, `ts`,
        /// the header's keys, and `stack` — the `image` line first, then one `frame` per
        /// line. Null when it has no name.
        /// </summary>
        public static Dictionary<string, object>? ParseCrashReport(string? text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var report = new Dictionary<string, object>();
            var frames = new List<string>();
            string? image = null;
            foreach (var line in text!.Split('\n'))
            {
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line.Substring(0, eq);
                var value = line.Substring(eq + 1).TrimEnd('\r');
                switch (key)
                {
                    case "frame": frames.Add(value); break;
                    case "image": image = value; break;
                    case "ts":
                        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms)) report["ts"] = ms;
                        break;
                    case "type": case "name": case "platform": case "appVersion": case "appBuild": case "osVersion":
                        report[key] = value;
                        break;
                }
            }
            if (!(report.TryGetValue("name", out var n) && n is string name && name.Trim().Length > 0)) return null;
            var stack = (image != null ? new[] { "image " + image } : Array.Empty<string>()).Concat(frames).ToList();
            if (stack.Count > 0) report["stack"] = string.Join("\n", stack);
            return report;
        }

        /// <summary>
        /// A crash report → its `$error` (errors.ts `nativeCrashProps`): `message` = the
        /// crash's NAME only (cut at the first `": "`), `stack`, `fatal`, `kind: "native_crash"`,
        /// `crashType`, `platform`, `appVersion`, `appBuild`, `osVersion`. Null when malformed.
        /// </summary>
        public static TraqioNativeCrash? NativeCrash(IDictionary<string, object>? report)
        {
            if (report == null) return null;
            string? Text(string key, int max)
            {
                if (!report.TryGetValue(key, out var v) || !(v is string s)) return null;
                s = s.Trim();
                if (s.Length == 0) return null;
                return s.Length > max ? s.Substring(0, max) : s;
            }
            var raw = Text("name", 1000);
            if (raw == null) return null;
            var cut = raw.IndexOf(": ", StringComparison.Ordinal);
            var name = (cut >= 0 ? raw.Substring(0, cut) : raw).Trim();
            if (name.Length == 0) return null;
            if (name.Length > MaxMessage) name = name.Substring(0, MaxMessage);
            var props = new Dictionary<string, object?> { ["message"] = name };
            var stack = Text("stack", MaxStack);
            if (stack != null) props["stack"] = stack;
            props["fatal"] = true;
            props["kind"] = "native_crash";
            var type = Text("type", 16);
            if (type == "signal" || type == "exception") props["crashType"] = type;
            Where(props, Text("platform", 16), Text("appVersion", 64), Text("appBuild", 64));
            var os = Text("osVersion", 64);
            if (os != null) props["osVersion"] = os;
            long? ts = null;
            if (report.TryGetValue("ts", out var t) && t is double d && d > 0 && !double.IsInfinity(d)) ts = (long)d;
            return new TraqioNativeCrash(props, ts);
        }

        private static void Where(Dictionary<string, object?> props, string? platform, string? appVersion, string? appBuild)
        {
            if (platform == "ios" || platform == "android") props["platform"] = platform;
            if (!string.IsNullOrEmpty(appVersion)) props["appVersion"] = appVersion!.Length > 64 ? appVersion.Substring(0, 64) : appVersion;
            if (!string.IsNullOrEmpty(appBuild)) props["appBuild"] = appBuild!.Length > 64 ? appBuild.Substring(0, 64) : appBuild;
        }
    }

    /// <summary>
    /// One launch's capture of C# exceptions: called from Unity's log callback on ANY thread.
    /// The same error (message + stack) is reported once; at most
    /// <see cref="TraqioErrorRules.MaxErrorsPerLaunch"/> distinct ones; an error raised while
    /// reporting never loops back in; nothing here ever throws into the game.
    /// </summary>
    public sealed class TraqioErrorCapture
    {
        private readonly Func<TraqioErrorContext> _ctx;
        private readonly Action<Dictionary<string, object?>> _sink;
        private readonly int _max;
        private readonly object _lock = new object();
        private readonly HashSet<string> _seen = new HashSet<string>(StringComparer.Ordinal);
        [ThreadStatic] private static bool _reporting;

        public TraqioErrorCapture(Func<TraqioErrorContext> ctx, Action<Dictionary<string, object?>> sink, int max = TraqioErrorRules.MaxErrorsPerLaunch)
        {
            _ctx = ctx;
            _sink = sink;
            _max = max;
        }

        /// <summary>How many distinct errors this launch reported.</summary>
        public int Reported
        {
            get { lock (_lock) return _seen.Count; }
        }

        /// <summary>One log line; only exceptions count. True when it was reported.</summary>
        public bool Offer(string? condition, string? stackTrace, bool isException)
        {
            if (!isException || _reporting) return false;
            _reporting = true;
            try
            {
                var props = TraqioErrorRules.ScriptErrorProps(condition, stackTrace, _ctx());
                var key = props["message"] + "\n" + (props.TryGetValue("stack", out var s) ? s : "");
                lock (_lock)
                {
                    if (_seen.Count >= _max || !_seen.Add(key)) return false;
                }
                _sink(props);
                return true;
            }
            catch
            {
                // The capture must never be the game's error.
                return false;
            }
            finally
            {
                _reporting = false;
            }
        }
    }
}
