#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

// Product analytics (HQ cmwux580) — `Capture()`, `Screen()`, `Identify()`, the
// super-properties, the groups (HQ cmwux5jo), `Alias()`, `Reset()` and `Exposure()`
// (HQ cmwv9c16) — posted to `POST /ingest/analytics` with the app's key, at parity
// with @traqio/core (packages/sdk-core/src/analytics.ts).
// Plain C# — no UnityEngine, no MAUI — so the plain-dotnet tests run every rule, and
// the same file ships in both packages/sdk-unity/Runtime and packages/sdk-maui (keep
// the two copies identical).
//
// ⚠️ An analytics event is never a conversion: `Track()` stays the conversion door
// (`/ingest`, metered, forwarded to ad networks); analytics has its own queue, its
// own route and its own table, which billing and forwarding never read.
namespace Traqio
{
    /// <summary>The pure rules — what an event, a property, a trait and a session are.</summary>
    public static class TraqioAnalyticsRules
    {
        /// <summary>30 minutes without activity end a session — the web SDK's and PostHog's rule.</summary>
        public const long SessionIdleMs = 30 * 60 * 1000;
        public const int MaxEventName = 128;
        public const int MaxScreenName = 512;
        public const int MaxPropsLength = 4096;
        public const int MaxTraits = 50;
        public const int MaxTraitText = 200;
        /// <summary>Per request; the server takes 100.</summary>
        public const int MaxBatch = 50;
        /// <summary>Kept offline at most — the oldest go first, an analytics backlog is not money.</summary>
        public const int MaxQueue = 1000;
        public const string Path = "/ingest/analytics";

        // The server's key rule for a property (apps/api/src/product-analytics/prop-key.ts).
        private static readonly Regex TraitKey = new Regex(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}$");

        /// <summary>A custom event name the server will take, or null: non-empty, ≤ 128, never `$…` (reserved) but the experiment exposure `$exposure`.</summary>
        public static string? CleanEventName(string? name)
        {
            var n = name?.Trim();
            if (string.IsNullOrEmpty(n) || n!.Length > MaxEventName || (n.StartsWith("$", StringComparison.Ordinal) && n != "$exposure")) return null;
            return n;
        }

        /// <summary>A screen name as stored in the `page` dimension (cut at 512), or null.</summary>
        public static string? CleanScreenName(string? name)
        {
            var n = name?.Trim();
            if (string.IsNullOrEmpty(n)) return null;
            return n!.Length > MaxScreenName ? n.Substring(0, MaxScreenName) : n;
        }

        /// <summary>
        /// Properties as they can travel, serialised: a dictionary whose values are JSON
        /// (text, numbers, booleans, null, lists, nested dictionaries, dates), not empty,
        /// at most 4 096 characters — else null (the event is kept, without them).
        /// Checked at capture time, so a value JSON cannot hold never reaches the queue.
        /// </summary>
        public static string? CleanProps(IDictionary<string, object?>? props)
        {
            if (props == null || props.Count == 0) return null;
            var sb = new StringBuilder();
            if (!TraqioJson.TryWrite(sb, props, 0)) return null;
            var json = sb.ToString();
            return json == "{}" || json.Length > MaxPropsLength ? null : json;
        }

        /// <summary>
        /// Traits as the server keeps them (identify.ts): valid keys, values that are text
        /// (trimmed, cut at 200), a finite number or a boolean — anything else dropped. At
        /// most 50 keys. The order of the input is kept.
        /// </summary>
        public static List<KeyValuePair<string, object>> CleanTraits(IEnumerable<KeyValuePair<string, object?>>? traits)
        {
            var output = new List<KeyValuePair<string, object>>();
            if (traits == null) return output;
            foreach (var kv in traits)
            {
                if (output.Count >= MaxTraits) break;
                if (kv.Key == null || !TraitKey.IsMatch(kv.Key)) continue;
                object? value = kv.Value switch
                {
                    string s when s.Trim().Length > 0 => s.Trim().Length > MaxTraitText ? s.Trim().Substring(0, MaxTraitText) : s.Trim(),
                    bool b => b,
                    double d when !double.IsNaN(d) && !double.IsInfinity(d) => d,
                    float f when !float.IsNaN(f) && !float.IsInfinity(f) => f,
                    int or long or short or byte or sbyte or uint or ulong or ushort or decimal => kv.Value,
                    _ => null,
                };
                if (value == null) continue;
                var at = output.FindIndex(p => p.Key == kv.Key);
                if (at >= 0) output[at] = new KeyValuePair<string, object>(kv.Key, value);
                else output.Add(new KeyValuePair<string, object>(kv.Key, value));
            }
            return output;
        }

