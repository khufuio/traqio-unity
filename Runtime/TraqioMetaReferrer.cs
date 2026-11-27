using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
#if UNITY_ANDROID && !UNITY_EDITOR
using UnityEngine;
#endif

namespace Traqio
{
    /// <summary>One answer of a Meta Install Referrer content provider, as read on the device.</summary>
    public struct TraqioMetaReferrerEntry
    {
        public string Provider;
        public string InstallReferrer;
        public int IsCt;
        public long ActualTimestamp;

        public TraqioMetaReferrerEntry(string provider, string installReferrer, int isCt, long actualTimestamp)
        {
            Provider = provider;
            InstallReferrer = installReferrer;
            IsCt = isCt;
            ActualTimestamp = actualTimestamp;
        }
    }

    /// <summary>
    /// Meta's own Install Referrer (todo cmwy39da): the content providers the Facebook,
    /// Instagram and Facebook Lite apps expose, which name the Meta ad a user CLICKED or
    /// VIEWED before installing — view-through and cross-session clicks the Play
    /// referrer cannot carry. Source: https://developers.facebook.com/docs/app-ads/meta-install-referrer
    /// (minimum app versions: Facebook v428, Instagram v296, Facebook Lite v411).
    ///
    /// The payload stays encrypted on the device: the server opens it with the app's
    /// « Install Referrer Decryption Key » (apps/api/src/ingest/meta-install-referrer.ts).
    /// These rules are free of UnityEngine so Tests~ runs them on plain dotnet.
    /// </summary>
    public static class TraqioMetaReferrerRules
    {
        /// <summary>Authorities, in the order Meta's sample checks them.</summary>
        public static readonly string[] Authorities =
        {
            "com.facebook.katana.provider.InstallReferrerProvider",
            "com.instagram.contentprovider.InstallReferrerProvider",
            "com.facebook.lite.provider.InstallReferrerProvider",
        };

        /// <summary>The wire name of each authority above, same index.</summary>
        public static readonly string[] ProviderNames = { "facebook", "instagram", "facebook_lite" };

        /// <summary>The columns Meta's sample queries.</summary>
        public static readonly string[] Projection = { "install_referrer", "is_ct", "actual_timestamp" };

        /// <summary>Manifest meta-data the Facebook SDK reads the app id from — the fallback when none is configured.</summary>
        public const string ManifestKey = "com.facebook.sdk.ApplicationId";

        /// <summary>The Facebook app id as the provider URI wants it (digits), or null. A leading "fb" is stripped.</summary>
        public static string NormalizeAppId(string raw)
        {
            var s = (raw ?? "").Trim();
            if (s.StartsWith("fb", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
            if (s.Length == 0 || s.Length > 32) return null;
            foreach (var ch in s) if (ch < '0' || ch > '9') return null;
            return s;
        }

        /// <summary>`content://&lt;authority&gt;/&lt;FB_APP_ID&gt;`, as in Meta's sample.</summary>
        public static string ProviderUri(string authority, string appId) => "content://" + authority + "/" + appId;

        /// <summary>The install body's `,"metaInstallReferrers":[…]` fragment, or "" when no provider answered.</summary>
        public static string InstallField(IEnumerable<TraqioMetaReferrerEntry> entries)
        {
            var sb = new StringBuilder();
            if (entries != null)
            {
                foreach (var e in entries)
                {
                    if (string.IsNullOrWhiteSpace(e.InstallReferrer) || e.Provider == null) continue;
                    sb.Append(sb.Length == 0 ? "" : ",")
                      .Append("{\"provider\":\"").Append(JsonEscape(e.Provider))
                      .Append("\",\"installReferrer\":\"").Append(JsonEscape(e.InstallReferrer))
                      .Append("\",\"isCt\":").Append(e.IsCt == 1 ? 1 : 0)
                      .Append(",\"actualTimestamp\":").Append(e.ActualTimestamp.ToString(CultureInfo.InvariantCulture))
                      .Append('}');
                }
            }
            return sb.Length == 0 ? "" : ",\"metaInstallReferrers\":[" + sb + "]";
        }

        /// <summary>A full JSON string escape: the referrer is Meta's serialized object, quotes and all.</summary>
        public static string JsonEscape(string s)
        {
            var sb = new StringBuilder((s ?? "").Length + 16);
            foreach (var ch in s ?? "")
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(ch);
                        break;
                }
            }
            return sb.ToString();
        }
    }

#if UNITY_ANDROID && !UNITY_EDITOR
    /// <summary>
    /// The device half, through JNI. `ContentResolver.query` is called with an explicit
    /// signature (AndroidJNI) because its three null arguments give AndroidJavaObject's
    /// reflective overload lookup nothing to match on. Runs on a worker thread, attached
    /// to the JVM for the duration.
    /// </summary>
    internal static class TraqioMetaReferrerReader
    {
        private const string QuerySig =
            "(Landroid/net/Uri;[Ljava/lang/String;Ljava/lang/String;[Ljava/lang/String;Ljava/lang/String;)Landroid/database/Cursor;";

