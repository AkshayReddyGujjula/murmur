using System.Drawing;
using Murmur.App.Ui;

namespace Murmur.App.Settings
{
    // The colours (Ui/Theme.cs) and heading sizes of the WinForms windows: the setup wizard and the tray's dialogs.
    internal static class FormStyle
    {
        internal static readonly Color Ink = Theme.Text;
        internal static readonly Color Muted = Theme.Muted;
        internal static readonly Color ErrorRed = Theme.Error;
        internal static readonly Color SavedGreen = Theme.Saved;
        internal static readonly Color Surface = Theme.Window;      // window background
        internal static readonly Color SurfaceAlt = Theme.Raised;   // raised areas, empty step marks
        internal static readonly Color Line = Theme.Line;           // borders, empty meter track
        internal static readonly Color Link = Theme.Link;
        internal static readonly Color Warning = Theme.Warning;     // advice, not an error
        internal static readonly Color OnInk = Theme.OnText;        // text on an Ink fill
        internal const float HeadingScale = 1.7f, SectionScale = 1.05f;
    }
}