        /// <summary>The traits as a JSON object.</summary>
        public static string TraitsJson(List<KeyValuePair<string, object>> traits)
        {
            var sb = new StringBuilder("{");
            for (var i = 0; i < traits.Count; i++)
            {
                if (i > 0) sb.Append(',');
                TraqioJson.WriteString(sb, traits[i].Key);
                sb.Append(':');
                TraqioJson.TryWrite(sb, traits[i].Value, 0);
            }
            return sb.Append('}').ToString();
        }

        /// <summary>
        /// An event's properties with the super-properties under them: the event's own
        /// win. Over the 4 KB cap, the event's own properties alone.
        /// </summary>
        public static string? WithSuperProps(IDictionary<string, object?>? own, List<KeyValuePair<string, object>> super)
        {
            var ownJson = CleanProps(own);
            if (super.Count == 0) return ownJson;
            var merged = new Dictionary<string, object?>();
            foreach (var kv in super) merged[kv.Key] = kv.Value;
            // The event's own properties only when they can travel at all.
            if (ownJson != null)
                foreach (var kv in own!) merged[kv.Key] = kv.Value;
            return CleanProps(merged) ?? ownJson;
        }

        /// <summary>The session this activity belongs to: the current one, touched, or a new one after 30 idle minutes.</summary>
        public static TraqioAnalyticsSession TouchSession(TraqioAnalyticsSession? current, long now, Func<string> newId)
        {
            if (current != null && !string.IsNullOrEmpty(current.Id) && now - current.Last <= SessionIdleMs && now >= current.Last - 60_000)
                return new TraqioAnalyticsSession(current.Id, Math.Max(now, current.Last));
            return new TraqioAnalyticsSession(newId(), now);
        }

        /// <summary>2xx → sent; 400 / 413 / 422 → refused (the same body is refused again: dropped); anything else → retry.</summary>
        public static TraqioAnalyticsOutcome OutcomeOf(long status) =>
            status >= 200 && status < 300 ? TraqioAnalyticsOutcome.Sent
            : status == 400 || status == 413 || status == 422 ? TraqioAnalyticsOutcome.Refused
            : TraqioAnalyticsOutcome.Retry;

        // ── groups (B2B accounts, HQ cmwux5jo) ──

        /// <summary>At most 5 group types held at once — a 6th new type is ignored.</summary>
        public const int MaxGroups = 5;
        public const int MaxGroupKey = 256;
        private static readonly Regex GroupType = new Regex(@"^[a-z][a-z0-9_]{0,29}$");

        /// <summary>A group type the server takes (<c>company</c>, <c>workspace</c>…), or null.</summary>
        public static string? CleanGroupType(string? type)
        {
            var t = type?.Trim();
            return t != null && GroupType.IsMatch(t) ? t : null;
        }

        /// <summary>A group key (the app's own account id), trimmed, 1–256 characters — or null.</summary>
        public static string? CleanGroupKey(string? key)
        {
            var k = key?.Trim();
            return string.IsNullOrEmpty(k) || k!.Length > MaxGroupKey ? null : k;
        }

        /// <summary>
        /// The groups after <c>type → key</c> is set, or null when the call is ignored:
        /// an invalid type or key, or a 6th new type (an existing type may change its key).
        /// The order of the input is kept.
        /// </summary>
        public static List<KeyValuePair<string, string>>? WithGroup(IReadOnlyList<KeyValuePair<string, string>> groups, string? type, string? key)
        {
            var t = CleanGroupType(type);
            var k = CleanGroupKey(key);
            if (t == null || k == null) return null;
            var output = new List<KeyValuePair<string, string>>(groups);
            var at = output.FindIndex(g => g.Key == t);
            if (at >= 0) output[at] = new KeyValuePair<string, string>(t, k);
            else if (output.Count >= MaxGroups) return null;
            else output.Add(new KeyValuePair<string, string>(t, k));
            return output;
        }

        /// <summary>
        /// Whether a <c>Group()</c> call queues a group entry: when the type's key changed,
        /// or when it brings traits — the same call at every launch sends nothing new.
        /// </summary>
        public static bool ShouldSendGroup(string? previousKey, string key, bool hasTraits) => previousKey != key || hasTraits;

        /// <summary>The <c>groups</c> field of an analytics event (<c>{"company":"acme"}</c>), or null when none is held.</summary>
        public static string? GroupsJson(IReadOnlyList<KeyValuePair<string, string>> groups)
        {
            if (groups.Count == 0) return null;
            var sb = new StringBuilder("{");
            for (var i = 0; i < groups.Count; i++)
            {
                if (i > 0) sb.Append(',');
                TraqioJson.WriteString(sb, groups[i].Key);
                sb.Append(':');
                TraqioJson.WriteString(sb, groups[i].Value);
            }
            return sb.Append('}').ToString();
        }

