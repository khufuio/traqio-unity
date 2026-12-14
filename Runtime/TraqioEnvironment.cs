using System;

namespace Traqio
{
    /// <summary>The environment this app reports and the signal that says so (HQ cmxl5bfn,
    /// docs/MEASUREMENT_TRUTH.md §1.12). <c>production</c> is the product's Live mode;
    /// <c>sandbox</c> and <c>debug</c> are its Test mode.</summary>
    internal sealed class TraqioDetectedEnvironment
    {
        public static readonly TraqioDetectedEnvironment Production = new TraqioDetectedEnvironment("production", "none");

        public TraqioDetectedEnvironment(string environment, string signal)
        {
            Environment = environment;
            Signal = signal;
        }

        public string Environment { get; }
        public string Signal { get; }
        public bool IsDebug => Environment != "production";
    }

    /// <summary>The pure half of the detection — the same rules as @traqio/core. Same file as
    /// packages/sdk-maui/TraqioEnvironment.cs.</summary>
    internal static class TraqioEnvironmentRules
    {
        /// <summary>The app's own choice, <paramref name="environment"/> before
        /// <paramref name="debug"/>; null = detect. An unknown name is ignored.</summary>
        public static TraqioDetectedEnvironment Chosen(string environment, bool? debug)
        {
            if (environment == "production" || environment == "sandbox" || environment == "debug")
                return new TraqioDetectedEnvironment(environment, "override");
            if (debug.HasValue) return new TraqioDetectedEnvironment(debug.Value ? "debug" : "production", "override");
            return null;
        }

        /// <summary>iOS: the App Store receipt's file name, <c>sandboxReceipt</c> outside the
        /// App Store. StoreKit's AppTransaction would answer first, but that API is
        /// Swift-only: out of reach from C# and Objective-C.</summary>
        public static TraqioDetectedEnvironment FromReceipt(string name)
        {
            if (name == "sandboxReceipt") return new TraqioDetectedEnvironment("sandbox", "receipt");
            if (name == "receipt") return new TraqioDetectedEnvironment("production", "receipt");
            return TraqioDetectedEnvironment.Production;
        }

        /// <summary>android.os.Build values no shipping device carries: a false positive takes
        /// a real user out of the Live reports.</summary>
        public static bool IsEmulator(string fingerprint, string model, string hardware, string product)
        {
            fingerprint = fingerprint ?? "";
            model = model ?? "";
            product = product ?? "";
            return fingerprint.StartsWith("generic", StringComparison.Ordinal) || fingerprint.Contains("emulator") || fingerprint.Contains("sdk_gphone")
                || model.Contains("Emulator") || model.Contains("Android SDK built for")
                || hardware == "goldfish" || hardware == "ranchu"
                || product == "sdk" || product == "google_sdk" || product.StartsWith("sdk_", StringComparison.Ordinal)
                || product.Contains("emulator") || product.Contains("simulator");
        }

        /// <summary><paramref name="json"/> (a JSON object) with the environment appended.
        /// <c>appEnvironment</c>, because the ad revenue body has its own <c>environment</c>;
        /// <c>debug</c> only in Test mode, what a server from before the three environments reads.</summary>
        public static string WithFields(string json, TraqioDetectedEnvironment detected) =>
            json.Substring(0, json.Length - 1)
            + ",\"appEnvironment\":\"" + detected.Environment + "\",\"environmentSignal\":\"" + detected.Signal + "\""
            + (detected.IsDebug ? ",\"debug\":true}" : "}");
    }
}
