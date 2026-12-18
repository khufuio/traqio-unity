using System.Text.RegularExpressions;

namespace Traqio.Editor
{
    /// <summary>
    /// The text edits TraqioAndroidBuild applies to the Gradle project Unity generates.
    /// Pure string → string and free of UnityEngine/UnityEditor, so it is unit-tested
    /// with plain dotnet (Tests~) — Unity itself has no CI here (it needs a licence).
    /// Every edit is idempotent: a host that already declared the same thing by hand,
    /// as the docs used to ask, is left unchanged.
    /// </summary>
    internal static class TraqioGradlePatch
    {
        internal const string ReferrerDependency = "com.android.installreferrer:installreferrer:2.2";

        // A top-level `dependencies {` — the indented one inside `buildscript` is the
        // Gradle plugin classpath, not the module's runtime dependencies.
        private static readonly Regex TopLevelDependencies = new Regex(@"^dependencies\s*\{[^\n]*\n", RegexOptions.Multiline);

        /// <summary>unityLibrary/build.gradle: the Install Referrer library on the runtime classpath.</summary>
        public static string AddReferrerDependency(string gradle)
        {
            if (gradle.Contains("com.android.installreferrer:installreferrer")) return gradle;
            var line = "    implementation '" + ReferrerDependency + "' // added by the Traqio SDK\n";
            var match = TopLevelDependencies.Match(gradle);
            if (match.Success) return gradle.Insert(match.Index + match.Length, line);
            return gradle.TrimEnd() + "\n\ndependencies {\n" + line + "}\n";
        }

        /// <summary>
        /// unityLibrary/src/main/AndroidManifest.xml: since Android 11, an app only sees
        /// the packages it declares; without the Play Store here, an app Play did not
        /// install itself cannot bind the Install Referrer service. Returns the manifest
        /// unchanged when it has no closing tag to anchor on.
        /// </summary>
        public static string AddPlayStoreQueries(string manifest)
        {
            if (manifest.Contains("com.android.vending")) return manifest;
            var end = manifest.LastIndexOf("</manifest>", System.StringComparison.Ordinal);
            if (end < 0) return manifest;
            const string queries =
                "  <!-- added by the Traqio SDK: lets the Install Referrer client see Google Play -->\n" +
                "  <queries>\n" +
                "    <package android:name=\"com.android.vending\" />\n" +
                "    <intent>\n" +
                "      <action android:name=\"com.google.android.finsky.BIND_GET_INSTALL_REFERRER_SERVICE\" />\n" +
                "    </intent>\n" +
                "  </queries>\n";
            return manifest.Insert(end, queries);
        }

        /// <summary>The Meta apps whose Install Referrer content providers the SDK queries.</summary>
        internal static readonly string[] MetaPackages = { "com.facebook.katana", "com.instagram.android", "com.facebook.lite" };

        /// <summary>
        /// unityLibrary/src/main/AndroidManifest.xml: the Facebook, Instagram and Facebook
        /// Lite apps in &lt;queries&gt;, as https://developers.facebook.com/docs/app-ads/meta-install-referrer
        /// asks — without them Android 11+ hides the apps, their Install Referrer providers
        /// resolve to nothing, and Meta's view-through installs read organic. Only the
        /// packages not already declared are added.
        /// </summary>
        public static string AddMetaQueries(string manifest)
        {
            var missing = new System.Collections.Generic.List<string>();
            foreach (var pkg in MetaPackages)
                if (!manifest.Contains("\"" + pkg + "\"")) missing.Add(pkg);
            if (missing.Count == 0) return manifest;
            var end = manifest.LastIndexOf("</manifest>", System.StringComparison.Ordinal);
            if (end < 0) return manifest;
            var queries = "  <!-- added by the Traqio SDK: Meta's Install Referrer providers -->\n  <queries>\n";
            foreach (var pkg in missing) queries += "    <package android:name=\"" + pkg + "\" />\n";
            queries += "  </queries>\n";
            return manifest.Insert(end, queries);
        }

        /// <summary>
        /// unityLibrary/proguard-unity.txt: the SDK reaches the library through JNI by
        /// class name only (AndroidJavaClass / AndroidJavaProxy), which R8 cannot see —
        /// a minified build would strip it and every install would read organic.
        /// </summary>
        public static string AddKeepRule(string proguard)
        {
            const string rule = "-keep class com.android.installreferrer.** { *; }";
            if (proguard.Contains(rule)) return proguard;
            var sep = proguard.Length == 0 || proguard.EndsWith("\n") ? "" : "\n";
            return proguard + sep + "# added by the Traqio SDK\n" + rule + "\n";
        }

        /// <summary>
        /// captureCrashes (HQ cmxs8rtu): the Unity side reaches Plugins/Android/TraqioCrashReporter.java
        /// through JNI only, which R8 cannot see — kept, or a minified build drops it and the
        /// capture silently does nothing.
        /// </summary>
        public static string AddCrashKeepRule(string proguard)
        {
            const string rule = "-keep class app.traqio.unity.** { *; }";
            if (proguard.Contains(rule)) return proguard;
            var sep = proguard.Length == 0 || proguard.EndsWith("\n") ? "" : "\n";
            return proguard + sep + "# added by the Traqio SDK\n" + rule + "\n";
        }
    }
}