        /// <summary>
        /// A group entry: not an analytics row, it creates or updates the account's
        /// properties. Like an identify, it carries the current session id (or "").
        /// </summary>
        public static string GroupEntryJson(long ts, string sessionId, string type, string key,
            List<KeyValuePair<string, object>> set, List<KeyValuePair<string, object>> setOnce)
        {
            var sb = new StringBuilder("{\"kind\":\"group\",\"ts\":");
            sb.Append(ts.ToString(CultureInfo.InvariantCulture)).Append(",\"sessionId\":");
            TraqioJson.WriteString(sb, sessionId);
            sb.Append(",\"groupType\":");
            TraqioJson.WriteString(sb, type);
            sb.Append(",\"groupKey\":");
            TraqioJson.WriteString(sb, key);
            if (set.Count > 0) sb.Append(",\"set\":").Append(TraitsJson(set));
            if (setOnce.Count > 0) sb.Append(",\"setOnce\":").Append(TraitsJson(setOnce));
            return sb.Append('}').ToString();
        }

        // ── alias, reset, exposure (HQ cmwv9c16) ──

        public const int MaxUserId = 256;
        public const int MaxExposureText = 200;
        public const string ExposureEvent = "$exposure";

        /// <summary>A user id as the server takes it (alias.ts): trimmed, 1–256 characters — or null.</summary>
        public static string? CleanUserId(string? id)
        {
            var t = id?.Trim();
            return string.IsNullOrEmpty(t) || t!.Length > MaxUserId ? null : t;
        }

        /// <summary>
        /// An alias entry: <c>previousId</c> and <c>userId</c> are one person. Not an
        /// analytics row; like an identify, it carries the current session id (or "").
        /// </summary>
        public static string AliasEntryJson(long ts, string sessionId, string userId, string previousId)
        {
            var sb = new StringBuilder("{\"kind\":\"alias\",\"ts\":");
            sb.Append(ts.ToString(CultureInfo.InvariantCulture)).Append(",\"sessionId\":");
            TraqioJson.WriteString(sb, sessionId);
            sb.Append(",\"userId\":");
            TraqioJson.WriteString(sb, userId);
            sb.Append(",\"previousId\":");
            TraqioJson.WriteString(sb, previousId);
            return sb.Append('}').ToString();
        }

        /// <summary>
        /// <c>Exposure()</c>'s properties: <c>{ ...props, experiment, variant }</c> — the two
        /// named ones win over a prop of the same name — or null when the experiment or the
        /// variant is empty or over 200 characters. Props that would be dropped at capture
        /// (over 4 KB) give <c>{ experiment, variant }</c> alone.
        /// </summary>
        public static Dictionary<string, object?>? ExposureProps(string? experiment, string? variant, IDictionary<string, object?>? props)
        {
            var e = experiment?.Trim();
            var v = variant?.Trim();
            if (string.IsNullOrEmpty(e) || e!.Length > MaxExposureText || string.IsNullOrEmpty(v) || v!.Length > MaxExposureText) return null;
            var output = new Dictionary<string, object?>();
            if (props != null)
                foreach (var kv in props) output[kv.Key] = kv.Value;
            output["experiment"] = e;
            output["variant"] = v;
            // Props that cannot travel (over 4 KB, not JSON) would drop the whole set at
            // capture: an exposure never goes without its experiment, so they go instead.
            if (CleanProps(output) == null) return new Dictionary<string, object?> { ["experiment"] = e, ["variant"] = v };
            return output;
        }

        /// <summary>Entries (identify, group, alias) are not analytics rows: they carry their own ids and are never stamped by a reset.</summary>
        public static bool IsEntryJson(string eventJson) =>
            eventJson.StartsWith("{\"kind\":\"identify\"", StringComparison.Ordinal)
            || eventJson.StartsWith("{\"kind\":\"group\"", StringComparison.Ordinal)
            || eventJson.StartsWith("{\"kind\":\"alias\"", StringComparison.Ordinal);

        // A queued line stamped by Reset(): "@" + URL-escaped user id + "\t" + the event's
        // JSON. Device-side only — the event JSON alone travels. A JSON line starts with
        // "{", so an unstamped line is the event itself.

        /// <summary>The queued line of an event captured under <paramref name="userId"/>.</summary>
        public static string StampUser(string userId, string eventJson) => "@" + Uri.EscapeDataString(userId) + "\t" + eventJson;

