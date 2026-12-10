using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Murmur.App.Ui;

namespace Murmur.App.Update
{
    public enum UpdateChoice { Install, Later, Skip }

    public interface IUpdateUi
    {
        void Notify(string title, string text);              // tray balloon; never steals focus
        void Message(string text);                           // modal, only after a user action
        bool Confirm(string text, string yes, string no);
        UpdateChoice Offer(string newVersion, string currentVersion, string releaseNotesUrl);
    }

    // Small dialogs in the style of StartupFailure.Ask: system message font, fixed size, top-most.
    public sealed class UpdateDialogs : IUpdateUi
    {
        private readonly Action<string, string> _notify;

        public UpdateDialogs(Action<string, string> notify)
        {
            _notify = notify;
        }

        public void Notify(string title, string text)
        {
            if (_notify != null) _notify(title, text);
        }

        public void Message(string text)
        {
            Show(text, null, new[] { "OK" });
        }

        public bool Confirm(string text, string yes, string no)
        {
            return Show(text, null, new[] { yes, no }) == 0;
        }

        public UpdateChoice Offer(string newVersion, string currentVersion, string releaseNotesUrl)
        {
            int choice = Show("Murmur " + newVersion + " is available (you have " + currentVersion + "). Install now?\r\n\r\n" +
                "Murmur closes, updates itself and starts again in a few seconds. Your settings, history and sign-in are kept.",
                releaseNotesUrl, new[] { "Install", "Later", "Skip this version" });
            return choice == 0 ? UpdateChoice.Install : choice == 2 ? UpdateChoice.Skip : UpdateChoice.Later;
        }

        // Returns the index of the clicked button; closing the window counts as the second button
        // (or the only one).
        private static int Show(string text, string link, string[] buttons)
        {
            try
            {
                int[] result = new int[1];
                using (Form dialog = Build(text, link, buttons, result)) dialog.ShowDialog();
                return result[0];
            }
            catch (Exception)
            {
                return buttons.Length > 1 ? 1 : 0;
            }
        }

        // The second button ("Later", "Not now") is the safe choice: it has the focus and answers
        // both Enter and Esc, so a key pressed while typing elsewhere never installs. The first
        // button (Install) needs a click, or Tab to it and Space/Enter.
        internal static Form Build(string text, string link, string[] buttons, int[] result)
        {
            Form dialog = new Form();
            dialog.Text = "Murmur";
            dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
            dialog.MaximizeBox = false; dialog.MinimizeBox = false;
            dialog.ShowInTaskbar = true;
            dialog.StartPosition = FormStartPosition.CenterScreen;
            dialog.TopMost = true;
            Font dialogFont = Theme.CreateFont(1f, 1f, FontStyle.Regular);
            dialog.Font = dialogFont;
            dialog.Disposed += delegate { dialogFont.Dispose(); };
            dialog.BackColor = Theme.Window;
            dialog.ForeColor = Theme.Text;
            dialog.AutoScaleMode = AutoScaleMode.Font;
            // Measure the message (and widen for long button labels) so a long failure
            // message never clips behind the button row.
            int[] widths = new int[buttons.Length];
            int total = 0;
            for (int i = 0; i < buttons.Length; i++)
            {
                widths[i] = Math.Max(96, TextRenderer.MeasureText(buttons[i], dialogFont).Width + 28);
                total += widths[i] + (i > 0 ? 8 : 0);
            }
            int clientWidth = Math.Max(520, total + 32);
            int labelWidth = clientWidth - 32;
            int labelHeight = TextRenderer.MeasureText(text ?? "", dialogFont, new Size(labelWidth, 10000), TextFormatFlags.WordBreak).Height;
            labelHeight = Math.Max(dialogFont.Height, Math.Min(labelHeight, 280));
            int linkY = 16 + labelHeight + 6;
            int buttonsY = link != null ? linkY + 24 + 8 : 16 + labelHeight + 14;
            dialog.ClientSize = new Size(clientWidth, buttonsY + 30 + 16);
            Label message = new Label { Text = text, AutoSize = false };
            message.SetBounds(16, 16, labelWidth, labelHeight);
            dialog.Controls.Add(message);
            if (link != null)
            {
                LinkLabel notes = new LinkLabel { Text = "Release notes", AutoSize = true, TabStop = false };
                notes.Location = new Point(16, linkY);
                notes.LinkClicked += delegate
                {
                    try { using (Process.Start(new ProcessStartInfo(link) { UseShellExecute = true })) { } }
                    catch (Exception) { }
                };
                dialog.Controls.Add(notes);
            }
            int safe = buttons.Length > 1 ? 1 : 0;
            result[0] = safe;
            int right = clientWidth - 16;
            for (int i = buttons.Length - 1; i >= 0; i--)
            {
                int index = i;
                Button button = new Button { Text = buttons[i], UseMnemonic = false, TabIndex = i == safe ? 0 : 1 + i };
                int width = widths[i];
                button.SetBounds(right - width, buttonsY, width, 30);
                right -= width + 8;
                button.Click += delegate { result[0] = index; dialog.Close(); };
                dialog.Controls.Add(button);
                if (i == safe)
                {
                    dialog.AcceptButton = button;
                    dialog.CancelButton = button;
                    dialog.ActiveControl = button;
                    dialog.Shown += delegate { button.Focus(); };
                }
            }
            Theme.StyleForm(dialog);
            return dialog;
        }
    }
}