        /// <summary>Never throws: no Meta app, an old one, or a provider that refuses = no entry.</summary>
        public static List<TraqioMetaReferrerEntry> Read(string configuredAppId)
        {
            var found = new List<TraqioMetaReferrerEntry>();
            AndroidJNI.AttachCurrentThread();
            try
            {
                using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                using (var activity = player.GetStatic<AndroidJavaObject>("currentActivity"))
                using (var ctx = activity.Call<AndroidJavaObject>("getApplicationContext"))
                using (var pm = ctx.Call<AndroidJavaObject>("getPackageManager"))
                using (var resolver = ctx.Call<AndroidJavaObject>("getContentResolver"))
                {
                    var appId = TraqioMetaReferrerRules.NormalizeAppId(configuredAppId)
                        ?? TraqioMetaReferrerRules.NormalizeAppId(ManifestAppId(ctx, pm));
                    if (appId == null) return found;
                    for (var i = 0; i < TraqioMetaReferrerRules.Authorities.Length; i++)
                    {
                        var entry = Query(pm, resolver, TraqioMetaReferrerRules.Authorities[i], TraqioMetaReferrerRules.ProviderNames[i], appId);
                        if (entry.HasValue) found.Add(entry.Value);
                    }
                }
            }
            catch { /* no Meta attribution on this device */ }
            finally { AndroidJNI.DetachCurrentThread(); }
            return found;
        }

        private static TraqioMetaReferrerEntry? Query(AndroidJavaObject pm, AndroidJavaObject resolver, string authority, string provider, string appId)
        {
            var projection = IntPtr.Zero;
            var cls = IntPtr.Zero;
            var raw = IntPtr.Zero;
            try
            {
                using (var info = pm.Call<AndroidJavaObject>("resolveContentProvider", authority, 0))
                    if (info == null) return null;
                using (var uriClass = new AndroidJavaClass("android.net.Uri"))
                using (var uri = uriClass.CallStatic<AndroidJavaObject>("parse", TraqioMetaReferrerRules.ProviderUri(authority, appId)))
                {
                    cls = AndroidJNI.GetObjectClass(resolver.GetRawObject());
                    var mid = AndroidJNI.GetMethodID(cls, "query", QuerySig);
                    projection = AndroidJNIHelper.ConvertToJNIArray(TraqioMetaReferrerRules.Projection);
                    var args = new jvalue[5];
                    args[0].l = uri.GetRawObject();
                    args[1].l = projection;
                    args[2].l = IntPtr.Zero;
                    args[3].l = IntPtr.Zero;
                    args[4].l = IntPtr.Zero;
                    raw = AndroidJNI.CallObjectMethod(resolver.GetRawObject(), mid, args);
                    if (AndroidJNI.ExceptionOccurred() != IntPtr.Zero)
                    {
                        AndroidJNI.ExceptionClear();
                        return null;
                    }
                }
                if (raw == IntPtr.Zero) return null;
                // The Cursor stays a raw JNI reference: Unity's AndroidJavaObject(IntPtr)
                // constructor is internal, so it cannot wrap an object JNI handed back.
                return ReadCursor(raw, provider);
            }
            catch
            {
                return null;
            }
            finally
            {
                if (raw != IntPtr.Zero) AndroidJNI.DeleteLocalRef(raw);
                if (projection != IntPtr.Zero) AndroidJNI.DeleteLocalRef(projection);
                if (cls != IntPtr.Zero) AndroidJNI.DeleteLocalRef(cls);
            }
        }