        /// <summary>A queued line split into its stamp (null when none) and the event JSON that travels.</summary>
        public static KeyValuePair<string?, string> SplitStamp(string line)
        {
            if (line.Length == 0 || line[0] != '@') return new KeyValuePair<string?, string>(null, line);
            var tab = line.IndexOf('\t');
            if (tab < 0) return new KeyValuePair<string?, string>(null, line);
            string? user;
            try { user = Uri.UnescapeDataString(line.Substring(1, tab - 1)); } catch { user = null; }
            return new KeyValuePair<string?, string>(string.IsNullOrEmpty(user) ? null : user, line.Substring(tab + 1));
        }
    }

    public enum TraqioAnalyticsOutcome
    {
        Sent,
        Refused,
        Retry,
    }

    public sealed class TraqioAnalyticsSession
    {
        public string Id { get; }
        /// <summary>Last activity, epoch ms.</summary>
        public long Last { get; }

        public TraqioAnalyticsSession(string id, long last)
        {
            Id = id;
            Last = last;
        }

        public string Serialize() => Id + "|" + Last.ToString(CultureInfo.InvariantCulture);

        /// <summary>A persisted session, read back — anything malformed is no session.</summary>
        public static TraqioAnalyticsSession? Parse(string? raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            var bar = raw!.LastIndexOf('|');
            if (bar <= 0 || !long.TryParse(raw.Substring(bar + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var last)) return null;
            return new TraqioAnalyticsSession(raw.Substring(0, bar), last);
        }
    }

    /// <summary>
    /// The engine: queue, session, current screen and super-properties, persisted
    /// through the two delegates the SDK hands it (PlayerPrefs / Preferences). No
    /// timer and no network: the SDK's flush asks it for <see cref="NextBatch"/> and
    /// reports the HTTP status to <see cref="Settle"/>. Thread-safe.
    /// </summary>
    public sealed class TraqioAnalyticsEngine
    {
        public const string QueueKey = "traq_analytics_queue";
        public const string SessionKey = "traq_analytics_session";
        public const string SuperPropsKey = "traq_super_props";
        public const string GroupsKey = "traq_groups";

        private readonly Func<string, string?> _get;
        private readonly Action<string, string> _set;
        private readonly Func<long> _now;
        private readonly Func<string> _newId;
        private readonly object _lock = new object();
        private List<string>? _queue;
        private TraqioAnalyticsSession? _session;
        private bool _sessionRead;
        private List<KeyValuePair<string, object>>? _super;
        private List<KeyValuePair<string, string>>? _groups;
        private string? _currentScreen;

        public TraqioAnalyticsEngine(Func<string, string?> get, Action<string, string> set, Func<long> nowMs, Func<string> newId)
        {
            _get = get;
            _set = set;
            _now = nowMs;
            _newId = newId;
        }

        /// <summary>A custom event. False when the name is not one the server takes.</summary>
        public bool Capture(string? name, IDictionary<string, object?>? props)
        {
            var n = TraqioAnalyticsRules.CleanEventName(name);
            if (n == null) return false;
            lock (_lock)
            {
                var now = _now();
                var session = Touch(now);
                var sb = new StringBuilder("{\"kind\":\"custom\",\"name\":");
                TraqioJson.WriteString(sb, n);
                sb.Append(",\"ts\":").Append(now.ToString(CultureInfo.InvariantCulture)).Append(",\"sessionId\":");
                TraqioJson.WriteString(sb, session.Id);
                if (_currentScreen != null)
                {
                    sb.Append(",\"screen\":");
                    TraqioJson.WriteString(sb, _currentScreen);
                }
                var p = TraqioAnalyticsRules.WithSuperProps(props, Super());
                if (p != null) sb.Append(",\"props\":").Append(p);
                var g = TraqioAnalyticsRules.GroupsJson(HeldGroups());
                if (g != null) sb.Append(",\"groups\":").Append(g);
                Push(sb.Append('}').ToString());
                return true;
            }
        }

        /// <summary>A screen view. False when ignored: no name, or the screen already in view in this session.</summary>
        public bool Screen(string? name, IDictionary<string, object?>? props)
        {
            var s = TraqioAnalyticsRules.CleanScreenName(name);
            if (s == null) return false;
            lock (_lock)
            {
                var now = _now();
                var current = Session();
                var sameVisit = current != null && now - current.Last <= TraqioAnalyticsRules.SessionIdleMs;
                if (s == _currentScreen && sameVisit) return false;
                _currentScreen = s;
                var session = Touch(now);
                var sb = new StringBuilder("{\"kind\":\"pageview\",\"ts\":");
                sb.Append(now.ToString(CultureInfo.InvariantCulture)).Append(",\"sessionId\":");
                TraqioJson.WriteString(sb, session.Id);
                sb.Append(",\"screen\":");
                TraqioJson.WriteString(sb, s);
                var p = TraqioAnalyticsRules.WithSuperProps(props, Super());
                if (p != null) sb.Append(",\"props\":").Append(p);
                var g = TraqioAnalyticsRules.GroupsJson(HeldGroups());
                if (g != null) sb.Append(",\"groups\":").Append(g);
                Push(sb.Append('}').ToString());
                return true;
            }
        }

