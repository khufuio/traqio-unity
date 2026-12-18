using Traqio.Editor;

// What Unity 2021.3 generates for unityLibrary (trimmed): the fixture each patch
// has to land in.
const string Gradle = """
    apply plugin: 'com.android.library'

    dependencies {
        implementation fileTree(dir: 'libs', include: ['*.jar'])
    }

    android {
        compileSdkVersion 33
    }
    """;

const string GradleWithBuildscript = """
    buildscript {
        dependencies {
            classpath 'com.android.tools.build:gradle:4.0.1'
        }
    }
    apply plugin: 'com.android.library'
    dependencies {
        implementation fileTree(dir: 'libs', include: ['*.jar'])
    }
    """;

const string Manifest = """
    <?xml version="1.0" encoding="utf-8"?>
    <manifest xmlns:android="http://schemas.android.com/apk/res/android" package="com.unity3d.player">
      <application>
        <activity android:name="com.unity3d.player.UnityPlayerActivity" />
      </application>
    </manifest>
    """;

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine((ok ? "ok   " : "FAIL ") + name);
    if (!ok) failures++;
}
int Count(string s, string needle) => s.Split(needle).Length - 1;

var gradle = TraqioGradlePatch.AddReferrerDependency(Gradle);
Check("dependency lands inside the module's dependencies block",
    gradle.Contains("dependencies {\n    implementation 'com.android.installreferrer:installreferrer:2.2'"));
Check("dependency patch is idempotent", TraqioGradlePatch.AddReferrerDependency(gradle) == gradle);

var withBuildscript = TraqioGradlePatch.AddReferrerDependency(GradleWithBuildscript);
Check("dependency never lands in the buildscript classpath",
    withBuildscript.IndexOf("installreferrer") > withBuildscript.IndexOf("apply plugin"));

var byHand = Gradle.Replace("include: ['*.jar'])", "include: ['*.jar'])\n    implementation 'com.android.installreferrer:installreferrer:2.1'");
Check("a dependency the host declared by hand is left alone", TraqioGradlePatch.AddReferrerDependency(byHand) == byHand);

var bare = TraqioGradlePatch.AddReferrerDependency("apply plugin: 'com.android.library'\n");
Check("a build file without a dependencies block gets one",
    bare.EndsWith("dependencies {\n    implementation 'com.android.installreferrer:installreferrer:2.2' // added by the Traqio SDK\n}\n"));

var crlf = TraqioGradlePatch.AddReferrerDependency(Gradle.Replace("\n", "\r\n"));
Check("CRLF build files are patched once", Count(crlf, "installreferrer:2.2") == 1);

var manifest = TraqioGradlePatch.AddPlayStoreQueries(Manifest);
Check("queries land as a direct child of <manifest>",
    manifest.IndexOf("<queries>") > manifest.IndexOf("</application>") && manifest.IndexOf("<queries>") < manifest.IndexOf("</manifest>"));
Check("queries name the Play Store and the referrer service",
    manifest.Contains("<package android:name=\"com.android.vending\" />") && manifest.Contains("BIND_GET_INSTALL_REFERRER_SERVICE"));
Check("queries patch is idempotent", TraqioGradlePatch.AddPlayStoreQueries(manifest) == manifest);
Check("a manifest without a closing tag is left alone", TraqioGradlePatch.AddPlayStoreQueries("<manifest>") == "<manifest>");

// ── Meta Install Referrer (todo cmwy39da) ──
var meta = TraqioGradlePatch.AddMetaQueries(manifest);
Check("Meta queries name Facebook, Instagram and Facebook Lite",
    meta.Contains("<package android:name=\"com.facebook.katana\" />") && meta.Contains("<package android:name=\"com.instagram.android\" />")
    && meta.Contains("<package android:name=\"com.facebook.lite\" />") && meta.TrimEnd().EndsWith("</manifest>"));
