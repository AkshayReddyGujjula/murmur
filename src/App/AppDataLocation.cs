using System;
using System.IO;
using System.Reflection;

namespace Murmur.App
{
    internal static class AppDataLocation
    {
        internal static string Resolve(string executableDirectory, string configuredPath)
        {
            if (String.IsNullOrWhiteSpace(configuredPath)) return Path.Combine(executableDirectory, "data");
            string path = configuredPath.Trim();
            if (path.IndexOf('\n') >= 0 || path.IndexOf('\r') >= 0 || !Path.IsPathRooted(path))
                throw new IOException("Murmur's data-location.txt must contain one absolute directory path.");
            return Path.GetFullPath(path);
        }

        internal static string Root
        {
            get
            {
                string folder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                return Resolve(folder, ReadConfiguredPath(folder));
            }
        }

        internal static string TextRulesPath
        {
            get
            {
                string folder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                string configuredPath = ReadConfiguredPath(folder);
                string root = Resolve(folder, configuredPath);
                if (String.IsNullOrWhiteSpace(configuredPath) &&
                    String.Equals(folder, SelfInstall.InstallDirectory, StringComparison.OrdinalIgnoreCase))
                    root = folder;
                return Path.Combine(root, "text-rules.json");
            }
        }

        private static string ReadConfiguredPath(string folder)
        {
            string location = Path.Combine(folder, "data-location.txt");
            return File.Exists(location) ? File.ReadAllText(location) : null;
        }
    }
}