        /// <summary>
        /// A user's properties (`set` overwrite, `setOnce` written once). Queued only when
        /// a trait is left after cleaning. Never activity: the session is neither opened
        /// nor prolonged. The SDK sets its own user id beside it.
        /// </summary>
        public bool Identify(string? userId, IDictionary<string, object?>? traits, IDictionary<string, object?>? traitsOnce)
        {
            var id = userId?.Trim();
            if (string.IsNullOrEmpty(id)) return false;
            var set = TraqioAnalyticsRules.CleanTraits(traits);
            var setOnce = TraqioAnalyticsRules.CleanTraits(traitsOnce);
            if (set.Count == 0 && setOnce.Count == 0) return false;
            lock (_lock)
            {
                var sb = new StringBuilder("{\"kind\":\"identify\",\"ts\":");
                sb.Append(_now().ToString(CultureInfo.InvariantCulture)).Append(",\"sessionId\":");
                TraqioJson.WriteString(sb, Session()?.Id ?? "");
                sb.Append(",\"userId\":");
                TraqioJson.WriteString(sb, id!);
                if (set.Count > 0) sb.Append(",\"set\":").Append(TraqioAnalyticsRules.TraitsJson(set));
                if (setOnce.Count > 0) sb.Append(",\"setOnce\":").Append(TraqioAnalyticsRules.TraitsJson(setOnce));
                Push(sb.Append('}').ToString());
                return true;
            }
        }

        /// <summary>Super-properties: added to every later custom event and screen view, kept across launches.</summary>
        public void Register(IDictionary<string, object?>? props)
        {
            lock (_lock)
            {
                var merged = Super().Select(kv => new KeyValuePair<string, object?>(kv.Key, kv.Value)).ToList();
                foreach (var kv in TraqioAnalyticsRules.CleanTraits(props))
                {
                    var at = merged.FindIndex(p => p.Key == kv.Key);
                    if (at >= 0) merged[at] = new KeyValuePair<string, object?>(kv.Key, kv.Value);
                    else merged.Add(new KeyValuePair<string, object?>(kv.Key, kv.Value));
                }
                _super = TraqioAnalyticsRules.CleanTraits(merged);
                SaveSuper();
            }
        }

        public void Unregister(string? key)
        {
            if (key == null) return;
            lock (_lock)
            {
                var sup = Super();
                if (sup.RemoveAll(kv => kv.Key == key) > 0) SaveSuper();
            }
        }

        /// <summary>
        /// The account (B2B) the user belongs to for this type — <c>company</c> → their
        /// account id: every later custom event and screen view carries it, kept across
        /// launches. A group entry is queued when the key changed or traits are given.
        /// False when nothing was queued (invalid type/key, a 6th type, nothing new).
        /// </summary>
        public bool Group(string? groupType, string? groupKey, IDictionary<string, object?>? traits = null, IDictionary<string, object?>? traitsOnce = null)
        {
            lock (_lock)
            {
                var current = HeldGroups();
                var next = TraqioAnalyticsRules.WithGroup(current, groupType, groupKey);
                if (next == null) return false;
                var type = TraqioAnalyticsRules.CleanGroupType(groupType)!;
                var key = TraqioAnalyticsRules.CleanGroupKey(groupKey)!;
                var previous = current.Where(g => g.Key == type).Select(g => g.Value).FirstOrDefault();
                if (previous != key)
                {
                    _groups = next;
                    SaveGroups();
                }
                var set = TraqioAnalyticsRules.CleanTraits(traits);
                var setOnce = TraqioAnalyticsRules.CleanTraits(traitsOnce);
                if (!TraqioAnalyticsRules.ShouldSendGroup(previous, key, set.Count > 0 || setOnce.Count > 0)) return false;
                // Never activity, like an identify: the session is neither opened nor prolonged.
                Push(TraqioAnalyticsRules.GroupEntryJson(_now(), Session()?.Id ?? "", type, key, set, setOnce));
                return true;
            }
        }

        /// <summary>Forget every group (sign-out): later events carry none.</summary>
        public void ResetGroups()
        {
            lock (_lock)
            {
                _groups = new List<KeyValuePair<string, string>>();
                SaveGroups();
            }
        }

