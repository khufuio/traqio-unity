using System.Text;
using Traqio;

// Product analytics (HQ cmwux580): the rules and the wire of TraqioAnalytics.cs, at
// parity with @traqio/core (packages/sdk-core/src/analytics.test.ts). The same file
// runs in packages/sdk-unity/Tests~ and packages/sdk-maui/tests — keep both copies identical.
public static class AnalyticsTests
{
    private sealed class Store
    {
        public readonly Dictionary<string, string> Values = new();
        public string? Get(string k) => Values.TryGetValue(k, out var v) ? v : null;
        public void Set(string k, string v) => Values[k] = v;
    }

    private sealed class Clock
    {
        public long Now = 1_700_000_000_000;
    }

    // Session ids are unique across launches, as Guid.NewGuid() is.
    private static int _ids;

    private static TraqioAnalyticsEngine Engine(Store store, Clock clock) =>
        new TraqioAnalyticsEngine(store.Get, store.Set, () => clock.Now, () => "s" + (++_ids));

    public static void Run(Action<string, bool> check)
    {
        // ── names ──
        check("analytics: an event name is trimmed", TraqioAnalyticsRules.CleanEventName("  deck_built ") == "deck_built");
        check("analytics: an empty, $-reserved or over-128 name is refused",
            TraqioAnalyticsRules.CleanEventName(" ") == null && TraqioAnalyticsRules.CleanEventName(null) == null
            && TraqioAnalyticsRules.CleanEventName("$pageview") == null && TraqioAnalyticsRules.CleanEventName(new string('a', 129)) == null
            && TraqioAnalyticsRules.CleanEventName(new string('a', 128)) != null);
        check("analytics: a screen name is trimmed and cut at 512",
            TraqioAnalyticsRules.CleanScreenName(" Home ") == "Home" && TraqioAnalyticsRules.CleanScreenName(new string('s', 600))!.Length == 512
            && TraqioAnalyticsRules.CleanScreenName("  ") == null);

        // ── props ──
        check("analytics: props serialise as JSON",
            TraqioAnalyticsRules.CleanProps(new Dictionary<string, object?>
            {
                ["plan"] = "pro", ["seats"] = 12, ["ratio"] = 0.5, ["ok"] = true, ["none"] = null,
                ["tags"] = new List<object?> { "a", 1 }, ["nested"] = new Dictionary<string, object?> { ["q"] = "say \"hi\"\n" },
            }) == "{\"plan\":\"pro\",\"seats\":12,\"ratio\":0.5,\"ok\":true,\"none\":null,\"tags\":[\"a\",1],\"nested\":{\"q\":\"say \\\"hi\\\"\\n\"}}");
        check("analytics: empty props are none", TraqioAnalyticsRules.CleanProps(new Dictionary<string, object?>()) == null);
        check("analytics: props over 4 KB are dropped",
            TraqioAnalyticsRules.CleanProps(new Dictionary<string, object?> { ["big"] = new string('x', 4100) }) == null);
        check("analytics: a value JSON cannot carry drops the props",
            TraqioAnalyticsRules.CleanProps(new Dictionary<string, object?> { ["obj"] = new object() }) == null);
        check("analytics: NaN travels as null, like JSON.stringify",
            TraqioAnalyticsRules.CleanProps(new Dictionary<string, object?> { ["n"] = double.NaN }) == "{\"n\":null}");
        check("analytics: numbers are culture-proof",
            WithCulture("fr-FR", () => TraqioAnalyticsRules.CleanProps(new Dictionary<string, object?> { ["v"] = 1.25 })) == "{\"v\":1.25}");

        // ── traits ──
        var traits = TraqioAnalyticsRules.CleanTraits(new Dictionary<string, object?>
        {
            ["plan"] = "  pro ", ["seats"] = 12, ["beta"] = false, ["bad key"] = "x", ["$set"] = "x", ["empty"] = "  ",
            ["nested"] = new Dictionary<string, object?>(), ["inf"] = double.PositiveInfinity, ["long"] = new string('t', 300),
        });
        check("analytics: traits keep valid keys and scalar values",
            TraqioAnalyticsRules.TraitsJson(traits) == "{\"plan\":\"pro\",\"seats\":12,\"beta\":false,\"long\":\"" + new string('t', 200) + "\"}");
        var many = new Dictionary<string, object?>();
        for (var i = 0; i < 60; i++) many["k" + i] = i;
        check("analytics: at most 50 traits", TraqioAnalyticsRules.CleanTraits(many).Count == 50);

        // ── sessions ──
        var s0 = new TraqioAnalyticsSession("a", 1_000_000);
        check("analytics: activity inside 30 min keeps the session",
            TraqioAnalyticsRules.TouchSession(s0, 1_000_000 + TraqioAnalyticsRules.SessionIdleMs, () => "b").Id == "a");
        check("analytics: 30 idle minutes start a new one",
            TraqioAnalyticsRules.TouchSession(s0, 1_000_001 + TraqioAnalyticsRules.SessionIdleMs, () => "b").Id == "b");
        check("analytics: a clock gone back over a minute starts a new one",
            TraqioAnalyticsRules.TouchSession(s0, 1_000_000 - 60_001, () => "b").Id == "b"
            && TraqioAnalyticsRules.TouchSession(s0, 1_000_000 - 30_000, () => "b").Last == 1_000_000);
        check("analytics: a persisted session reads back, garbage is none",
            TraqioAnalyticsSession.Parse(s0.Serialize())!.Last == 1_000_000 && TraqioAnalyticsSession.Parse("nope") == null);

        // ── outcomes ──
        check("analytics: 2xx sent, 400/413/422 refused, the rest retried",
            TraqioAnalyticsRules.OutcomeOf(200) == TraqioAnalyticsOutcome.Sent && TraqioAnalyticsRules.OutcomeOf(413) == TraqioAnalyticsOutcome.Refused
            && TraqioAnalyticsRules.OutcomeOf(401) == TraqioAnalyticsOutcome.Retry && TraqioAnalyticsRules.OutcomeOf(0) == TraqioAnalyticsOutcome.Retry
            && TraqioAnalyticsRules.OutcomeOf(503) == TraqioAnalyticsOutcome.Retry);

        // ── the engine and the wire ──
        _ids = 0;
        var store = new Store();
        var clock = new Clock();
        var engine = Engine(store, clock);
        engine.Register(new Dictionary<string, object?> { ["theme"] = "dark", ["plan"] = "free" });
        check("analytics: an invalid name queues nothing", !engine.Capture("$reserved", null) && engine.Pending().Count == 0);
        engine.Screen("Home", null);
        clock.Now += 1000;
        check("analytics: the same screen again in the session counts once", !engine.Screen(" Home ", null));
        engine.Capture("deck_built", new Dictionary<string, object?> { ["plan"] = "pro", ["cards"] = 40 });
        engine.Identify("u_1", new Dictionary<string, object?> { ["plan"] = "pro" }, new Dictionary<string, object?> { ["source"] = "ios" });
        check("analytics: an identify without traits queues nothing", !engine.Identify("u_1", null, null));
        var pending = engine.Pending();
        check("analytics: a screen view on the wire",
            pending[0] == "{\"kind\":\"pageview\",\"ts\":1700000000000,\"sessionId\":\"s1\",\"screen\":\"Home\",\"props\":{\"theme\":\"dark\",\"plan\":\"free\"}}");
        check("analytics: a custom event carries the screen in view, its own props over the super-properties",
            pending[1] == "{\"kind\":\"custom\",\"name\":\"deck_built\",\"ts\":1700000001000,\"sessionId\":\"s1\",\"screen\":\"Home\",\"props\":{\"theme\":\"dark\",\"plan\":\"pro\",\"cards\":40}}");
        check("analytics: an identify on the wire, no super-properties",
            pending[2] == "{\"kind\":\"identify\",\"ts\":1700000001000,\"sessionId\":\"s1\",\"userId\":\"u_1\",\"set\":{\"plan\":\"pro\"},\"setOnce\":{\"source\":\"ios\"}}");

        var batch = engine.NextBatch("tq_live_x", "dev-1", "u_1", "ios")!;
        check("analytics: the batch body",
            batch.Count == 3 && batch.Body == "{\"sdkKey\":\"tq_live_x\",\"anonymousId\":\"dev-1\",\"userId\":\"u_1\",\"platform\":\"ios\",\"events\":[" + string.Join(",", pending) + "]}");
        check("analytics: no userId when there is none",
            engine.NextBatch("k", "d", null, "android")!.Body.StartsWith("{\"sdkKey\":\"k\",\"anonymousId\":\"d\",\"platform\":\"android\",\"events\":["));
        check("analytics: a failed batch is kept", !engine.Settle(batch, 503) && engine.Pending().Count == 3);
        check("analytics: a refused batch is dropped", engine.Settle(batch, 400) && engine.Pending().Count == 0 && engine.NextBatch("k", "d", null, "ios") == null);

        // ── persistence: a new engine (the next launch) over the same storage ──
        engine.Capture("late", null);
        var relaunched = Engine(store, clock);
        check("analytics: the queue survives a relaunch", relaunched.Pending().Count == 1);
        check("analytics: super-properties survive a relaunch",
            relaunched.SuperProperties().Count == 2 && (string)relaunched.SuperProperties()["theme"] == "dark");
        clock.Now += 60_000;
        relaunched.Capture("again", null);
        check("analytics: a session left less than 30 min ago goes on", relaunched.Pending()[1].Contains("\"sessionId\":\"s1\""));
        relaunched.Unregister("theme");
        relaunched.Register(new Dictionary<string, object?> { ["n"] = 2.5, ["b"] = true, ["t"] = "a\tb\nc" });
        var third = Engine(store, clock);
        var sup = third.SuperProperties();
        check("analytics: unregister and typed super-properties persist",
            !sup.ContainsKey("theme") && (double)sup["n"] == 2.5 && (bool)sup["b"] && (string)sup["t"] == "a\tb\nc");
        clock.Now += TraqioAnalyticsRules.SessionIdleMs + 1;
        third.Capture("after_idle", null);
        check("analytics: 30 idle minutes later, a new session",
            !third.Pending().Last().Contains("\"sessionId\":\"s1\"") && third.Pending().Last().Contains("\"sessionId\":\"s"));

        // ── groups (B2B accounts, HQ cmwux5jo) ──
        check("groups: a type is lowercase, starts with a letter, ≤ 30 chars",
            TraqioAnalyticsRules.CleanGroupType(" company ") == "company" && TraqioAnalyticsRules.CleanGroupType("team_2") == "team_2"
            && TraqioAnalyticsRules.CleanGroupType("Company") == null && TraqioAnalyticsRules.CleanGroupType("2team") == null
            && TraqioAnalyticsRules.CleanGroupType("my-team") == null && TraqioAnalyticsRules.CleanGroupType("") == null
            && TraqioAnalyticsRules.CleanGroupType(null) == null
            && TraqioAnalyticsRules.CleanGroupType("a" + new string('b', 29)) != null && TraqioAnalyticsRules.CleanGroupType("a" + new string('b', 30)) == null);
        check("groups: a key is trimmed, 1–256 chars",
            TraqioAnalyticsRules.CleanGroupKey("  acme ") == "acme" && TraqioAnalyticsRules.CleanGroupKey("  ") == null
            && TraqioAnalyticsRules.CleanGroupKey(null) == null && TraqioAnalyticsRules.CleanGroupKey(new string('k', 256)) != null
            && TraqioAnalyticsRules.CleanGroupKey(new string('k', 257)) == null);
        var five = new List<KeyValuePair<string, string>>();
        foreach (var t in new[] { "a", "b", "c", "d", "e" }) five = TraqioAnalyticsRules.WithGroup(five, t, "k")!;
        check("groups: at most 5 types — a 6th new one is ignored, an existing one may change its key",
            five.Count == 5 && TraqioAnalyticsRules.WithGroup(five, "f", "k") == null
            && TraqioAnalyticsRules.WithGroup(five, "c", "k2")![2].Value == "k2" && five[2].Value == "k");
        check("groups: an invalid pair is ignored",
            TraqioAnalyticsRules.WithGroup(five, "Bad", "k") == null && TraqioAnalyticsRules.WithGroup(five, "a", " ") == null);
        check("groups: an entry is sent when the key changed or traits come",
            TraqioAnalyticsRules.ShouldSendGroup(null, "acme", false) && TraqioAnalyticsRules.ShouldSendGroup("old", "acme", false)
            && TraqioAnalyticsRules.ShouldSendGroup("acme", "acme", true) && !TraqioAnalyticsRules.ShouldSendGroup("acme", "acme", false));
        check("groups: the events' groups field, none when empty",
            TraqioAnalyticsRules.GroupsJson(new List<KeyValuePair<string, string>> { new("company", "ac\"me"), new("team", "t1") }) == "{\"company\":\"ac\\\"me\",\"team\":\"t1\"}"
            && TraqioAnalyticsRules.GroupsJson(new List<KeyValuePair<string, string>>()) == null);
        check("groups: a group entry on the wire, set omitted without traits",
            TraqioAnalyticsRules.GroupEntryJson(5, "", "company", "acme", new List<KeyValuePair<string, object>>(), new List<KeyValuePair<string, object>>())
            == "{\"kind\":\"group\",\"ts\":5,\"sessionId\":\"\",\"groupType\":\"company\",\"groupKey\":\"acme\"}");

        _ids = 100;
        var gStore = new Store();
        var gClock = new Clock();
        var g = Engine(gStore, gClock);
        check("groups: a group call before any activity carries no session and opens none",
            g.Group("company", " acme ", new Dictionary<string, object?> { ["plan"] = "pro", ["seats"] = 12, ["bad key"] = 1 })
            && g.Pending()[0] == "{\"kind\":\"group\",\"ts\":1700000000000,\"sessionId\":\"\",\"groupType\":\"company\",\"groupKey\":\"acme\",\"set\":{\"plan\":\"pro\",\"seats\":12}}"
            && !gStore.Values.ContainsKey(TraqioAnalyticsEngine.SessionKey));
        check("groups: the same key again without traits sends nothing", !g.Group("company", "acme") && g.Pending().Count == 1);
        check("groups: traitsOnce travel as setOnce",
            g.Group("company", "acme", null, new Dictionary<string, object?> { ["created"] = "2026" })
            && g.Pending()[1].EndsWith("\"groupKey\":\"acme\",\"setOnce\":{\"created\":\"2026\"}}"));
        check("groups: an invalid type is a no-op", !g.Group("Company", "x") && g.Groups().Count == 1);
        g.Screen("Home", null);
        g.Capture("seat_added", null);
        var gp = g.Pending();
        check("groups: every screen view and custom event carries the groups held",
            gp[2].EndsWith(",\"groups\":{\"company\":\"acme\"}}") && gp[3].EndsWith(",\"groups\":{\"company\":\"acme\"}}"));
        g.Identify("u_1", new Dictionary<string, object?> { ["plan"] = "pro" }, null);
        check("groups: never on an identify", !g.Pending().Last().Contains("\"groups\""));
        check("groups: a key change sends an entry with the session in progress",
            g.Group("company", "globex") && g.Pending().Last().Contains("\"sessionId\":\"s101\"") && (string)g.Groups()["company"] == "globex");
        foreach (var t in new[] { "b", "c", "d", "e" }) g.Group(t, "k");
        check("groups: a 6th type is ignored", !g.Group("f", "k") && g.Groups().Count == 5);
        var gRelaunched = Engine(gStore, gClock);
        check("groups: they survive a relaunch, in order",
            gRelaunched.Groups().Count == 5 && gRelaunched.Groups()["company"] == "globex"
            && string.Join(",", gRelaunched.Groups().Keys) == "company,b,c,d,e");
        gRelaunched.ResetGroups();
        gRelaunched.Capture("after_logout", null);
        check("groups: reset forgets them, in memory and on disk",
            gRelaunched.Groups().Count == 0 && !gRelaunched.Pending().Last().Contains("\"groups\"") && Engine(gStore, gClock).Groups().Count == 0);
        gStore.Values[TraqioAnalyticsEngine.GroupsKey] = "company\tac%20me\nBad\tx\nteam\t\ngarbage";
        check("groups: a tampered store reads back only valid pairs",
            Engine(gStore, gClock).Groups().Count == 1 && Engine(gStore, gClock).Groups()["company"] == "ac me");

        // ── alias, reset, exposure (HQ cmwv9c16) ──
        check("alias: a user id is trimmed, 1–256 chars",
            TraqioAnalyticsRules.CleanUserId(" g_1 ") == "g_1" && TraqioAnalyticsRules.CleanUserId("  ") == null
            && TraqioAnalyticsRules.CleanUserId(null) == null && TraqioAnalyticsRules.CleanUserId(new string('x', 256)) != null
            && TraqioAnalyticsRules.CleanUserId(new string('x', 257)) == null);
        check("alias: an alias entry on the wire",
            TraqioAnalyticsRules.AliasEntryJson(5, "", "u_1", "g\"1") == "{\"kind\":\"alias\",\"ts\":5,\"sessionId\":\"\",\"userId\":\"u_1\",\"previousId\":\"g\\\"1\"}");
        var xp = TraqioAnalyticsRules.ExposureProps(" paywall ", " b ", new Dictionary<string, object?> { ["experiment"] = "spoofed", ["variant"] = "z", ["screen"] = "home" });
        check("exposure: experiment and variant trimmed, and they win over props of the same name",
            xp != null && xp.Count == 3 && (string)xp["experiment"]! == "paywall" && (string)xp["variant"]! == "b" && (string)xp["screen"]! == "home");
        check("exposure: an empty or over-200 experiment or variant is refused",
            TraqioAnalyticsRules.ExposureProps("", "b", null) == null && TraqioAnalyticsRules.ExposureProps("e", " ", null) == null
            && TraqioAnalyticsRules.ExposureProps(null, "b", null) == null && TraqioAnalyticsRules.ExposureProps("e", null, null) == null
            && TraqioAnalyticsRules.ExposureProps("e", new string('v', 201), null) == null && TraqioAnalyticsRules.ExposureProps(new string('e', 201), "b", null) == null
            && TraqioAnalyticsRules.ExposureProps(new string('e', 200), new string('v', 200), null)!.Count == 2);
        check("reset: identify, group and alias are entries; pageview and custom are not",
            TraqioAnalyticsRules.IsEntryJson("{\"kind\":\"identify\",\"ts\":1}") && TraqioAnalyticsRules.IsEntryJson("{\"kind\":\"group\",\"ts\":1}")
            && TraqioAnalyticsRules.IsEntryJson("{\"kind\":\"alias\",\"ts\":1}") && !TraqioAnalyticsRules.IsEntryJson("{\"kind\":\"custom\",\"name\":\"a\"}")
            && !TraqioAnalyticsRules.IsEntryJson("{\"kind\":\"pageview\",\"ts\":1}"));
        var stamped = TraqioAnalyticsRules.StampUser("u\t@1\n", "{\"kind\":\"custom\"}");
        var unstamped = TraqioAnalyticsRules.SplitStamp("{\"kind\":\"custom\"}");
        check("reset: a stamp round-trips any user id and leaves the event JSON untouched",
            !stamped.Contains('\n') && TraqioAnalyticsRules.SplitStamp(stamped).Key == "u\t@1\n"
            && TraqioAnalyticsRules.SplitStamp(stamped).Value == "{\"kind\":\"custom\"}" && unstamped.Key == null && unstamped.Value == "{\"kind\":\"custom\"}");

        _ids = 200;
        var aStore = new Store();
        var aClock = new Clock();
        var a = Engine(aStore, aClock);
        check("alias: ignored without a current user, with an empty id, or with the current id",
            !a.Alias(null, "guest_1") && !a.Alias("u_1", " ") && !a.Alias("u_1", " u_1 ") && !a.Alias("u_1", new string('x', 257)) && a.Pending().Count == 0);
        check("alias: ONE entry with the current user and the previous id, no session opened",
            a.Alias(" u_1 ", " guest_1 ")
            && a.Pending()[0] == "{\"kind\":\"alias\",\"ts\":1700000000000,\"sessionId\":\"\",\"userId\":\"u_1\",\"previousId\":\"guest_1\"}"
            && !aStore.Values.ContainsKey(TraqioAnalyticsEngine.SessionKey));
        a.Register(new Dictionary<string, object?> { ["plan"] = "pro" });
        a.Group("company", "acme");
        a.Screen("Home", null);
        var sessionBefore = aStore.Values[TraqioAnalyticsEngine.SessionKey];
        aClock.Now += 1000;
        check("alias: carries the session in progress, without super-properties, groups or screen — and does not prolong it",
            a.Alias("u_1", "guest_2") && a.Pending().Last().Contains("\"sessionId\":\"s201\"")
            && !a.Pending().Last().Contains("\"props\"") && !a.Pending().Last().Contains("\"groups\"") && !a.Pending().Last().Contains("\"screen\"")
            && aStore.Values[TraqioAnalyticsEngine.SessionKey] == sessionBefore);

        _ids = 300;
        var rStore = new Store();
        var rClock = new Clock();
        var r = Engine(rStore, rClock);
        r.Register(new Dictionary<string, object?> { ["plan"] = "pro" });
        r.Group("company", "acme");
        r.Screen("Home", null);
        r.Capture("before_sign_out", null);
        r.Reset("u_1");
        r.Capture("after_sign_out", null);
        check("reset: forgets the super-properties and the groups, in memory and on disk",
            r.SuperProperties().Count == 0 && r.Groups().Count == 0
            && rStore.Values[TraqioAnalyticsEngine.SuperPropsKey] == "" && rStore.Values[TraqioAnalyticsEngine.GroupsKey] == "");
        var rp = r.Pending();
        check("reset: the next event opens a new session, without screen, super-property or group",
            rp.Last() == "{\"kind\":\"custom\",\"name\":\"after_sign_out\",\"ts\":1700000000000,\"sessionId\":\"s302\"}"
            && rp[1].Contains("\"sessionId\":\"s301\""));
        check("reset: the stamp never shows in what is pending", rp.All(l => l.StartsWith("{", StringComparison.Ordinal)));
        // The next user signs in: the queue still holds the signed-out user's events.
        var first = r.NextBatch("k", "d", "u_2", "ios")!;
        check("reset: what was queued is sent under the signed-out user, with the entries, apart from the next user's",
            first.Count == 3 && first.Body.StartsWith("{\"sdkKey\":\"k\",\"anonymousId\":\"d\",\"userId\":\"u_1\",\"platform\":\"ios\",\"events\":[{\"kind\":\"group\"", StringComparison.Ordinal)
            && first.Body.Contains("before_sign_out") && !first.Body.Contains("after_sign_out") && !first.Body.Contains("@"));
        r.Settle(first, 200);
        var second = r.NextBatch("k", "d", "u_2", "ios")!;
        check("reset: the events after it go under the current user",
            second.Count == 1 && second.Body.Contains("\"userId\":\"u_2\"") && second.Body.Contains("after_sign_out"));
        var none = Engine(new Store(), new Clock());
        none.Capture("x", null);
        none.Reset(null);
        check("reset: with no current user, the next batch has no userId", !none.NextBatch("k", "d", null, "ios")!.Body.Contains("\"userId\""));

        _ids = 400;
        var oStore = new Store();
        var oClock = new Clock();
        var o = Engine(oStore, oClock);
        o.Capture("offline_before", null);
        o.Reset("u_1");
        o.Reset("u_9"); // a second reset never re-stamps an event
        o.Capture("offline_after", null);
        var oRelaunched = Engine(oStore, oClock);
        var ob = oRelaunched.NextBatch("k", "d", null, "ios")!;
        check("reset: the stamps survive a relaunch, and the first one holds",
            ob.Count == 1 && ob.Body.Contains("\"userId\":\"u_1\"") && ob.Body.Contains("offline_before"));
        oRelaunched.Settle(ob, 200);
        check("reset: then the unstamped event goes under no user",
            oRelaunched.NextBatch("k", "d", null, "ios")!.Body.Contains("offline_after") && !oRelaunched.NextBatch("k", "d", null, "ios")!.Body.Contains("\"userId\""));
        var mixed = new Store();
        mixed.Values[TraqioAnalyticsEngine.QueueKey] = string.Join("\n",
            TraqioAnalyticsRules.StampUser("u_1", "{\"kind\":\"custom\",\"name\":\"a\"}"),
            "{\"kind\":\"alias\",\"ts\":1,\"sessionId\":\"\",\"userId\":\"u_1\",\"previousId\":\"g\"}",
            "{\"kind\":\"custom\",\"name\":\"b\"}");
        var onlyEntries = new Store();
        onlyEntries.Values[TraqioAnalyticsEngine.QueueKey] = "{\"kind\":\"alias\",\"ts\":1,\"sessionId\":\"\",\"userId\":\"u_1\",\"previousId\":\"g\"}";
        check("reset: one user per batch — entries ride along; only entries go with the current user",
            Engine(mixed, new Clock()).NextBatch("k", "d", "u_2", "ios")!.Count == 2
            && Engine(onlyEntries, new Clock()).NextBatch("k", "d", "u_9", "ios")!.Body.Contains("\"userId\":\"u_9\""));

        // A reset before the SDK starts reads what earlier launches kept and clears it on disk.
        var kept = new Store();
        var earlier = Engine(kept, new Clock());
        earlier.Register(new Dictionary<string, object?> { ["plan"] = "pro" });
        earlier.Group("company", "acme");
        Engine(kept, new Clock()).Reset(null);
        var nextLaunch = Engine(kept, new Clock());
        check("reset: what earlier launches kept is not restored after it",
            nextLaunch.SuperProperties().Count == 0 && nextLaunch.Groups().Count == 0
            && kept.Values[TraqioAnalyticsEngine.SessionKey] == "");

        var x = Engine(new Store(), new Clock());
        check("exposure: sends $exposure with the experiment and the variant over the props",
            x.Exposure("paywall_copy", "b", new Dictionary<string, object?> { ["surface"] = "onboarding", ["variant"] = "spoofed" })
            && x.Pending()[0].StartsWith("{\"kind\":\"custom\",\"name\":\"$exposure\"", StringComparison.Ordinal)
            && x.Pending()[0].EndsWith(",\"props\":{\"surface\":\"onboarding\",\"variant\":\"b\",\"experiment\":\"paywall_copy\"}}"));
        var bigX = Engine(new Store(), new Clock());
        check("exposure: props over the 4 KB cap give way to experiment and variant alone",
            bigX.Exposure("paywall_copy", "b", new Dictionary<string, object?> { ["blob"] = new string('x', 5000) })
            && bigX.Pending()[0].EndsWith(",\"props\":{\"experiment\":\"paywall_copy\",\"variant\":\"b\"}}"));
        check("exposure: an empty experiment or variant sends nothing",
            !x.Exposure("", "b") && !x.Exposure("e", "  ") && x.Pending().Count == 1);

        // ── bounded queue ──
        var big = Engine(new Store(), new Clock());
        for (var i = 0; i < TraqioAnalyticsRules.MaxQueue + 5; i++) big.Capture("e" + i, null);
        var all = big.Pending();
        check("analytics: at most 1000 kept, the oldest dropped", all.Count == 1000 && all[0].Contains("\"name\":\"e5\""));
        check("analytics: 50 per request", big.NextBatch("k", "d", null, "ios")!.Count == 50);
    }

    private static T WithCulture<T>(string name, Func<T> f)
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(name);
        try { return f(); } finally { System.Globalization.CultureInfo.CurrentCulture = before; }
    }
}
