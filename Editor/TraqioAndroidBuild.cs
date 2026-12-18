// UnityEditor.Android only exists with Android build support installed, which is
// also what defines UNITY_ANDROID when Android is the build target.
#if UNITY_ANDROID
using System;
using System.IO;
using UnityEditor.Android;
using UnityEngine;

namespace Traqio.Editor
{
    /// <summary>
    /// Declares, in the Gradle project Unity generates, what the SDK's Install Referrer
    /// read needs at runtime: the library, the Play Store in &lt;queries&gt;, and a keep
    /// rule. Before this the host had to add them to custom templates by hand, and a
    /// missing one failed silently — every Android install reported organic.
    /// Done after generation rather than with templates or EDM4U so it works with no
    /// custom template and no extra package.
    /// </summary>
    internal class TraqioAndroidBuild : IPostGenerateGradleAndroidProject
    {
        public int callbackOrder => 0;

        /// <param name="path">The unityLibrary module of the generated Gradle project.</param>
        public void OnPostGenerateGradleAndroidProject(string path)
        {
            Patch(Path.Combine(path, "build.gradle"), TraqioGradlePatch.AddReferrerDependency, true);
            Patch(Path.Combine(path, "src", "main", "AndroidManifest.xml"), TraqioGradlePatch.AddPlayStoreQueries, true);
            Patch(Path.Combine(path, "src", "main", "AndroidManifest.xml"), TraqioGradlePatch.AddMetaQueries, true);
            // Only read when minification is on; older layouts may not have it.
            Patch(Path.Combine(path, "proguard-unity.txt"), TraqioGradlePatch.AddKeepRule, false);
            Patch(Path.Combine(path, "proguard-unity.txt"), TraqioGradlePatch.AddCrashKeepRule, false);
        }

        private static void Patch(string file, Func<string, string> edit, bool required)
        {
            if (!File.Exists(file))
            {
                if (required)
                    Debug.LogWarning("[Traqio] " + file + " not found: Android installs will be reported organic. See https://traqio.app/docs/sdks/unity");
                return;
            }
            var before = File.ReadAllText(file);
            var after = edit(before);
            if (after == before) return;
            File.WriteAllText(file, after);
        }
    }
}
#endif