        private static TraqioMetaReferrerEntry? ReadCursor(IntPtr cursor, string provider)
        {
            var cls = AndroidJNI.GetObjectClass(cursor);
            try
            {
                var moveToFirst = AndroidJNI.GetMethodID(cls, "moveToFirst", "()Z");
                var getColumnIndex = AndroidJNI.GetMethodID(cls, "getColumnIndex", "(Ljava/lang/String;)I");
                var getString = AndroidJNI.GetMethodID(cls, "getString", "(I)Ljava/lang/String;");
                var getInt = AndroidJNI.GetMethodID(cls, "getInt", "(I)I");
                var getLong = AndroidJNI.GetMethodID(cls, "getLong", "(I)J");
                try
                {
                    var hasRow = AndroidJNI.CallBooleanMethod(cursor, moveToFirst, new jvalue[0]);
                    if (Failed() || !hasRow) return null;
                    var referrerCol = new jvalue[1];
                    referrerCol[0].i = ColumnIndex(cursor, getColumnIndex, "install_referrer");
                    var referrer = AndroidJNI.CallStringMethod(cursor, getString, referrerCol);
                    if (Failed() || string.IsNullOrWhiteSpace(referrer)) return null;
                    var isCtCol = new jvalue[1];
                    isCtCol[0].i = ColumnIndex(cursor, getColumnIndex, "is_ct");
                    var isCt = AndroidJNI.CallIntMethod(cursor, getInt, isCtCol);
                    var tsCol = new jvalue[1];
                    tsCol[0].i = ColumnIndex(cursor, getColumnIndex, "actual_timestamp");
                    var ts = AndroidJNI.CallLongMethod(cursor, getLong, tsCol);
                    if (Failed()) return null;
                    return new TraqioMetaReferrerEntry(provider, referrer, isCt, ts);
                }
                finally
                {
                    AndroidJNI.CallVoidMethod(cursor, AndroidJNI.GetMethodID(cls, "close", "()V"), new jvalue[0]);
                    Failed();
                }
            }
            finally { AndroidJNI.DeleteLocalRef(cls); }
        }

        private static int ColumnIndex(IntPtr cursor, IntPtr getColumnIndex, string column)
        {
            var name = AndroidJNI.NewStringUTF(column);
            try
            {
                var args = new jvalue[1];
                args[0].l = name;
                var index = AndroidJNI.CallIntMethod(cursor, getColumnIndex, args);
                return Failed() ? -1 : index;
            }
            finally { AndroidJNI.DeleteLocalRef(name); }
        }

        /// <summary>Clears a pending Java exception so the next JNI call is legal; true when there was one.</summary>
        private static bool Failed()
        {
            if (AndroidJNI.ExceptionOccurred() == IntPtr.Zero) return false;
            AndroidJNI.ExceptionClear();
            return true;
        }

        private static string ManifestAppId(AndroidJavaObject ctx, AndroidJavaObject pm)
        {
            try
            {
                const int GetMetaData = 128; // PackageManager.GET_META_DATA
                using (var info = pm.Call<AndroidJavaObject>("getApplicationInfo", ctx.Call<string>("getPackageName"), GetMetaData))
                using (var bundle = info?.Get<AndroidJavaObject>("metaData"))
                using (var value = bundle?.Call<AndroidJavaObject>("get", TraqioMetaReferrerRules.ManifestKey))
                    return value?.Call<string>("toString");
            }
            catch
            {
                return null;
            }
        }
    }
#endif
}