        /// <summary>The groups <see cref="Group"/> set (type → key) — a copy.</summary>
        public Dictionary<string, string> Groups()
        {
            lock (_lock) return HeldGroups().ToDictionary(g => g.Key, g => g.Value);
        }

        /// <summary>
        /// <paramref name="previousId"/> (a guest id, a pre-sign-up id) is the same person
        /// as <paramref name="currentUserId"/>: one alias entry. Never activity, like an
        /// identify. False when ignored: no current user, an invalid previous id, or the
        /// current one.
        /// </summary>
        public bool Alias(string? currentUserId, string? previousId)
        {
            var user = TraqioAnalyticsRules.CleanUserId(currentUserId);
            var prev = TraqioAnalyticsRules.CleanUserId(previousId);
            if (user == null || prev == null || prev == user) return false;
            lock (_lock)
            {
                Push(TraqioAnalyticsRules.AliasEntryJson(_now(), Session()?.Id ?? "", user, prev));
                return true;
            }
        }

        /// <summary>
        /// Sign-out: forget the super-properties, the groups and the current screen, and
        /// end the session (the next event opens a new one). What is still queued was
        /// captured under <paramref name="signedOutUserId"/> and keeps it: each analytics
        /// event without a stamp gets one, persisted with the queue.
        /// </summary>
        public void Reset(string? signedOutUserId)
        {
            var user = signedOutUserId?.Trim();
            lock (_lock)
            {
                var q = Queue();
                if (!string.IsNullOrEmpty(user))
                {
                    for (var i = 0; i < q.Count; i++)
                    {
                        var split = TraqioAnalyticsRules.SplitStamp(q[i]);
                        if (split.Key == null && !TraqioAnalyticsRules.IsEntryJson(split.Value)) q[i] = TraqioAnalyticsRules.StampUser(user!, split.Value);
                    }
                    SaveQueue();
                }
                _super = new List<KeyValuePair<string, object>>();
                SaveSuper();
                _groups = new List<KeyValuePair<string, string>>();
                SaveGroups();
                _currentScreen = null;
                _session = null;
                _sessionRead = true;
                // An empty value reads back as no session (TraqioAnalyticsSession.Parse).
                Safe(() => _set(SessionKey, ""));
            }
        }

        /// <summary>
        /// An experiment exposure: <c>$exposure { ...props, experiment, variant }</c>.
        /// False when the experiment or the variant is empty or over 200 characters.
        /// </summary>
        public bool Exposure(string? experiment, string? variant, IDictionary<string, object?>? props = null)
        {
            var p = TraqioAnalyticsRules.ExposureProps(experiment, variant, props);
            return p != null && Capture(TraqioAnalyticsRules.ExposureEvent, p);
        }

        /// <summary>
        /// An error: <c>$error</c> (<c>kind: "error"</c> on the wire) with the properties the
        /// error rules built — a <c>message</c> is required (HQ cmxs8rtr, TraqioErrors.cs in
        /// packages/sdk-maui). <paramref name="ts"/> = the error's own instant: a crash from
        /// an earlier run lands in the session it ended (a future or missing one = now).
        /// </summary>
        public bool Error(IDictionary<string, object?>? props, long? ts = null)
        {
            if (props == null || !(props.TryGetValue("message", out var m) && m is string s && s.Trim().Length > 0)) return false;
            lock (_lock)
            {
                var now = _now();
                var at = ts.HasValue && ts.Value > 0 && ts.Value <= now ? ts.Value : now;
                var p = TraqioAnalyticsRules.WithSuperProps(props, Super());
                if (p == null) return false;
                var session = Touch(at);
                var sb = new StringBuilder("{\"kind\":\"error\",\"ts\":");
                sb.Append(at.ToString(CultureInfo.InvariantCulture)).Append(",\"sessionId\":");
                TraqioJson.WriteString(sb, session.Id);
                if (_currentScreen != null && at == now)
                {
                    sb.Append(",\"screen\":");
                    TraqioJson.WriteString(sb, _currentScreen);
                }
                sb.Append(",\"props\":").Append(p);
                var g = TraqioAnalyticsRules.GroupsJson(HeldGroups());
                if (g != null) sb.Append(",\"groups\":").Append(g);
                Push(sb.Append('}').ToString());
                return true;
            }
        }

        /// <summary>The super-properties <see cref="Register"/> set — a copy.</summary>
        public Dictionary<string, object> SuperProperties()
        {
            lock (_lock) return Super().ToDictionary(kv => kv.Key, kv => kv.Value);
        }

