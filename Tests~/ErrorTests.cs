using Traqio;

// Error and crash capture (HQ cmxs8rtu): the rules of Runtime/TraqioErrors.cs and the
// `$error` the analytics engine queues, at parity with @traqio/core
// (packages/sdk-core/src/errors.test.ts) and the native SDKs' crash reports.
public static class ErrorTests
{
    private sealed class Store
    {
        public readonly Dictionary<string, string> Values = new();
        public string? Get(string k) => Values.TryGetValue(k, out var v) ? v : null;
        public void Set(string k, string v) => Values[k] = v;
    }

    private static int _ids;

    private static TraqioAnalyticsEngine Engine(Store store, Func<long> now) =>
        new TraqioAnalyticsEngine(store.Get, store.Set, now, () => "e" + (++_ids));

    // What Unity hands Application.logMessageReceivedThreaded for an unhandled exception.
    private const string EditorStack =
        "PlayerController.Update () (at Assets/Scripts/PlayerController.cs:42)\n";
    private const string PlayerStack =
        "Shop+<Buy>d__4.MoveNext () [0x00012] in <8f3c2a1b4d5e6f70a1b2c3d4e5f60718>:0 \n" +
        "UnityEngine.SetupCoroutine.InvokeMoveNext (System.Collections.IEnumerator enumerator, System.IntPtr returnValueAddress) [0x00020] in <a1b2>:0 \n";
    private const string RethrowStack =
        "SaveSystem.Read () (at Assets/Save.cs:10)\n" +
        "Rethrow as SaveFailedException: could not read save of player jane@example.com\n" +
        "SaveSystem.Load () (at Assets/Save.cs:20)\n";

    // A report as Plugins/Android/TraqioCrashReporter.java writes it.
    private const string AndroidReport =
        "type=exception\n" +
        "name=java.lang.IllegalStateException at com.ads.Sdk.show\n" +
        "ts=1765000000000\n" +
        "platform=android\nappVersion=1.4.0\nappBuild=140\nosVersion=16\n" +
        "frame=at com.ads.Sdk.show(Sdk.java:12)\n" +
        "frame=at android.os.Handler.dispatchMessage(Handler.java:99)\n" +
        "frame=Caused by: java.io.IOException\n";

    // A report as Plugins/iOS/TraqioCrash.m writes it on a fatal signal.
    private const string IosSignalReport =
        "type=signal\nname=SIGSEGV\nts=1765000000123\n" +
        "platform=ios\nappVersion=1.4.0\nappBuild=77\nosVersion=18.2.0\nimage=UnityFramework 0x0000000104000000\n" +
        "frame=0x0000000104012f2c\nframe=0x0000000104013000\n";