Check("Meta queries patch is idempotent", TraqioGradlePatch.AddMetaQueries(meta) == meta);
var oneByHand = TraqioGradlePatch.AddMetaQueries(Manifest.Replace("</manifest>", "<queries><package android:name=\"com.facebook.katana\" /></queries></manifest>"));
Check("a Meta package the host declared is not added twice",
    Count(oneByHand, "com.facebook.katana") == 1 && oneByHand.Contains("com.instagram.android"));
Check("Meta app id: digits kept, fb prefix stripped, junk refused",
    Traqio.TraqioMetaReferrerRules.NormalizeAppId(" 1234567890 ") == "1234567890" && Traqio.TraqioMetaReferrerRules.NormalizeAppId("fb1234") == "1234"
    && Traqio.TraqioMetaReferrerRules.NormalizeAppId("@string/facebook_app_id") == null && Traqio.TraqioMetaReferrerRules.NormalizeAppId(null) == null);
Check("Meta provider URI is content://<authority>/<app id>",
    Traqio.TraqioMetaReferrerRules.ProviderUri(Traqio.TraqioMetaReferrerRules.Authorities[1], "42") == "content://com.instagram.contentprovider.InstallReferrerProvider/42"
    && string.Join(",", Traqio.TraqioMetaReferrerRules.ProviderNames) == "facebook,instagram,facebook_lite");
Check("no Meta answer → no field", Traqio.TraqioMetaReferrerRules.InstallField(new Traqio.TraqioMetaReferrerEntry[0]) == "");
Check("Meta answers → the install's metaInstallReferrers array, referrer escaped",
    Traqio.TraqioMetaReferrerRules.InstallField(new[] { new Traqio.TraqioMetaReferrerEntry("facebook", "{\"a\":1}", 0, 1764150000) })
    == ",\"metaInstallReferrers\":[{\"provider\":\"facebook\",\"installReferrer\":\"{\\\"a\\\":1}\",\"isCt\":0,\"actualTimestamp\":1764150000}]");

var keep = TraqioGradlePatch.AddKeepRule("-keep class com.unity3d.** { *; }");
Check("keep rule is appended on its own line", keep.Contains("{ *; }\n# added by the Traqio SDK\n-keep class com.android.installreferrer.** { *; }\n"));
Check("keep rule is idempotent", TraqioGradlePatch.AddKeepRule(keep) == keep);

// ── ad revenue (HQ cmwfo9pd) ──
Check("AdMob precision index maps to the server's names",
    Traqio.TraqioAdRules.PrecisionOf(1) == "estimated" && Traqio.TraqioAdRules.PrecisionOf(3) == "precise" && Traqio.TraqioAdRules.PrecisionOf(7) == "unknown");
Check("a MAX banner keeps its 21 micros",
    Traqio.TraqioAdRules.MaxImpressionJson(0.000021, "exact", "u", "BANNER", "AppLovin", 1, "i")
    == "{\"impressionId\":\"i\",\"valueMicros\":21,\"currency\":\"USD\",\"precision\":\"precise\",\"adUnitId\":\"u\",\"adFormat\":\"banner\",\"adSourceName\":\"AppLovin\",\"ts\":1}");
Check("MAX's -1 is skipped, not a zero", Traqio.TraqioAdRules.MaxImpressionJson(-1, null, null, null, null, 1, "i") == null);
Check("an AdMob paid event with no currency is not billable", Traqio.TraqioAdRules.ImpressionJson(10, "", null, null, null, null, 1, "i") == null);
Check("one source per batch", Traqio.TraqioAdRules.NextBatchSize(new[] { "admob", "admob", "applovin_max" }) == 2
    && Traqio.TraqioAdRules.NextBatchSize(Enumerable.Repeat("admob", 250).ToList()) == 100);

