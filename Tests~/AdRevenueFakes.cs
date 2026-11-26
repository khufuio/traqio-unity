// Stand-ins with the exact shape of the two ad plugins' public API, so the
// reflective readers in Runtime/TraqioAdRevenue.cs are exercised as they would be
// in a game: AppLovin MAX Unity 8.x (MaxSdkCallbacks.cs, MaxSdkBase.cs) and
// GoogleMobileAds Unity 9+/11.x (Api/InterstitialAd.cs, Api/Core/AdValue.cs).

public class MaxSdkBase
{
    public class AdInfo
    {
        public string AdUnitIdentifier { get; set; } = "";
        public string AdFormat { get; set; } = "";
        public string NetworkName { get; set; } = "";
        public double Revenue { get; set; }
        public string RevenuePrecision { get; set; } = "";
    }
}

public static class MaxSdkCallbacks
{
    private static void Fire(System.Action<string, MaxSdkBase.AdInfo>? ev, string unit, MaxSdkBase.AdInfo info) => ev?.Invoke(unit, info);

    public static class Interstitial
    {
        public static int GameHandlerCalls;
        public static event System.Action<string, MaxSdkBase.AdInfo>? OnAdRevenuePaidEvent;
        static Interstitial() { OnAdRevenuePaidEvent += (_, _) => GameHandlerCalls++; }
        public static void Raise(string unit, MaxSdkBase.AdInfo info) => Fire(OnAdRevenuePaidEvent, unit, info);
    }

    public static class Rewarded { public static event System.Action<string, MaxSdkBase.AdInfo>? OnAdRevenuePaidEvent; public static void Raise(string u, MaxSdkBase.AdInfo i) => Fire(OnAdRevenuePaidEvent, u, i); }
    public static class AppOpen { public static event System.Action<string, MaxSdkBase.AdInfo>? OnAdRevenuePaidEvent; public static void Raise(string u, MaxSdkBase.AdInfo i) => Fire(OnAdRevenuePaidEvent, u, i); }
    public static class Banner { public static event System.Action<string, MaxSdkBase.AdInfo>? OnAdRevenuePaidEvent; public static void Raise(string u, MaxSdkBase.AdInfo i) => Fire(OnAdRevenuePaidEvent, u, i); }
    public static class MRec { public static event System.Action<string, MaxSdkBase.AdInfo>? OnAdRevenuePaidEvent; public static void Raise(string u, MaxSdkBase.AdInfo i) => Fire(OnAdRevenuePaidEvent, u, i); }
}

namespace GoogleMobileAds.Api
{
    public class AdValue
    {
        public enum PrecisionType { Unknown = 0, Estimated = 1, PublisherProvided = 2, Precise = 3 }
        public PrecisionType Precision { get; set; }
        public long Value { get; set; }
        public string CurrencyCode { get; set; } = "";
    }

    public class AdapterResponseInfo
    {
        public string AdSourceName { get; set; } = "AdMob Network";
    }

    public class ResponseInfo
    {
        public AdapterResponseInfo GetLoadedAdapterResponseInfo() => new AdapterResponseInfo();
    }

    public class InterstitialAd
    {
        public event System.Action<AdValue>? OnAdPaid;
        public string GetAdUnitID() => "ca-app-pub-1/2";
        public ResponseInfo GetResponseInfo() => new ResponseInfo();
        public void Pay(AdValue value) => OnAdPaid?.Invoke(value);
    }
}