        /// <summary>The queued events as they travel (without a reset's stamp), oldest first — a copy.</summary>
        public List<string> Pending()
        {
            lock (_lock) return Queue().Select(l => TraqioAnalyticsRules.SplitStamp(l).Value).ToList();
        }

        /// <summary>
        /// The next request body (at most 50 events) and how many events it carries, or
        /// null when the queue is empty. ONE user per batch: the leading events captured
        /// under the same user (a reset's stamp, else <paramref name="userId"/>), which is
        /// the batch's <c>userId</c>; entries ride with any batch. `debug` is the SDK
        /// post's business, like on its other routes.
        /// </summary>
        public TraqioAnalyticsBatch? NextBatch(string sdkKey, string anonymousId, string? userId, string platform)
        {
            lock (_lock)
            {
                var q = Queue();
                if (q.Count == 0) return null;
                var current = string.IsNullOrEmpty(userId) ? null : userId;
                var batch = new List<string>();
                string? batchUser = null;
                var userFixed = false;
                foreach (var line in q)
                {
                    if (batch.Count >= TraqioAnalyticsRules.MaxBatch) break;
                    var split = TraqioAnalyticsRules.SplitStamp(line);
                    if (!TraqioAnalyticsRules.IsEntryJson(split.Value))
                    {
                        var who = split.Key ?? current;
                        if (!userFixed)
                        {
                            batchUser = who;
                            userFixed = true;
                        }
                        else if (who != batchUser) break;
                    }
                    batch.Add(split.Value);
                }
                userId = userFixed ? batchUser : current;
                var sb = new StringBuilder("{\"sdkKey\":");
                TraqioJson.WriteString(sb, sdkKey);
                sb.Append(",\"anonymousId\":");
                TraqioJson.WriteString(sb, anonymousId);
                if (!string.IsNullOrEmpty(userId))
                {
                    sb.Append(",\"userId\":");
                    TraqioJson.WriteString(sb, userId!);
                }
                sb.Append(",\"platform\":");
                TraqioJson.WriteString(sb, platform);
                sb.Append(",\"events\":[").Append(string.Join(",", batch)).Append("]}");
                return new TraqioAnalyticsBatch(sb.ToString(), batch.Count);
            }
        }

        /// <summary>What the server answered a batch: sent or refused → dropped; else kept. True when the flush may go on.</summary>
        public bool Settle(TraqioAnalyticsBatch batch, long status)
        {
            var outcome = TraqioAnalyticsRules.OutcomeOf(status);
            if (outcome == TraqioAnalyticsOutcome.Retry) return false;
            lock (_lock)
            {
                var q = Queue();
                q.RemoveRange(0, Math.Min(batch.Count, q.Count));
                SaveQueue();
            }
            return true;
        }

        private TraqioAnalyticsSession Touch(long now)
        {
            _session = TraqioAnalyticsRules.TouchSession(Session(), now, _newId);
            Safe(() => _set(SessionKey, _session.Serialize()));
            return _session;
        }

        private TraqioAnalyticsSession? Session()
        {
            if (!_sessionRead)
            {
                _sessionRead = true;
                _session ??= TraqioAnalyticsSession.Parse(SafeGet(SessionKey));
            }
            return _session;
        }

        private List<string> Queue()
        {
            if (_queue != null) return _queue;
            var raw = SafeGet(QueueKey);
            _queue = string.IsNullOrEmpty(raw) ? new List<string>() : raw!.Split('\n').Where(l => l.Length > 0).ToList();
            return _queue;
        }

        private void Push(string eventJson)
        {
            var q = Queue();
            q.Add(eventJson);
            if (q.Count > TraqioAnalyticsRules.MaxQueue) q.RemoveRange(0, q.Count - TraqioAnalyticsRules.MaxQueue);
            SaveQueue();
        }

        // Event JSON never holds a raw newline (TraqioJson escapes it), so one per line.
        private void SaveQueue() => Safe(() => _set(QueueKey, string.Join("\n", _queue ?? new List<string>())));

        // Super-properties persisted one per line: key \t type \t value (text URL-escaped).
        private List<KeyValuePair<string, object>> Super()
        {
            if (_super != null) return _super;
            var read = new List<KeyValuePair<string, object?>>();
            var raw = SafeGet(SuperPropsKey);
            if (!string.IsNullOrEmpty(raw))
            {
                foreach (var line in raw!.Split('\n'))
                {
                    var parts = line.Split('\t');
                    if (parts.Length != 3) continue;
                    object? v = parts[1] switch
                    {
                        "s" => Uri.UnescapeDataString(parts[2]),
                        "b" => parts[2] == "true",
                        "n" => double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : (object?)null,
                        _ => null,
                    };
                    if (v != null) read.Add(new KeyValuePair<string, object?>(parts[0], v));
                }
            }
            _super = TraqioAnalyticsRules.CleanTraits(read);
            return _super;
        }

