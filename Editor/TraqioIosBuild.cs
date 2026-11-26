// UnityEditor.iOS.Xcode only exists with iOS build support installed, which is also
// what defines UNITY_IOS when iOS is the build target.
#if UNITY_IOS
using System.IO;
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEditor.iOS.Xcode;
using UnityEngine;

namespace Traqio.Editor
{
    /// <summary>
    /// Declares Traqio as the game's SKAdNetwork report endpoint in the Info.plist of
    /// the Xcode project Unity generates (HQ cmwed1gh). Without
    /// NSAdvertisingAttributionReportEndpoint iOS never sends Traqio a copy of the
    /// game's postbacks, so the SDK's SKAdNetwork registration would measure nothing.
    /// Apple takes the ORIGIN only and POSTs to
    /// /.well-known/skadnetwork/report-attribution/ on it. A value the project already
    /// sets is kept: Apple takes one endpoint, and it is the game's choice.
    /// </summary>
    internal static class TraqioIosBuild
    {
        internal const string Key = "NSAdvertisingAttributionReportEndpoint";
        internal const string Endpoint = "https://api.traqio.app";

        [PostProcessBuild]
        public static void OnPostprocessBuild(BuildTarget target, string path)
        {
            if (target != BuildTarget.iOS) return;
            var plistPath = Path.Combine(path, "Info.plist");
            if (!File.Exists(plistPath))
            {
                Debug.LogWarning("[Traqio] " + plistPath + " not found: add " + Key + " = " + Endpoint + " by hand. See https://traqio.app/docs/sdks/unity");
                return;
            }
            var plist = new PlistDocument();
            plist.ReadFromFile(plistPath);
            if (plist.root.values.ContainsKey(Key)) return;
            plist.root.SetString(Key, Endpoint);
            plist.WriteToFile(plistPath);
        }
    }
}
#endif
