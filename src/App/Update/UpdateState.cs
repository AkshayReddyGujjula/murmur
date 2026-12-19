using System;
using System.IO;
using System.Text;
using Murmur.App.Core;

namespace Murmur.App.Update
{
    // <data>\app\update.ini. Settings writes AutoCheck and the tray writes AvailableVersion; each
    // re-reads the file before changing its own key.
    internal sealed class UpdateState
    {
        public bool AutoCheck = true;
        public string AvailableVersion = "";   // the newest version the user was already told about

        public static UpdateState Load(string path)
        {
            UpdateState state = new UpdateState();
            try
            {
                if (!File.Exists(path)) return state;
                foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
                {
                    int equals = line.IndexOf('=');
                    if (equals <= 0) continue;
                    string key = line.Substring(0, equals).Trim(), value = line.Substring(equals + 1).Trim();
                    if (key == "AutoCheck") state.AutoCheck = value != "0";
                    else if (key == "AvailableVersion") state.AvailableVersion = value;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return state;
        }

        // False when the change could not be saved.
        public static bool Change(string path, Action<UpdateState> change)
        {
            try
            {
                UpdateState state = Load(path);
                change(state);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllLines(temp, new[] { "AutoCheck=" + (state.AutoCheck ? "1" : "0"), "AvailableVersion=" + state.AvailableVersion }, new UTF8Encoding(false));
                try { AtomicFile.ReplaceWithRetry(temp, path); }
                finally { File.Delete(temp); } // gone already unless the replace failed
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
