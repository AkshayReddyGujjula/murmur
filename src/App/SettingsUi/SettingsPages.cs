using System;
using System.Collections.Generic;

namespace Murmur.App.SettingsUi
{
    // The names Murmur.exe --settings <name> accepts, and where each one leads. No WPF in here: the
    // tray uses it too. The names of the pages before 0.5.0 still open the right place.
    internal static class SettingsPages
    {
        internal static readonly string[] Titles = { "Home", "Dictation", "My words", "Meetings", "Files", "History", "Advanced" };
        internal const int Home = 0, Dictation = 1, Words = 2, Meetings = 3, Files = 4, History = 5, Advanced = 6;
        internal const string TeachWord = "TeachWord", FixWord = "FixWord";

        internal sealed class Place
        {
            internal int Page;
            internal string Group;   // scrolled to; TeachWord and FixWord open that view instead
        }

        // In this order: a second launch sends the number of the place to the open window.
        private static readonly string[] names = { "Home", "Dictation", "MyWords", "Meetings", "Files", "History", "Advanced",
            "General", "Shortcuts", "Paste", "Engine", "Text", "Models", "Stats", "About", TeachWord, FixWord };
        private static readonly Place[] places = {
            At(Home), At(Dictation), At(Words), At(Meetings), At(Files), At(History), At(Advanced),
            At(Home), At(Dictation, "shortcuts"), At(Dictation, "pasting"), At(Advanced, "engine"), At(Words), At(Advanced, "models"),
            At(History, "stats"), At(Advanced, "about"), At(Words, TeachWord), At(Words, FixWord) };

        private static Place At(int page, string group = null) { return new Place { Page = page, Group = group }; }

        // -1 when there is no such name.
        internal static int Find(string name) { return Array.IndexOf(names, name); }

        // Until the other pages are here, only these open the new window.
        internal static bool IsNew(string name) { return name == "Home" || name == TeachWord || name == FixWord; }

        internal static Place Get(int index) { return index >= 0 && index < places.Length ? places[index] : null; }

        internal static IEnumerable<string> Names { get { return names; } }
    }
}
