using System;
using Murmur.App.Core;

namespace Murmur.App.Settings
{
    // The tray owns history.dat: it keeps the list in memory and rewrites the whole file on
    // every take, so a direct write from this process would be undone by the next take. This
    // window therefore only reads the file, and asks the tray (SendMessageTimeout) to delete
    // or clear. Only when no tray is running does it edit the file itself.
    internal static class HistoryOps
    {
        public static string Clear(string path)
        {
            bool? done = SettingsIpc.Send(SettingsIpc.HistoryClear, IntPtr.Zero);
            if (done == true) return null;
            if (done == false) return "Murmur couldn't clear the history.";
            if (SettingsIpc.FindTray() != IntPtr.Zero) return "Murmur didn't respond. Try again in a moment.";
            new TranscriptHistory(path, 200).Clear();
            return null;
        }

        public static string Delete(string path, long ticks)
        {
            bool? done = SettingsIpc.Send(SettingsIpc.HistoryDelete, new IntPtr(ticks));
            if (done == true) return null;
            if (done == false) return "That transcript is no longer in the history.";
            if (SettingsIpc.FindTray() != IntPtr.Zero) return "Murmur didn't respond. Try again in a moment.";
            return new TranscriptHistory(path, 200).Remove(ticks) ? null : "That transcript is no longer in the history.";
        }
    }
}