        private void SaveSuper()
        {
            var lines = (_super ?? new List<KeyValuePair<string, object>>()).Select(kv =>
                kv.Value is string s ? kv.Key + "\ts\t" + Uri.EscapeDataString(s)
                : kv.Value is bool b ? kv.Key + "\tb\t" + (b ? "true" : "false")
                : kv.Key + "\tn\t" + Convert.ToDouble(kv.Value, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture));
            Safe(() => _set(SuperPropsKey, string.Join("\n", lines)));
        }

        // Groups persisted one per line: type \t key (URL-escaped). Read back through the
        // same rules, so a tampered store never yields an invalid pair or a 6th type.
        private List<KeyValuePair<string, string>> HeldGroups()
        {
            if (_groups != null) return _groups;
            var read = new List<KeyValuePair<string, string>>();
            var raw = SafeGet(GroupsKey);
            if (!string.IsNullOrEmpty(raw))
            {
                foreach (var line in raw!.Split('\n'))
                {
                    var parts = line.Split('\t');
                    if (parts.Length != 2) continue;
                    string key;
                    try { key = Uri.UnescapeDataString(parts[1]); } catch { continue; }
                    read = TraqioAnalyticsRules.WithGroup(read, parts[0], key) ?? read;
                }
            }
            _groups = read;
            return _groups;
        }

        private void SaveGroups()
        {
            var lines = (_groups ?? new List<KeyValuePair<string, string>>()).Select(g => g.Key + "\t" + Uri.EscapeDataString(g.Value));
            Safe(() => _set(GroupsKey, string.Join("\n", lines)));
        }

        private string? SafeGet(string key)
        {
            try { return _get(key); } catch { return null; }
        }

        // Storage full / unavailable: the in-memory state still flushes this run.
        private static void Safe(Action write)
        {
            try { write(); } catch { /* kept in memory */ }
        }
    }

    public sealed class TraqioAnalyticsBatch
    {
        public string Body { get; }
        public int Count { get; }

        public TraqioAnalyticsBatch(string body, int count)
        {
            Body = body;
            Count = count;
        }
    }

    /// <summary>A minimal JSON writer: Unity has no System.Text.Json, and JsonUtility cannot write a dictionary.</summary>
    public static class TraqioJson
    {
        private const int MaxDepth = 32;

        /// <summary>False when the value holds something JSON cannot carry (or nests past 32 levels).</summary>
        public static bool TryWrite(StringBuilder sb, object? value, int depth)
        {
            if (depth > MaxDepth) return false;
            switch (value)
            {
                case null:
                    sb.Append("null");
                    return true;
                case string s:
                    WriteString(sb, s);
                    return true;
                case bool b:
                    sb.Append(b ? "true" : "false");
                    return true;
                case char c:
                    WriteString(sb, c.ToString());
                    return true;
                case double d:
                    // JSON.stringify writes NaN and ±Infinity as null — so does this.
                    sb.Append(double.IsNaN(d) || double.IsInfinity(d) ? "null" : d.ToString("R", CultureInfo.InvariantCulture));
                    return true;
                case float f:
                    sb.Append(float.IsNaN(f) || float.IsInfinity(f) ? "null" : ((double)f).ToString("R", CultureInfo.InvariantCulture));
                    return true;
                case decimal m:
                    sb.Append(m.ToString(CultureInfo.InvariantCulture));
                    return true;
                case int or long or short or byte or sbyte or uint or ulong or ushort:
                    sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                    return true;
                case DateTime dt:
                    WriteString(sb, dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
                    return true;
                case DateTimeOffset dto:
                    WriteString(sb, dto.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
                    return true;
                case IDictionary dict:
                {
                    sb.Append('{');
                    var first = true;
                    foreach (DictionaryEntry e in dict)
                    {
                        if (!(e.Key is string k)) return false;
                        if (!first) sb.Append(',');
                        first = false;
                        WriteString(sb, k);
                        sb.Append(':');
                        if (!TryWrite(sb, e.Value, depth + 1)) return false;
                    }
                    sb.Append('}');
                    return true;
                }
                case IEnumerable list:
                {
                    sb.Append('[');
                    var first = true;
                    foreach (var item in list)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        if (!TryWrite(sb, item, depth + 1)) return false;
                    }
                    sb.Append(']');
                    return true;
                }
                default:
                    return false;
            }
        }

        public static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20 || c == (char)0x2028 || c == (char)0x2029) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