var maxSeen = new List<string>();
var subscribed = Traqio.TraqioAdRules.SubscribeMax(maxSeen.Add, () => "id", () => 5);
Check("subscribes to every MAX format's static revenue event", subscribed == 5);
MaxSdkCallbacks.Interstitial.Raise("max-unit", new MaxSdkBase.AdInfo { Revenue = 0.0123, RevenuePrecision = "exact", AdFormat = "INTER", NetworkName = "AppLovin" });
Check("a MAX revenue event becomes one USD impression",
    maxSeen.Count == 1 && maxSeen[0].Contains("\"valueMicros\":12300") && maxSeen[0].Contains("\"adFormat\":\"interstitial\"") && maxSeen[0].Contains("\"adUnitId\":\"max-unit\""));
Check("the game's own MAX handler still runs", MaxSdkCallbacks.Interstitial.GameHandlerCalls == 1);

var adMobSeen = new List<string>();
var interstitial = new GoogleMobileAds.Api.InterstitialAd();
Check("watches a GoogleMobileAds ad's OnAdPaid", Traqio.TraqioAdRules.WatchAdMob(interstitial, adMobSeen.Add, () => "id", () => 5));
interstitial.Pay(new GoogleMobileAds.Api.AdValue { Value = 4182, CurrencyCode = "EUR", Precision = GoogleMobileAds.Api.AdValue.PrecisionType.Estimated });
Check("an AdMob paid event becomes one impression",
    adMobSeen.Count == 1 && adMobSeen[0].Contains("\"valueMicros\":4182") && adMobSeen[0].Contains("\"precision\":\"estimated\"")
    && adMobSeen[0].Contains("\"adFormat\":\"interstitial\"") && adMobSeen[0].Contains("\"adUnitId\":\"ca-app-pub-1/2\"")
    && adMobSeen[0].Contains("\"adSourceName\":\"AdMob Network\""));
Check("an object without OnAdPaid is refused", !Traqio.TraqioAdRules.WatchAdMob(new object(), adMobSeen.Add, () => "id", () => 5));

Check("watching the same ad twice still reports each impression once",
    Traqio.TraqioAdRules.WatchAdMob(interstitial, adMobSeen.Add, () => "id", () => 5) && Pay(interstitial) == 1);
int Pay(GoogleMobileAds.Api.InterstitialAd ad)
{
    var before = adMobSeen.Count;
    ad.Pay(new GoogleMobileAds.Api.AdValue { Value = 10, CurrencyCode = "USD", Precision = GoogleMobileAds.Api.AdValue.PrecisionType.Estimated });
    return adMobSeen.Count - before;
}
Check("a captured impression is tagged auto", adMobSeen[0].Contains("\"origin\":\"auto\"") && maxSeen[0].Contains("\"origin\":\"auto\""));

// ── no double counting (HQ cmwfq3ij) ──
var warnings = new List<string>();
var gate = new Traqio.TraqioAdRevenueGate(warnings.Add);
Check("manual calls pass while nothing is captured", gate.AllowsManual(Traqio.TraqioAdRevenueGate.AdMob, "TrackAdRevenue") && warnings.Count == 0);
gate.Arm(Traqio.TraqioAdRevenueGate.AppLovinMax);
Check("a captured network refuses its manual calls",
    !gate.AllowsManual(Traqio.TraqioAdRevenueGate.AppLovinMax, "TrackMaxAdRevenue") && !gate.AllowsManual(Traqio.TraqioAdRevenueGate.AppLovinMax, "TrackMaxAdRevenue"));
Check("the other network stays manual", gate.AllowsManual(Traqio.TraqioAdRevenueGate.AdMob, "TrackAdRevenue"));
Check("one warning, saying what was ignored",
    warnings.Count == 1 && warnings[0].Contains("adRevenue.applovinMax is on: manual TrackMaxAdRevenue() ignored"));

// ── store transaction id on Track (HQ cmuf0i3q), same rule as @traqio/core ──
Check("Track: no transaction id adds nothing",
    Traqio.TraqioRevenueKey.JsonFields(null, null, "ios") == "" && Traqio.TraqioRevenueKey.JsonFields("  ", "app_store", "android") == "");
