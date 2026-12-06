using System;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;

namespace RaftQoL
{
    // Shared by both loaders: Plugin.cs is the BepInEx entry, rml/Plugin.Rml.cs the RaftModLoader one.
    public partial class Plugin
    {
        public const string Guid = "raft-qol";
        public const string Name = "Raft QoL";
        public const string Version = "0.1.1";

        // Auto-stamped by RaftQoL.csproj (e.g. "b53.3e0744b"); empty under RML runtime source builds.
        public static readonly string Build = ReadBuild();
        public static string DisplayVersion => string.IsNullOrEmpty(Build) ? Version : $"{Version}+{Build}";

        internal static ManualLogSource Log;
        // Outlives the loader's entry object (see Plugin.cs).
        internal static ConfigFile ModConfig;

        private static string ReadBuild()
        {
            foreach (var attr in typeof(Plugin).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            {
                if (string.Equals(attr.Key, "RaftQoL.Build", StringComparison.Ordinal) && !string.IsNullOrEmpty(attr.Value))
                    return attr.Value;
            }
            return "";
        }
    }
}
