using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace Murmur.App
{
    // A startup failure must never vanish because the app is a winexe. Reports contain only the
    // exception type, message, stage and stack: never transcript, prompt, auth or settings content.
    internal static class StartupFailure
    {
        // Mirrors Murmur.App.Ui.Theme (this file also compiles in the Files test group,
        // which has no Ui sources): very dark surfaces, soft-white text, thin line.
        private static readonly Color DarkWindow = Color.FromArgb(11, 11, 13);
        private static readonly Color DarkCard = Color.FromArgb(22, 22, 26);
        private static readonly Color DarkText = Color.FromArgb(244, 244, 245);
        private static readonly Color DarkLine = Color.FromArgb(38, 38, 43);
        private static readonly Color DarkRaised = Color.FromArgb(31, 31, 38);
        private static readonly Color DarkSelection = Color.FromArgb(44, 44, 53);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr window, string subApp, string subIds);

        private static void Darken(Form dialog)
        {
            dialog.BackColor = DarkWindow;
            dialog.ForeColor = DarkText;
            foreach (Control control in dialog.Controls)
            {
                Button button = control as Button;
                if (button != null)
                {
                    button.UseVisualStyleBackColor = false;
                    button.FlatStyle = FlatStyle.Flat;
                    button.BackColor = DarkCard;
                    button.ForeColor = DarkText;
                    button.FlatAppearance.BorderColor = DarkLine;
                    button.FlatAppearance.MouseOverBackColor = DarkRaised;
                    button.FlatAppearance.MouseDownBackColor = DarkSelection;
                }
                TextBox textBox = control as TextBox;
                if (textBox != null) { textBox.BackColor = DarkCard; textBox.ForeColor = DarkText; }
                Label label = control as Label;
                if (label != null) { label.ForeColor = DarkText; label.BackColor = DarkWindow; }
            }
            dialog.HandleCreated += delegate
            {
                try
                {
                    int on = 1;
                    if (DwmSetWindowAttribute(dialog.Handle, 20, ref on, 4) != 0)
                        DwmSetWindowAttribute(dialog.Handle, 19, ref on, 4);
                }
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
            };
        }

        private static Font DialogFont()
        {
            using (Font system = SystemFonts.MessageBoxFont)
                return new Font(system.FontFamily.Name, system.SizeInPoints + 1f, system.Style);
        }

        internal const string ReportFileName = "startup-error.txt";
        internal const int SummaryLimit = 500;
        private const int StageLimit = 120;
        private const int StackLimit = 4000;

        public static string FormatSummary(Exception error)
        {
            if (error == null) return "Unknown error.";
            string type;
            try
            {
                type = error.GetType().FullName;
            }
            catch (Exception)
            {
                type = "Exception";
            }
            string message = Flatten(error.Message);
            if (message.Length > SummaryLimit)
                message = message.Substring(0, SummaryLimit).TrimEnd() + "...";
            return message.Length == 0 ? type : type + ": " + message;
        }

        public static string FormatMessage(Exception error, string reportPath)
        {
            return FormatMessage(error, reportPath, "Murmur could not start.");
        }

        public static string FormatMessage(Exception error, string reportPath, string headline)
        {
            StringBuilder text = new StringBuilder();
            text.AppendLine(String.IsNullOrEmpty(headline) ? "Murmur stopped unexpectedly." : headline);
            text.AppendLine();
            text.AppendLine(FormatSummary(error));
            text.AppendLine();
            text.AppendLine("Close any other Murmur windows, then start Murmur again.");
            text.AppendLine();
            if (String.IsNullOrEmpty(reportPath))
            {
                text.AppendLine("Murmur could not write a details file. Move Murmur to a folder you can write to, then try again.");
            }
            else
            {
                text.AppendLine("Details were saved to:");
                text.AppendLine(reportPath);
            }
            return text.ToString();
        }

        public static string WriteReport(string preferredDirectory, string fallbackDirectory, Exception error, string stage, DateTime utcNow)
        {
            string content = BuildReport(error, stage, utcNow);
            string path = TryWrite(preferredDirectory, content);
            if (path != null) return path;
            return TryWrite(fallbackDirectory, content);
        }

        public static string FallbackDirectory()
        {
            try
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!String.IsNullOrEmpty(local)) return Path.Combine(local, "Murmur");
            }
            catch (Exception)
            {
            }
            try
            {
                return Path.Combine(Path.GetTempPath(), "Murmur");
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static void ShowMessage(string text)
        {
            try
            {
                // MessageBoxIcon.Error plays a Windows alert. This ordinary
                // dialog preserves the diagnostic message without requesting sound.
                using (Form dialog = new Form())
                using (TextBox message = new TextBox())
                using (Button close = new Button())
                {
                    dialog.Text = "Murmur";
                    dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                    dialog.MaximizeBox = false; dialog.MinimizeBox = false;
                    dialog.StartPosition = FormStartPosition.CenterScreen;
                    Font font = DialogFont();
                    dialog.Font = font;
                    dialog.Disposed += delegate { font.Dispose(); };
                    message.Multiline = true; message.ReadOnly = true;
                    message.BorderStyle = BorderStyle.None; // Windows draws this border white
                    message.TabStop = false; // focus (and Enter) goes to OK, not an all-selected text box
                    close.Text = "OK"; close.DialogResult = DialogResult.OK;
                    int closeHeight = Math.Max(28, font.Height + 10);
                    // As high as the text, in whole lines; it only scrolls when the screen is too small.
                    const int width = 488, frame = 8;
                    dialog.ClientSize = new System.Drawing.Size(520, 100);
                    int titleBar = dialog.Height - dialog.ClientSize.Height;
                    int room = Screen.FromPoint(Control.MousePosition).WorkingArea.Height - titleBar - (16 + 12 + closeHeight + 14);
                    message.HandleCreated += delegate
                    {
                        try { SetWindowTheme(message.Handle, "DarkMode_Explorer", null); }
                        catch (DllNotFoundException) { }
                        catch (EntryPointNotFoundException) { }
                    };
                    message.Font = font;
                    message.Text = (text ?? "").TrimEnd();
                    message.SetBounds(16, 16, width, 100);
                    message.CreateControl(); // the box itself says where its lines break
                    int lines = message.GetLineFromCharIndex(message.TextLength) + 1;
                    int lineHeight = lines < 2 ? font.Height
                        : message.GetPositionFromCharIndex(message.GetFirstCharIndexFromLine(1)).Y - message.GetPositionFromCharIndex(0).Y;
                    if (lineHeight <= 0) lineHeight = font.Height;
                    int visible = Math.Max(1, Math.Min(lines, (room - frame) / lineHeight));
                    message.ScrollBars = visible < lines ? ScrollBars.Vertical : ScrollBars.None;
                    message.Height = visible * lineHeight + frame;
                    int closeY = message.Bottom + 12;
                    close.SetBounds(424, closeY, 80, closeHeight);
                    dialog.ClientSize = new System.Drawing.Size(520, closeY + closeHeight + 14);
                    dialog.Controls.Add(message); dialog.Controls.Add(close);
                    Darken(dialog);
                    dialog.AcceptButton = close; dialog.CancelButton = close;
                    dialog.ShowDialog();
                }
            }
            catch (Exception)
            {
            }
        }

        // Silent two-button question; true only when the user chooses the first button.
        public static bool Ask(string text, string yes, string no)
        {
            try
            {
                using (Form dialog = new Form())
                using (Label message = new Label())
                using (Button accept = new Button())
                using (Button decline = new Button())
                {
                    dialog.Text = "Murmur";
                    dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                    dialog.MaximizeBox = false; dialog.MinimizeBox = false;
                    dialog.StartPosition = FormStartPosition.CenterScreen;
                    dialog.TopMost = true;
                    Font font = DialogFont();
                    dialog.Font = font;
                    dialog.Disposed += delegate { font.Dispose(); };
                    // Measure first: long labels ("Switch to all system audio") and
                    // multi-paragraph texts (the meeting consent) clipped at the old
                    // fixed 150px buttons / 130px label.
                    int acceptWidth = Math.Max(100, TextRenderer.MeasureText(yes ?? "", font).Width + 28);
                    int declineWidth = Math.Max(100, TextRenderer.MeasureText(no ?? "", font).Width + 28);
                    int clientWidth = Math.Max(520, acceptWidth + declineWidth + 8 + 32);
                    int labelWidth = clientWidth - 32;
                    int labelHeight = TextRenderer.MeasureText(text ?? "", font,
                        new System.Drawing.Size(labelWidth, 10000), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
                    int buttonHeight = Math.Max(30, font.Height + 12);
                    // The font grows with display scaling, so only the screen limits the text.
                    dialog.ClientSize = new System.Drawing.Size(clientWidth, 100);
                    int titleBar = dialog.Height - dialog.ClientSize.Height;
                    int room = Screen.FromPoint(Control.MousePosition).WorkingArea.Height - titleBar - (16 + 12 + buttonHeight + 16);
                    labelHeight = Math.Max(font.Height, Math.Min(labelHeight, room));
                    int buttonsY = 16 + labelHeight + 12;
                    dialog.ClientSize = new System.Drawing.Size(clientWidth, buttonsY + buttonHeight + 16);
                    message.UseMnemonic = false; message.Text = text;
                    message.SetBounds(16, 16, labelWidth, labelHeight);
                    accept.Text = yes; accept.DialogResult = DialogResult.Yes;
                    accept.SetBounds(clientWidth - 16 - declineWidth - 8 - acceptWidth, buttonsY, acceptWidth, buttonHeight);
                    decline.Text = no; decline.DialogResult = DialogResult.No;
                    decline.SetBounds(clientWidth - 16 - declineWidth, buttonsY, declineWidth, buttonHeight);
                    dialog.Controls.Add(message); dialog.Controls.Add(accept); dialog.Controls.Add(decline);
                    Darken(dialog);
                    dialog.AcceptButton = accept; dialog.CancelButton = decline;
                    return dialog.ShowDialog() == DialogResult.Yes;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string BuildReport(Exception error, string stage, DateTime utcNow)
        {
            StringBuilder text = new StringBuilder();
            text.AppendLine("Murmur startup error");
            text.AppendLine("Time (UTC): " + utcNow.ToString("o"));
            text.AppendLine("Stage: " + Truncate(Flatten(stage), StageLimit));
            if (error == null)
            {
                text.AppendLine("Type: Unknown");
                text.AppendLine("Message: Unknown error.");
                return text.ToString();
            }
            try
            {
                text.AppendLine("Type: " + error.GetType().FullName);
            }
            catch (Exception)
            {
                text.AppendLine("Type: Exception");
            }
            text.AppendLine("Message: " + Truncate(Flatten(error.Message), SummaryLimit));
            try
            {
                string stack = error.StackTrace;
                if (!String.IsNullOrEmpty(stack))
                {
                    text.AppendLine("Stack:");
                    text.AppendLine(Truncate(stack, StackLimit));
                }
            }
            catch (Exception)
            {
            }
            return text.ToString();
        }

        private static string TryWrite(string directory, string content)
        {
            if (String.IsNullOrEmpty(directory)) return null;
            try
            {
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, ReportFileName);
                File.WriteAllText(path, content, new UTF8Encoding(false));
                return path;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string Flatten(string value)
        {
            if (String.IsNullOrEmpty(value)) return String.Empty;
            string flattened = value.Replace("\r", " ").Replace("\n", " ").Trim();
            while (flattened.IndexOf("  ", StringComparison.Ordinal) >= 0)
                flattened = flattened.Replace("  ", " ");
            return flattened;
        }

        private static string Truncate(string value, int limit)
        {
            if (String.IsNullOrEmpty(value) || value.Length <= limit) return value ?? String.Empty;
            return value.Substring(0, limit).TrimEnd() + "...";
        }
    }
}