Check("Track: the store defaults to the platform's own",
    Traqio.TraqioRevenueKey.JsonFields(" 2000000123 ", null, "ios") == ",\"transactionId\":\"2000000123\",\"store\":\"app_store\""
    && Traqio.TraqioRevenueKey.JsonFields("GPA.1", " ", "android") == ",\"transactionId\":\"GPA.1\",\"store\":\"play_store\"");
Check("Track: an explicit store wins, and the id is escaped",
    Traqio.TraqioRevenueKey.JsonFields("a\"1", "amazon", "android") == ",\"transactionId\":\"a\\\"1\",\"store\":\"amazon\"");

// ── environment (HQ cmxl5bfn), same rules as @traqio/core ──
string Env(Traqio.TraqioDetectedEnvironment? e) => e == null ? "detect" : e.Environment + "/" + e.Signal;
Check("environment beats debug, which beats the detection",
    Env(Traqio.TraqioEnvironmentRules.Chosen("sandbox", false)) == "sandbox/override" && Env(Traqio.TraqioEnvironmentRules.Chosen(null, false)) == "production/override"
    && Env(Traqio.TraqioEnvironmentRules.Chosen(null, true)) == "debug/override" && Env(Traqio.TraqioEnvironmentRules.Chosen(null, null)) == "detect");
Check("an unknown environment is ignored",
    Env(Traqio.TraqioEnvironmentRules.Chosen("staging", null)) == "detect" && Env(Traqio.TraqioEnvironmentRules.Chosen("staging", true)) == "debug/override");
Check("the receipt name: TestFlight, the App Store, nothing",
    Env(Traqio.TraqioEnvironmentRules.FromReceipt("sandboxReceipt")) == "sandbox/receipt" && Env(Traqio.TraqioEnvironmentRules.FromReceipt("receipt")) == "production/receipt"
    && Env(Traqio.TraqioEnvironmentRules.FromReceipt(null)) == "production/none");
Check("an emulator is recognised, a Pixel and an unreadable device are not",
    Traqio.TraqioEnvironmentRules.IsEmulator("google/sdk_gphone64_x86_64/emu64xa:15/AE3A/1:user/dev-keys", "sdk_gphone64_x86_64", "ranchu", "sdk_gphone64_x86_64")
    && !Traqio.TraqioEnvironmentRules.IsEmulator("google/tokay/tokay:16/BP2A/1:user/release-keys", "Pixel 9", "tokay", "tokay")
    && !Traqio.TraqioEnvironmentRules.IsEmulator(null, null, null, null));
Check("a production body says so, without the debug flag",
    Traqio.TraqioEnvironmentRules.WithFields("{\"sdkKey\":\"k\"}", Traqio.TraqioDetectedEnvironment.Production)
    == "{\"sdkKey\":\"k\",\"appEnvironment\":\"production\",\"environmentSignal\":\"none\"}");
Check("a Test body carries the debug flag, and the ad body keeps its own environment",
    Traqio.TraqioEnvironmentRules.WithFields("{\"environment\":\"TEST\"}", new Traqio.TraqioDetectedEnvironment("sandbox", "test_lab"))
    == "{\"environment\":\"TEST\",\"appEnvironment\":\"sandbox\",\"environmentSignal\":\"test_lab\",\"debug\":true}");

AnalyticsTests.Run(Check);
ErrorTests.Run(Check);

// ── captureCrashes (HQ cmxs8rtu): the Java reporter is reached through JNI only ──
var crashKeep = TraqioGradlePatch.AddCrashKeepRule(keep);
Check("crash keep rule is appended beside the referrer one",
    crashKeep.Contains("-keep class com.android.installreferrer.** { *; }") && crashKeep.EndsWith("# added by the Traqio SDK\n-keep class app.traqio.unity.** { *; }\n"));
Check("crash keep rule is idempotent", TraqioGradlePatch.AddCrashKeepRule(crashKeep) == crashKeep);

Console.WriteLine(failures == 0 ? "all passed" : failures + " failed");
return failures == 0 ? 0 : 1;