    public static void Run(Action<string, bool> check)
    {
        // ── the C# exception's name and frame ──
        check("errors: the type is what precedes the first \": \"",
            TraqioErrorRules.ExceptionName("NullReferenceException: Object reference not set to an instance of an object") == "NullReferenceException"
            && TraqioErrorRules.ExceptionName("System.Collections.Generic.KeyNotFoundException: The given key 'jane@example.com' was not present")
                == "System.Collections.Generic.KeyNotFoundException"
            && TraqioErrorRules.ExceptionName("MyGame.Errors+SaveFailed:") == "MyGame.Errors+SaveFailed"
            && TraqioErrorRules.ExceptionName("InvalidOperationException") == "InvalidOperationException");
        check("errors: a log line that is not a type name never leaks: `Exception`",
            TraqioErrorRules.ExceptionName("the player jane@example.com has no save") == "Exception"
            && TraqioErrorRules.ExceptionName(null) == "Exception" && TraqioErrorRules.ExceptionName("  ") == "Exception");
        check("errors: the top frame of an Editor, a player and a log stack",
            TraqioErrorRules.TopFrame(EditorStack) == "PlayerController.Update"
            && TraqioErrorRules.TopFrame(PlayerStack) == "Shop+<Buy>d__4.MoveNext"
            && TraqioErrorRules.TopFrame("UnityEngine.Debug:LogException(Exception)\nGame:Start()\n") == "UnityEngine.Debug.LogException"
            && TraqioErrorRules.TopFrame("") == null && TraqioErrorRules.TopFrame(null) == null);
        check("errors: the message is the type at the method, never the exception's message",
            TraqioErrorRules.ScriptErrorMessage("KeyNotFoundException: The given key 'jane@example.com' was not present", EditorStack)
                == "KeyNotFoundException at PlayerController.Update"
            && TraqioErrorRules.ScriptErrorMessage("NullReferenceException", "") == "NullReferenceException");
        var rethrow = TraqioErrorRules.CleanStack(RethrowStack)!;
        check("errors: a `Rethrow as` line keeps the outer type, not its message",
            rethrow.Contains("Rethrow as SaveFailedException\n") && !rethrow.Contains("jane@example.com") && rethrow.Contains("SaveSystem.Load ()"));
        check("errors: the stack is cut at 1500", TraqioErrorRules.CleanStack(string.Concat(Enumerable.Repeat("Frame.Method () (at A.cs:1)\n", 200)))!.Length == 1500);

        // ── the $error of a C# exception: the web snippet's shape + kind / platform / app ──
        var ctx = new TraqioErrorContext("android", "1.4.0", "140");
        var props = TraqioErrorRules.ScriptErrorProps("NullReferenceException: Object reference not set", EditorStack, ctx);
        check("errors: a C# exception's $error is message, stack, kind js_error, platform, appVersion, appBuild",
            string.Join(",", props.Keys) == "message,stack,kind,platform,appVersion,appBuild"
            && (string)props["kind"]! == "js_error" && (string)props["platform"]! == "android"
            && (string)props["appVersion"]! == "1.4.0" && (string)props["appBuild"]! == "140" && !props.ContainsKey("fatal"));
        check("errors: no platform outside iOS / Android (the Editor)",
            !TraqioErrorRules.ScriptErrorProps("E: x", EditorStack, new TraqioErrorContext(null, "1", null)).ContainsKey("platform")
            && new TraqioErrorContext("WindowsPlayer", null, null).Platform == null);

        // ── one launch's capture: chained, deduped, capped, never re-entered, never throws ──
        var sent = new List<Dictionary<string, object?>>();
        var capture = new TraqioErrorCapture(() => ctx, sent.Add);
        check("errors: a log line that is not an exception is ignored", !capture.Offer("Loading level 3", "", false) && sent.Count == 0);
        check("errors: an exception is reported", capture.Offer("NullReferenceException: x", EditorStack, true) && sent.Count == 1);
        check("errors: the same error in the next frame is not reported again",
            !capture.Offer("NullReferenceException: another text, same bug", EditorStack, true) && sent.Count == 1);
        check("errors: another frame is another error", capture.Offer("NullReferenceException: x", PlayerStack, true) && sent.Count == 2);
        for (var i = 0; i < 50; i++) capture.Offer("E" + i + "Exception: x", EditorStack, true);
        check("errors: 20 distinct errors per launch at most", sent.Count == 20 && capture.Reported == 20);

        var loops = 0;
        TraqioErrorCapture? reentrant = null;
        reentrant = new TraqioErrorCapture(() => ctx, p =>
        {
            loops++;
            reentrant!.Offer("InvalidOperationException: thrown while reporting", "Sink.Report ()\n", true);
        });
        check("errors: an exception logged while reporting never loops back",
            reentrant.Offer("ArgumentException: x", EditorStack, true) && loops == 1);
        var throwing = new TraqioErrorCapture(() => ctx, _ => throw new InvalidOperationException("sink down"));
        var threw = false;
        try { throwing.Offer("ArgumentException: x", EditorStack, true); } catch { threw = true; }
        check("errors: a failing sink never throws into the game", !threw);

        var concurrent = new System.Collections.Concurrent.ConcurrentBag<Dictionary<string, object?>>();
        var parallel = new TraqioErrorCapture(() => ctx, concurrent.Add);
        Parallel.For(0, 200, i => parallel.Offer("E" + (i % 40) + "Exception: x", EditorStack, true));
        check("errors: from many threads at once, still 20 and no duplicate",
            concurrent.Count == 20 && concurrent.Select(p => (string)p["message"]!).Distinct().Count() == 20);

        // ── native crash reports read back at the next launch ──
        var android = TraqioErrorRules.ParseCrashReport(AndroidReport)!;
        check("crash: an Android report parses, frames joined in order",
            (string)android["name"] == "java.lang.IllegalStateException at com.ads.Sdk.show" && (double)android["ts"] == 1765000000000d
            && (string)android["stack"] == "at com.ads.Sdk.show(Sdk.java:12)\nat android.os.Handler.dispatchMessage(Handler.java:99)\nCaused by: java.io.IOException");
        var ios = TraqioErrorRules.ParseCrashReport(IosSignalReport.Replace("\n", "\r\n"))!;
        check("crash: an iOS signal report keeps the image first (symbolication), CRLF-proof",
            (string)ios["stack"] == "image UnityFramework 0x0000000104000000\n0x0000000104012f2c\n0x0000000104013000" && (string)ios["osVersion"] == "18.2.0");
        check("crash: a report with no name, or nothing, is none",
            TraqioErrorRules.ParseCrashReport("type=signal\nts=1\n") == null && TraqioErrorRules.ParseCrashReport("") == null
            && TraqioErrorRules.ParseCrashReport(null) == null && TraqioErrorRules.NativeCrash(null) == null);

        var crash = TraqioErrorRules.NativeCrash(android)!;
        check("crash: its $error is the native SDKs' — name, stack, fatal, native_crash, crashType, platform, app, OS",
            string.Join(",", crash.Props.Keys) == "message,stack,fatal,kind,crashType,platform,appVersion,appBuild,osVersion"
            && (string)crash.Props["message"]! == "java.lang.IllegalStateException at com.ads.Sdk.show"
            && (bool)crash.Props["fatal"]! && (string)crash.Props["kind"]! == "native_crash" && (string)crash.Props["crashType"]! == "exception"
            && crash.Ts == 1765000000000L);
        var named = TraqioErrorRules.NativeCrash(new Dictionary<string, object> { ["name"] = "NSInvalidArgumentException: -[Foo bar]: unrecognized selector", ["type"] = "odd", ["platform"] = "tvos" })!;
        check("crash: a name is cut at the first \": \"; an unknown type or platform is left out",
            (string)named.Props["message"]! == "NSInvalidArgumentException" && !named.Props.ContainsKey("crashType")
            && !named.Props.ContainsKey("platform") && named.Ts == null);
        check("crash: the header the Unity side hands the plugin",
            TraqioErrorRules.CrashHeader("ios", "1.4.0\nx", "77") == "platform=ios\nappVersion=1.4.0 x\nappBuild=77\n"
            && TraqioErrorRules.CrashHeader("android", null, "") == "platform=android\n");

        // ── the engine queues it: the crashed session, the crash's instant, sent once ──
        var store = new Store();
        long now = 1765000000000L - 60_000;
        var engine = Engine(store, () => now);
        engine.Screen("Shop", null);
        var crashedSession = store.Values[TraqioAnalyticsEngine.SessionKey].Split('|')[0];
        // The game dies; the next launch is a new process, the store is what the disk kept.
        now = 1765000000000L + 3_600_000;
        var next = Engine(store, () => now);
        var report = TraqioErrorRules.NativeCrash(TraqioErrorRules.ParseCrashReport(AndroidReport))!;
        check("crash: the next launch queues it", next.Error(report.Props, report.Ts));
        var queued = next.Pending().Last();
        check("crash: at its own instant, in the session it ended, with no screen",
            queued.StartsWith("{\"kind\":\"error\",\"ts\":1765000000000,\"sessionId\":\"" + crashedSession + "\",\"props\":{\"message\":")
            && !queued.Contains("\"screen\"") && queued.Contains("\"kind\":\"native_crash\"") && queued.Contains("\"fatal\":true"));
        var batch = next.NextBatch("pk_test", "device-1", null, "android")!;
        check("crash: it rides the next analytics batch", batch.Body.Contains("\"kind\":\"native_crash\"") && batch.Count == 2);
        next.Settle(batch, 200);
        check("crash: sent once — gone from the queue once the server took it", next.Pending().Count == 0 && Engine(store, () => now).Pending().Count == 0);

        var live = Engine(new Store(), () => 1_700_000_000_000);
        live.Register(new Dictionary<string, object?> { ["ab_arm"] = "b" });
        live.Screen("Battle", null);
        live.Error(TraqioErrorRules.ScriptErrorProps("NullReferenceException: x", EditorStack, ctx));
        var error = live.Pending().Last();
        check("errors: a C# exception is queued now, on the screen in view, with the super-properties",
            error.StartsWith("{\"kind\":\"error\",\"ts\":1700000000000,") && error.Contains("\"screen\":\"Battle\"")
            && error.Contains("\"message\":\"NullReferenceException at PlayerController.Update\"") && error.Contains("\"ab_arm\":\"b\""));
        var future = Engine(new Store(), () => 1_700_000_000_000);
        future.Error(new Dictionary<string, object?> { ["message"] = "SIGSEGV", ["kind"] = "native_crash" }, 1_800_000_000_000);
        check("errors: a crash instant in the future is clamped to now", future.Pending().Last().Contains("\"ts\":1700000000000,"));
        check("errors: no message, no event",
            !future.Error(new Dictionary<string, object?> { ["kind"] = "js_error" }) && !future.Error(new Dictionary<string, object?> { ["message"] = "" })
            && future.Pending().Count == 1);
    }
}
