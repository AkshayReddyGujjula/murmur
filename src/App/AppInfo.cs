using System;
using System.IO;
using System.Reflection;

namespace Murmur.App
{
    internal static class AppInfo
    {
        internal const string RepositoryUrl = "https://github.com/AkshayReddyGujjula/murmur";
        internal const string LatestReleaseUrl = RepositoryUrl + "/releases/latest";

        // build.mjs embeds the VERSION file; test builds and older builds say so instead.
        internal static string Version()
        {
            try
            {
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Murmur.VERSION"))
                {
                    if (stream == null) return "(development build)";
                    using (StreamReader reader = new StreamReader(stream)) return reader.ReadToEnd().Trim();
                }
            }
            catch (Exception) { return "(development build)"; }
        }
    }
}
