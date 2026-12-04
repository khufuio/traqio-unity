using System.Text;

namespace Traqio
{
    /// <summary>
    /// The two fields that let the server key a purchase on the STORE's transaction id
    /// (HQ cmuf0i3q). Same rule as @traqio/core <c>track()</c>: with a transaction id, the
    /// event goes out with <c>transactionId</c> + <c>store</c>, and the server files it under
    /// the same <c>tq1_</c> key RevenueCat / App Store Server Notifications / Play RTDN produce
    /// for that transaction (apps/api/src/revenuecat/revenue-key.ts#sdkEventId).
    /// Same rule as packages/sdk-maui/TraqioRevenueKey.cs.
    /// </summary>
    public static class TraqioRevenueKey
    {
        /// <summary><c>app_store</c> on iOS, <c>play_store</c> on Android.</summary>
        public static string DefaultStore(string platform)
        {
            switch (platform)
            {
                case "ios": return "app_store";
                case "android": return "play_store";
                default: return null;
            }
        }

        /// <summary><c>,"transactionId":…,"store":…</c> to append inside the event's JSON
        /// object, or "" when there is no transaction id.</summary>
        public static string JsonFields(string transactionId, string store, string platform)
        {
            var id = transactionId == null ? "" : transactionId.Trim();
            if (id.Length == 0) return "";
            var st = store == null ? null : store.Trim();
            if (string.IsNullOrEmpty(st)) st = DefaultStore(platform);
            var sb = new StringBuilder();
            sb.Append(",\"transactionId\":\"").Append(Esc(id)).Append('"');
            if (st != null) sb.Append(",\"store\":\"").Append(Esc(st)).Append('"');
            return sb.ToString();
        }

        private static string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }
}
