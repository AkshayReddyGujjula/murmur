using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Murmur.App.Core;
using Murmur.App.Settings;

namespace Murmur.App.SettingsUi
{
    // The files behind the Settings window. Every control saves as it changes: the file is read again,
    // the one change is applied, saved atomically and the tray is told to reload. So a change the tray
    // makes from its own menu is never overwritten.
    internal sealed class SettingsStore
    {
        internal readonly string DataDirectory, SettingsPath, HistoryPath, StatsPath, ExecutablePath;
        internal string TextRulesPath;
        internal AppSettings Current { get; private set; }
        private DateTime stamp;

        internal SettingsStore(string dataDirectory)
        {
            DataDirectory = dataDirectory;
            SettingsPath = Path.Combine(dataDirectory, "settings.ini");
            HistoryPath = Path.Combine(dataDirectory, "history.dat");
            StatsPath = Path.Combine(dataDirectory, "stats.dat");
            TextRulesPath = AppDataLocation.TextRulesPath;
            ExecutablePath = Assembly.GetExecutingAssembly().Location;
            stamp = Stamp(SettingsPath);
            Current = AppSettings.Load(SettingsPath);
        }

        // Null when it was saved.
        internal string Update(Action<AppSettings> change)
        {
            try
            {
                AppSettings fresh = AppSettings.Load(SettingsPath);
                change(fresh);
                fresh.Save(SettingsPath);
                Current = fresh;
                stamp = Stamp(SettingsPath);
            }
            catch (Exception error) { return "Couldn't save settings: " + error.Message; }
            NotifyTray();
            return null;
        }

        internal void NotifyTray() { SettingsIpc.Post(SettingsIpc.SettingsChanged, IntPtr.Zero); }

        // True when the tray (or anything else) changed the file since it was read here.
        internal bool ReloadIfChanged()
        {
            DateTime now = Stamp(SettingsPath);
            if (now == stamp) return false;
            Current = AppSettings.Load(SettingsPath);
            stamp = now;
            return true;
        }

        internal static DateTime Stamp(string path)
        {
            try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue; }
            catch (Exception) { return DateTime.MinValue; }
        }
    }
}
