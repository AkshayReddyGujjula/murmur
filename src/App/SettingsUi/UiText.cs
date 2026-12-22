using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

namespace Murmur.App.SettingsUi
{
    // One setting as the user reads it. Texts.txt holds them all, build.mjs embeds that file.
    internal sealed class SettingText
    {
        internal string Label = "", Hint, What = "", Good, Bad, Tip;
        internal readonly List<KeyValuePair<string, string>> Options = new List<KeyValuePair<string, string>>();
    }

    internal static class UiText
    {
        private static Dictionary<string, SettingText> settings;
        private static Dictionary<string, string> single;

        internal static SettingText Of(string id)
        {
            Load();
            SettingText text;
            if (!settings.TryGetValue(id, out text)) throw new KeyNotFoundException("No text for the setting " + id);
            return text;
        }

        internal static IEnumerable<string> Ids { get { Load(); return settings.Keys; } }

        // Pairs after the key fill in {name}: Say("teach.step2.title", "word", "Claude").
        internal static string Say(string key, params string[] values)
        {
            Load();
            string text;
            if (!single.TryGetValue(key, out text)) throw new KeyNotFoundException("No text for " + key);
            for (int i = 0; i + 1 < values.Length; i += 2) text = text.Replace("{" + values[i] + "}", values[i + 1]);
            return text;
        }

        internal static string Read(string resource)
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
            {
                if (stream == null) throw new InvalidOperationException(resource + " is missing from this build.");
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8)) return reader.ReadToEnd();
            }
        }

        private static void Load()
        {
            if (settings != null) return;
            Dictionary<string, SettingText> found = new Dictionary<string, SettingText>(StringComparer.Ordinal);
            single = new Dictionary<string, string>(StringComparer.Ordinal);
            SettingText current = null;
            foreach (string raw in Read("Murmur.Texts").Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == ';') continue;
                if (line[0] == '[')
                {
                    string id = line.Substring(1, line.Length - 2);
                    current = id == "say" ? null : new SettingText();
                    if (current != null) found.Add(id, current);
                    continue;
                }
                int at = line.IndexOf(" = ", StringComparison.Ordinal);
                if (at < 0) throw new InvalidDataException("Texts.txt: " + line);
                string key = line.Substring(0, at), value = line.Substring(at + 3);
                if (current == null) single.Add(key, value);
                else if (key == "label") current.Label = value;
                else if (key == "hint") current.Hint = value;
                else if (key == "what") current.What = value;
                else if (key == "good") current.Good = value;
                else if (key == "bad") current.Bad = value;
                else if (key == "tip") current.Tip = value;
                else if (key.StartsWith("option.", StringComparison.Ordinal)) current.Options.Add(new KeyValuePair<string, string>(key.Substring(7), value));
                else throw new InvalidDataException("Texts.txt: " + line);
            }
            settings = found;
        }
    }
}
