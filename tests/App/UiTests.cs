using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using Murmur.App.Ui;

namespace Murmur.Tests.App
{
    internal static class UiTests
    {
        private static int checks;

        private static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            checks++;
        }

        [STAThread]
        public static int Main()
        {
            try
            {
                CheckLogoIcons();
                CheckLogoIco();
                CheckLayout();
                CheckWaveHistory();
                CheckOverlayMotion();
                CheckSilentNotifications();
                CheckTrayItem();
                CheckOverlayState();
                CheckOverlayWindowContract();
                CheckOverlayPixelConversion();
                CheckOverlayPresenter();
                CheckOverlayRenderReuse();
                CheckOverlayFaultHandling();
                CheckOverlaySurfaceFailures();
                CheckLiveCaptionLayoutAndAnimation();
                CheckLiveCaptionTailParity();
                CheckLiveCaptionSharesStockPill();
                CheckCaptionLayoutMatchesClaudeMode();
                CheckRecordingWarning();
                CheckTrayMenuHelper();
                CheckMenuItemFlags();
                CheckTrayIconConstruction();
                CheckThemeContrastAndPainting();
                Console.WriteLine("PASS: Ui logo, ICO export, overlay layout, waveform history and tray model (" + checks + " checks).");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error.Message);
                return 1;
            }
        }

        private static void CheckLogoIcons()
        {
            int[] sizes = new int[] { 16, 24, 32, 48, 64, 256 };
            for (int index = 0; index < sizes.Length; index++)
            {
                int size = sizes[index];
                using (Icon icon = Logo.CreateIcon(size, false))
                {
                    Check(icon.Width == size && icon.Height == size, "logo icon " + size + " size");
                }
                using (Icon icon = Logo.CreateIcon(size, true))
                {
                    Check(icon.Width == size && icon.Height == size, "recording icon " + size + " size");
                }
            }

            using (Bitmap bitmap = new Bitmap(64, 64, PixelFormat.Format32bppArgb))
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Transparent);
                Logo.Draw(graphics, new RectangleF(0f, 0f, 64f, 64f), false);
                Check(bitmap.GetPixel(0, 0).A == 0, "logo corner is transparent");
                Color centre = bitmap.GetPixel(32, 32);
                Check(centre.R > 220 && centre.G > 220 && centre.B > 220, "logo centre bar is white");
                Color body = bitmap.GetPixel(32, 58);
                Check(Math.Abs(body.R - Theme.Window.R) <= 4 && Math.Abs(body.G - Theme.Window.G) <= 4 && Math.Abs(body.B - Theme.Window.B) <= 4,
                    "logo surface matches the theme window colour (clean on the dark caption)");
            }

            using (Bitmap bitmap = new Bitmap(64, 64, PixelFormat.Format32bppArgb))
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Transparent);
                Logo.Draw(graphics, new RectangleF(0f, 0f, 64f, 64f), true);
                bool found = false;
                for (int y = 0; y < 64 && !found; y++)
                {
                    for (int x = 0; x < 64 && !found; x++)
                    {
                        Color pixel = bitmap.GetPixel(x, y);
                        if (pixel.R > 200 && pixel.G < 120 && pixel.B < 120) found = true;
                    }
                }
                Check(found, "recording logo has a red dot");
            }
        }

        private static void CheckLogoIco()
        {
            string path = Path.Combine(Path.GetTempPath(), "murmur-ui-" + Guid.NewGuid().ToString("N") + ".ico");
            try
            {
                Logo.SaveIco(path);
                Check(File.Exists(path), "ICO file written");
                byte[] bytes = File.ReadAllBytes(path);
                Check(bytes.Length > 6 + 16 * 6, "ICO has image data");
                Check(BitConverter.ToUInt16(bytes, 0) == 0, "ICO reserved header");
                Check(BitConverter.ToUInt16(bytes, 2) == 1, "ICO type is icon");
                int count = BitConverter.ToUInt16(bytes, 4);
                Check(count == 6, "ICO has six images");

                int[] expected = new int[] { 16, 24, 32, 48, 64, 256 };
                uint next = (uint)(6 + 16 * count);
                for (int index = 0; index < count; index++)
                {
                    int offset = 6 + index * 16;
                    byte dimension = expected[index] >= 256 ? (byte)0 : (byte)expected[index];
                    Check(bytes[offset] == dimension && bytes[offset + 1] == dimension, "ICO entry " + index + " dimensions");
                    Check(bytes[offset + 2] == 0 && bytes[offset + 3] == 0, "ICO entry " + index + " colour/reserved");
                    Check(BitConverter.ToUInt16(bytes, offset + 4) == 1, "ICO entry " + index + " planes");
                    Check(BitConverter.ToUInt16(bytes, offset + 6) == 32, "ICO entry " + index + " bit depth");
                    uint length = BitConverter.ToUInt32(bytes, offset + 8);
                    uint imageOffset = BitConverter.ToUInt32(bytes, offset + 12);
                    Check(length > 8, "ICO entry " + index + " payload");
                    Check(imageOffset == next, "ICO entry " + index + " offset");
                    Check((long)imageOffset + (long)length <= bytes.Length, "ICO entry " + index + " bounds");
                    Check(bytes[imageOffset] == 0x89 && bytes[imageOffset + 1] == 0x50
                        && bytes[imageOffset + 2] == 0x4E && bytes[imageOffset + 3] == 0x47,
                        "ICO entry " + index + " is a PNG");
                    next = imageOffset + length;
                }
                Check(next == (uint)bytes.Length, "ICO payload is contiguous");
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }

        private static void CheckLayout()
        {
            Rectangle area = new Rectangle(0, 0, 1920, 1040);
            Size pill = new Size(132, 36);

            Rectangle bottom = OverlayLayout.Place(area, pill, false, 24);
            Check(bottom.X == 894 && bottom.Y == 980, "bottom centre placement");
            Check(bottom.Width == pill.Width && bottom.Height == pill.Height, "placement keeps size");

            Rectangle top = OverlayLayout.Place(area, pill, true, 24);
            Check(top.X == 894 && top.Y == 24, "top centre placement");

            Rectangle framed = new Rectangle(100, 50, 1000, 700);
            Check(OverlayLayout.Place(framed, pill, true, 10).Y == 60, "top margin inside working area");
            Check(OverlayLayout.Place(framed, pill, false, 10).Y == 704, "bottom margin inside working area");
            Check(OverlayLayout.Place(framed, pill, true, 10).X == 534, "centred in offset working area");
            Check(OverlayLayout.Place(framed, pill, true, -5).Y == 50, "negative margin clamps to the edge");

            Rectangle oversized = OverlayLayout.Place(new Rectangle(10, 20, 200, 100), new Size(500, 300), false, 10);
            Check(oversized.X == 10 && oversized.Y == 20, "oversized pill stays at the working-area origin");
            Check(oversized.Width == 500 && oversized.Height == 300, "oversized pill keeps its requested size");
        }

        private static void CheckWaveHistory()
        {
            WaveHistory history = new WaveHistory(8);
            float[] empty = history.Snapshot();
            Check(empty.Length == 8, "wave history bar count");
            for (int index = 0; index < empty.Length; index++) Check(empty[index] == 0f, "wave history starts at zero");

            history.Push(1f);
            float first = history.Snapshot()[7];
            Check(first > 0.5f && first <= 1f, "wave history rises fast");

            history.Push(1f);
            float second = history.Snapshot()[7];
            Check(second >= first, "wave history keeps rising toward the target");

            float peak = second;
            history.Push(0f);
            float falling = history.Snapshot()[7];
            Check(falling < peak && falling > peak * 0.5f, "wave history falls slowly");

            for (int index = 0; index < 80; index++) history.Push(0f);
            Check(history.Snapshot()[7] < 0.01f, "wave history eventually settles at zero");

            history.Push(5f);
            float high = history.Snapshot()[7];
            Check(high > 0f && high <= 1f, "wave history clamps high levels");
            history.Push(-5f);
            Check(history.Snapshot()[7] >= 0f, "wave history clamps low levels");
            history.Push(Single.NaN);
            float nan = history.Snapshot()[7];
            Check(nan >= 0f && nan <= 1f, "wave history rejects NaN");

            float[] copy = history.Snapshot();
            copy[0] = 42f;
            Check(history.Snapshot()[0] != 42f, "wave history snapshot is a copy");

            WaveHistory rolled = new WaveHistory(3);
            rolled.Push(1f);
            float[] before = rolled.Snapshot();
            rolled.Push(0f);
            float[] after = rolled.Snapshot();
            Check(after[0] == before[1] && after[1] == before[2], "wave history rolls oldest samples out");

            WaveHistory tiny = new WaveHistory(0);
            Check(tiny.Snapshot().Length == 1, "wave history needs at least one bar");
            tiny.Push(1f);
            Check(tiny.Snapshot()[0] > 0f, "single-bar history still records levels");

            WaveHistory large = new WaveHistory(1000);
            Check(large.Snapshot().Length == 256, "wave history bounds its bar count");
        }

        private static void CheckOverlayMotion()
        {
            Check(OverlayMotion.Bars == 27, "waveform has another twenty percent fewer bars than 34");
            Check(Math.Abs(OverlayMotion.Height / (36f * 1.05f) - 1.10f) < 0.0001f, "pill is another ten percent taller before pixel rounding");
            Check(OverlayMotion.RecordingWidth == 132f, "recording visual width unchanged");
            float bar = OverlayMotion.BarWidth(96f);
            Check(Math.Abs(bar / (96f / 95f) - 1.28f) < 0.001f, "strokes are 28 percent thicker in the same span");
            Check((96f - bar * OverlayMotion.Bars) / (OverlayMotion.Bars - 1) > 1f, "thicker bars retain clear gaps in the existing pill");
            Check(OverlayMotion.VisualEnergy(0.08f) == 0, "quiet ambient levels leave the waveform calm");
            float previous = 0.975f * (float)Math.Pow((0.4f - 0.08f) / 0.92f, 1.5);
            Check(Math.Abs(OverlayMotion.VisualEnergy(0.4f) / previous - 1.35f) < 0.0001f, "visual response increases another thirty-five percent");
            Check(OverlayMotion.VisualEnergy(1f) == 1f, "loud sound reaches full visual range without overflowing");
            Check(Math.Abs(OverlayMotion.BarHeight(OverlayMotion.Height, 1f, 1f) - (OverlayMotion.Height - 4f)) < 0.001f, "strong peaks reach two pixels from the top and bottom");
            Check(OverlayMotion.BarHeight(OverlayMotion.Height, 0f, 1f) == 2f, "silent bars remain small");
            Check(OverlayMotion.BarHeight(OverlayMotion.Height * 2, 5f, 1f) <= (OverlayMotion.Height - 4f) * 2, "scaled loud peaks stay within their padding");
            Check(OverlayMotion.Spring(0) == 0 && OverlayMotion.Spring(0.6) == 1, "spring starts and settles exactly");
            for (int i = 0; i <= 120; i++)
            {
                float p = OverlayMotion.Spring(i / 200.0);
                Check(!Single.IsNaN(p) && p >= 0f && p < 1.02f, "spring stays gently bounded " + i);
            }
            RectangleF end = OverlayMotion.Bounds(136, 42, new SizeF(110, 38), new SizeF(38, 38), 0.7, true);
            Check(end.Width == end.Height && end.Width == 38f && end.X + end.Width / 2 == 68f, "completion collapses to a centred circle");
            RectangleF reduced = OverlayMotion.Bounds(136, 42, new SizeF(110, 38), new SizeF(38, 38), 0, false);
            Check(reduced == end, "reduced motion settles without a transition");
            Check(OverlayMotion.EntranceOpacity(false, 0, true) == 1f, "visible state transitions never flash the pill transparent");
            Check(OverlayMotion.EntranceOpacity(true, 0, true) == 0f, "hidden entrance fades in gently");
            Check(OverlayMotion.EntranceOpacity(true, 0, false) == 1f, "reduced motion entrance is immediately visible");
            WaveMotion motion = new WaveMotion();
            float[] target = new float[OverlayMotion.Bars];
            for (int i = 0; i < target.Length; i++) target[i] = 1f;
            motion.Step(target, 0.016);
            Check(motion.Values[0] > 0 && motion.Values[0] < 1, "wave responds immediately with interpolation");
            for (int i = 0; i < 100; i++) motion.Step(target, 0.016);
            Check(motion.Values[0] > 0.99, "wave reaches real microphone target");
            Array.Clear(target, 0, target.Length);
            motion.Step(target, 3.0);
            Check(motion.Values[0] >= 0 && motion.Values[0] <= 1, "delayed frames cannot destabilize waveform");
            for (int i = 0; i < 100; i++) motion.Step(target, 0.016);
            Check(motion.Values[0] < 0.001f, "wave settles to silence");
        }

        private static void CheckSilentNotifications()
        {
            bool called = false;
            bool sent = SilentBalloon.Show(new IntPtr(4242), 7, new string('t', 80), new string('b', 300),
                delegate(uint command, ref SilentBalloon.NotificationData data) {
                    called = true;
                    Check(command == 1 && data.Flags == 0x10, "silent balloon modifies existing notification only");
                    Check(data.InfoFlags == 0x10, "notification requests NIIF_NOSOUND with no sound-capable fallback");
                    Check(data.Window == new IntPtr(4242) && data.Id == 7, "silent notification retains the tray identity");
                    Check(data.Title.Length == 63 && data.Info.Length == 255, "notification fields fit the native string buffers");
                    Check(data.Size == 976, "notification struct matches the x64 Unicode shell ABI");
                    return true;
                });
            Check(called && sent, "silent notification passes native success through");
            Check(!SilentBalloon.Show(IntPtr.Zero, 7, "Murmur", "message", null), "missing notification identity has no fallback");
            BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            Check(typeof(NotifyIcon).GetField("window", flags) != null && typeof(NotifyIcon).GetField("id", flags) != null,
                "target Framework exposes the tray identity required for silent notifications");
        }

        private static void CheckTrayItem()
        {
            TrayItem item = new TrayItem();
            Check(item.Enabled, "tray item is enabled by default");
            Check(!item.Checked && !item.IsSeparator && !item.IsHeader, "tray item flags default to false");
            Check(item.Children != null && item.Children.Count == 0, "tray item starts with an empty child list");
            Check(item.Text == null && item.OnClick == null, "tray item text and action start empty");

            bool clicked = false;
            item.Text = "Sign in";
            item.Checked = true;
            item.OnClick = delegate { clicked = true; };
            item.OnClick();
            Check(clicked, "tray item invokes its action");
            item.Children.Add(new TrayItem());
            Check(item.Children.Count == 1, "tray item keeps children");
        }

        private static void CheckOverlayState()
        {
            OverlayState state = new OverlayState();
            Check(state.Mode == OverlayMode.Hidden, "overlay state starts hidden");
            Check(!state.IsShowing, "overlay state IsShowing false when hidden");

            DateTime start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            state.Enter(OverlayMode.Recording, start);
            Check(state.Mode == OverlayMode.Recording, "overlay state tracks recording mode");
            Check(state.IsShowing, "overlay state IsShowing true when recording");
            Check(state.ShownAt == start, "overlay state tracks shown time");
            Check(!state.ShouldHide(start.AddSeconds(60.0)), "recording never auto-hides");
            Check(!state.ShouldHide(start.AddSeconds(10000.0)), "recording never auto-hides after hours");

            state.Enter(OverlayMode.Starting, start);
            Check(state.IsShowing, "overlay state IsShowing true when starting");
            Check(!state.ShouldHide(start.AddSeconds(10000.0)), "starting never auto-hides");

            state.Enter(OverlayMode.Working, start);
            Check(state.Mode == OverlayMode.Working, "overlay state tracks working mode");
            Check(state.IsShowing, "overlay state IsShowing true when working");
            Check(!state.ShouldHide(start.AddSeconds(119.9)), "working stays visible before 120 s");
            Check(state.ShouldHide(start.AddSeconds(120.0)), "working auto-hides at 120 s");
            Check(state.ShouldHide(start.AddSeconds(1000.0)), "working stays hidden after 120 s");

            state.Enter(OverlayMode.Done, start);
            Check(state.IsShowing, "overlay state IsShowing true when done");
            Check(!state.ShouldHide(start.AddSeconds(1.09)), "done stays visible before 1.1 s");
            Check(state.ShouldHide(start.AddSeconds(1.1)), "done auto-hides at 1.1 s");

            state.Enter(OverlayMode.Error, start);
            Check(state.IsShowing, "overlay state IsShowing true when error");
            Check(!state.ShouldHide(start.AddSeconds(3.49)), "error stays visible before 3.5 s");
            Check(state.ShouldHide(start.AddSeconds(3.5)), "error auto-hides at 3.5 s");

            state.Enter(OverlayMode.Hidden, start);
            Check(state.Mode == OverlayMode.Hidden, "overlay state returns to hidden");
            Check(!state.IsShowing, "overlay state IsShowing false after hide");
            Check(!state.ShouldHide(start.AddSeconds(10000.0)), "hidden never auto-hides");
        }

        private static void CheckOverlayWindowContract()
        {
            PropertyInfo modeProperty = typeof(OverlayWindow).GetProperty("Mode");
            Check(modeProperty != null && modeProperty.PropertyType == typeof(OverlayMode), "overlay window exposes Mode");
            Check(modeProperty.CanRead, "overlay window Mode is readable");
            PropertyInfo showingProperty = typeof(OverlayWindow).GetProperty("IsShowing");
            Check(showingProperty != null && showingProperty.PropertyType == typeof(bool), "overlay window exposes IsShowing");
            Check(showingProperty.CanRead, "overlay window IsShowing is readable");

            using (OverlayWindow window = new OverlayWindow())
            {
                Check(window.Mode == OverlayMode.Hidden, "overlay window starts hidden");
                Check(!window.IsShowing, "overlay window IsShowing false when hidden");
            }
        }

        private static void CheckOverlayPixelConversion()
        {
            // 2x2 BGRA frame with a 12-byte stride (four bytes of row padding). The source rows
            // are top-down; UpdateLayeredWindow expects a bottom-up DIB.
            byte[] source = new byte[]
            {
                10, 20, 30, 128, 200, 150, 100, 255, 0xEE, 0xEE, 0xEE, 0xEE,
                255, 1, 2, 0, 40, 50, 60, 64, 0xEE, 0xEE, 0xEE, 0xEE
            };
            byte[] packed = new byte[16];
            OverlayPixels.PackPremultipliedBottomUp(source, 12, 2, 2, packed);

            byte[] expected = new byte[]
            {
                0, 0, 0, 0, 10, 13, 15, 64,
                5, 10, 15, 128, 200, 150, 100, 255
            };
            bool identical = true;
            for (int index = 0; index < expected.Length; index++)
            {
                if (packed[index] != expected[index]) identical = false;
            }
            Check(identical, "pixel conversion is deterministic and bottom-up");

            Check(packed[0] == 0 && packed[1] == 0 && packed[2] == 0 && packed[3] == 0,
                "pixel conversion zeroes transparent colour");
            Check(packed[15] == 255 && packed[12] == 200 && packed[13] == 150 && packed[14] == 100,
                "pixel conversion leaves opaque pixels untouched");
            Check(packed[8] == 5 && packed[9] == 10 && packed[10] == 15 && packed[11] == 128,
                "pixel conversion premultiplies partial alpha with rounding");

            bool rejected = false;
            try
            {
                OverlayPixels.PackPremultipliedBottomUp(source, 4, 2, 2, packed);
            }
            catch (ArgumentOutOfRangeException)
            {
                rejected = true;
            }
            Check(rejected, "pixel conversion rejects a stride narrower than a row");

            // Exhaustive bit-exact verification of all 256 x 256 (channel, alpha) pairs against (c * a + 127) / 255.
            byte[] allSrc = new byte[256 * 256 * 4];
            byte[] allDst = new byte[256 * 256 * 4];
            for (int a = 0; a < 256; a++)
            {
                for (int c = 0; c < 256; c++)
                {
                    int idx = (a * 256 + c) * 4;
                    allSrc[idx] = (byte)c;
                    allSrc[idx + 1] = (byte)(255 - c);
                    allSrc[idx + 2] = (byte)((c * 3) & 255);
                    allSrc[idx + 3] = (byte)a;
                }
            }
            OverlayPixels.PackPremultipliedBottomUp(allSrc, 256 * 4, 256, 256, allDst);
            for (int a = 0; a < 256; a++)
            {
                int dstRow = 255 - a;
                for (int c = 0; c < 256; c++)
                {
                    int idx = (dstRow * 256 + c) * 4;
                    byte e0 = (byte)((c * a + 127) / 255);
                    byte e1 = (byte)(((255 - c) * a + 127) / 255);
                    byte e2 = (byte)((((c * 3) & 255) * a + 127) / 255);
                    if (allDst[idx] != e0 || allDst[idx + 1] != e1 || allDst[idx + 2] != e2 || allDst[idx + 3] != (byte)a)
                        throw new Exception("premultiply mismatch at c=" + c + " a=" + a);
                }
            }
            checks++;
        }

        private static void CheckOverlayPresenter()
        {
            FakeOverlayOps ops = new FakeOverlayOps();
            using (OverlayFramePresenter presenter = new OverlayFramePresenter(ops))
            {
                presenter.EnsureFrame(132, 36);
                Bitmap firstFrame = presenter.Frame;
                Graphics firstGraphics = presenter.FrameGraphics;
                byte[] firstRaw = presenter.RawScratch;
                byte[] firstPacked = presenter.PackedScratch;
                Check(firstFrame != null && firstGraphics != null && firstRaw != null && firstPacked != null,
                    "presenter caches a frame at the requested size");
                Check(firstPacked.Length == 132 * 36 * 4, "packed scratch matches the frame size");

                firstGraphics.Clear(Color.Red);
                firstGraphics.Clear(Color.Transparent);
                Color cleared = firstFrame.GetPixel(0, 0);
                Check(cleared.A == 0 && cleared.R == 0 && cleared.G == 0 && cleared.B == 0,
                    "reused frame clears to fully transparent pixels");

                presenter.Present(new IntPtr(1), 10, 20);
                IntPtr firstDc = presenter.MemoryDc;
                IntPtr firstDib = presenter.Dib;
                Check(firstDc != IntPtr.Zero && firstDib != IntPtr.Zero, "present creates a DC and DIB");
                Check(ops.MemoryDcCalls == 1 && ops.DibCalls == 1, "first present creates one DC and DIB");
                Check(ops.SelectCalls == 1 && ops.UpdateCalls == 1, "first present selects the DIB and updates");
                Check(ops.DibPixels != null && ops.DibPixels.Length == 132 * 36 * 4,
                    "first present writes the packed frame to the DIB");

                presenter.EnsureFrame(132, 36);
                presenter.Present(new IntPtr(1), 10, 20);
                Check(ReferenceEquals(firstFrame, presenter.Frame), "same-size render reuses the frame");
                Check(ReferenceEquals(firstGraphics, presenter.FrameGraphics), "same-size render reuses the Graphics");
                Check(ReferenceEquals(firstRaw, presenter.RawScratch), "same-size render reuses the raw scratch");
                Check(ReferenceEquals(firstPacked, presenter.PackedScratch), "same-size render reuses the packed scratch");
                Check(firstDc == presenter.MemoryDc && firstDib == presenter.Dib, "same-size present reuses the DC and DIB");
                Check(ops.MemoryDcCalls == 1 && ops.DibCalls == 1, "same-size present creates no extra GDI surfaces");

                presenter.EnsureFrame(160, 36);
                Check(!ReferenceEquals(firstFrame, presenter.Frame), "resize replaces the frame");
                Check(!ReferenceEquals(firstGraphics, presenter.FrameGraphics), "resize replaces the Graphics");
                Check(!ReferenceEquals(firstRaw, presenter.RawScratch), "resize replaces the scratch buffers");
                Check(presenter.MemoryDc == IntPtr.Zero && presenter.Dib == IntPtr.Zero, "resize releases the old DC and DIB");
                Check(ops.RestoreCalls == 1 && ops.DeleteDibCalls == 1 && ops.DeleteMemoryDcCalls == 1,
                    "resize restores and deletes the old GDI objects");

                presenter.Present(new IntPtr(1), 0, 0);
                Check(ops.MemoryDcCalls == 2 && ops.DibCalls == 2, "resize creates a new DC and DIB");
                Check(ops.UpdateCalls == 3, "resize presents with the new surface");
            }
            Check(ops.DeleteDibCalls == 2 && ops.DeleteMemoryDcCalls == 2, "dispose releases the resized DC and DIB");
            Check(ops.RestoreCalls == 2, "dispose restores the selected object");
        }

        private static void CheckOverlayRenderReuse()
        {
            FakeOverlayOps ops = new FakeOverlayOps();
            OverlayFramePresenter presenter = new OverlayFramePresenter(ops);
            using (OverlayWindow window = new OverlayWindow(presenter))
            {
                window.RenderIfShowingForTests();
                Check(presenter.Frame == null && ops.UpdateCalls == 0, "hidden overlay does not render");

                window.RenderForTests(132, 36);
                Bitmap firstFrame = presenter.Frame;
                Graphics firstGraphics = presenter.FrameGraphics;
                byte[] firstRaw = presenter.RawScratch;
                Check(firstFrame != null && firstGraphics != null && firstRaw != null,
                    "hidden render builds a reusable frame");
                Check(ops.UpdateCalls == 1 && ops.DibCalls == 1, "hidden render presents once");
                Check(ops.DibPixels != null && ops.DibPixels.Length == 132 * 36 * 4,
                    "hidden render writes the packed frame to the DIB");
                int centre = ((36 - 1 - 18) * 132 + 66) * 4;
                Check(ops.DibPixels[centre] == 13 && ops.DibPixels[centre + 1] == 11
                    && ops.DibPixels[centre + 2] == 11 && ops.DibPixels[centre + 3] == 255,
                    "rendered pill reaches the bottom-up DIB");
                int corner = (36 - 1) * 132 * 4;
                Check(ops.DibPixels[corner + 3] == 0, "rendered corner stays transparent");

                window.RenderForTests(132, 36);
                Check(ReferenceEquals(firstFrame, presenter.Frame), "same-size render path reuses the frame");
                Check(ReferenceEquals(firstGraphics, presenter.FrameGraphics), "same-size render path reuses the Graphics");
                Check(ReferenceEquals(firstRaw, presenter.RawScratch), "same-size render path reuses the scratch");
                Check(ops.DibCalls == 1 && ops.UpdateCalls == 2, "same-size render path presents without new GDI surfaces");

                window.RenderForTests(180, 36);
                Check(!ReferenceEquals(firstFrame, presenter.Frame), "resize path replaces the frame");
                Check(ops.DibCalls == 2 && ops.UpdateCalls == 3, "resize path presents with a new surface");
                Check(ops.DeleteDibCalls == 1 && ops.DeleteMemoryDcCalls == 1,
                    "resize path releases the old GDI surface");
            }
            Check(ops.DeleteDibCalls == 2 && ops.DeleteMemoryDcCalls == 2,
                "window dispose releases the cached GDI surface");
        }

        private static void CheckOverlayFaultHandling()
        {
            FakeOverlayOps ops = new FakeOverlayOps();
            ops.UpdateResult = false;
            using (OverlayWindow window = new OverlayWindow(new OverlayFramePresenter(ops)))
            {
                int faults = 0;
                string message = null;
                window.Fault += delegate(string text)
                {
                    faults++;
                    message = text;
                };

                window.StartTimerForTests();
                Check(window.TimerEnabledForTests, "overlay timer can run before a present failure");
                window.RenderForTests(132, 36);
                Check(ops.UpdateCalls == 1, "overlay reaches UpdateLayeredWindow");
                Check(faults == 1, "present failure raises Fault once");
                Check(message != null && message.Length > 0, "fault carries a diagnostic message");
                Check(!window.TimerEnabledForTests, "present failure stops the animation timer");
                Check(window.Mode == OverlayMode.Hidden && !window.IsShowing,
                    "present failure hides the overlay state");
                Check(ops.ReleaseScreenDcCalls == 1, "present failure releases the screen DC");

                window.StartTimerForTests();
                window.RenderForTests(132, 36);
                Check(ops.UpdateCalls == 2, "repeated render retries presentation");
                Check(faults == 1, "repeated present failure does not notify twice");
                Check(!window.TimerEnabledForTests, "repeated present failure stops the timer again");
            }
            Check(ops.DeleteDibCalls == 1 && ops.DeleteMemoryDcCalls == 1,
                "window dispose releases a failed present surface");
        }

        private static void CheckOverlaySurfaceFailures()
        {
            for (int scenario = 0; scenario < 3; scenario++)
            {
                FakeOverlayOps ops = new FakeOverlayOps();
                ops.ThrowDib = scenario == 0;
                ops.ZeroBits = scenario == 1;
                ops.BadSelect = scenario == 2;
                using (OverlayFramePresenter presenter = new OverlayFramePresenter(ops))
                {
                    presenter.EnsureFrame(4, 4);
                    bool threw = false;
                    try { presenter.Present(new IntPtr(1), 0, 0); }
                    catch (Exception) { threw = true; }
                    Check(threw, "invalid GDI surface is rejected " + scenario);
                }
                Check(ops.ReleaseScreenDcCalls == 1, "failed GDI allocation releases screen DC " + scenario);
                Check(ops.DeleteMemoryDcCalls == 1, "failed GDI allocation releases memory DC " + scenario);
                Check(ops.DeleteDibCalls == (scenario == 0 ? 0 : 1), "failed GDI allocation releases bitmap " + scenario);
                Check(ops.UpdateCalls == 0, "invalid surface is never presented " + scenario);
            }
        }

        private sealed class FakeOverlayOps : OverlayNativeOps
        {
            internal int ReleaseScreenDcCalls;
            internal int MemoryDcCalls;
            internal int DeleteMemoryDcCalls;
            internal int DibCalls;
            internal int DeleteDibCalls;
            internal int SelectCalls;
            internal int RestoreCalls;
            internal int UpdateCalls;
            internal bool UpdateResult = true;
            internal bool ThrowDib, ZeroBits, BadSelect;
            internal byte[] DibPixels;

            internal override IntPtr GetScreenDc()
            {
                return new IntPtr(0x1000);
            }

            internal override void ReleaseScreenDc(IntPtr screenDc)
            {
                ReleaseScreenDcCalls++;
            }

            internal override IntPtr CreateMemoryDc(IntPtr screenDc)
            {
                MemoryDcCalls++;
                return new IntPtr(0x2000);
            }

            internal override bool DeleteMemoryDc(IntPtr memoryDc)
            {
                DeleteMemoryDcCalls++;
                return true;
            }

            internal override IntPtr CreateDib(IntPtr memoryDc, int width, int height, out IntPtr bits)
            {
                DibCalls++;
                if (ThrowDib) throw new InvalidOperationException("DIB allocation failed");
                bits = ZeroBits ? IntPtr.Zero : new IntPtr(0x4000);
                return new IntPtr(0x3000);
            }

            internal override IntPtr Select(IntPtr memoryDc, IntPtr bitmap)
            {
                if (bitmap == new IntPtr(0x3000))
                {
                    SelectCalls++;
                    if (BadSelect) return new IntPtr(-1);
                    return new IntPtr(0x5000);
                }
                RestoreCalls++;
                return new IntPtr(0x5000);
            }

            internal override bool DeleteBitmap(IntPtr bitmap)
            {
                DeleteDibCalls++;
                return true;
            }

            internal override void CopyToDib(byte[] pixels, IntPtr destination)
            {
                DibPixels = (byte[])pixels.Clone();
            }

            internal override bool Update(
                IntPtr windowHandle,
                IntPtr screenDc,
                ref POINT destination,
                ref SIZE size,
                IntPtr memoryDc,
                ref POINT source,
                ref BLENDFUNCTION blend)
            {
                UpdateCalls++;
                return UpdateResult;
            }

            internal override int LastError
            {
                get { return 5; }
            }
        }

        private static List<TrayItem> BuildTwoItems()
        {
            List<TrayItem> items = new List<TrayItem>();
            TrayItem first = new TrayItem();
            first.Text = "First";
            items.Add(first);
            TrayItem second = new TrayItem();
            second.Text = "Second";
            items.Add(second);
            return items;
        }

        private static List<TrayItem> BuildThrowingItems()
        {
            throw new InvalidOperationException("menu failed");
        }

        private static void CheckTrayMenuHelper()
        {
            List<TrayItem> built;
            Check(TrayMenuHelper.TryBuildMenu(new Func<List<TrayItem>>(BuildTwoItems), out built), "tray helper builds a valid menu");
            Check(built != null && built.Count == 2, "tray helper returns built items");

            List<TrayItem> previous = BuildTwoItems();
            List<TrayItem> failed;
            Check(!TrayMenuHelper.TryBuildMenu(new Func<List<TrayItem>>(BuildThrowingItems), out failed), "tray helper reports build failure");
            Check(failed == null, "tray helper returns null on throw");
            List<TrayItem> kept = TrayMenuHelper.SafeBuild(new Func<List<TrayItem>>(BuildThrowingItems), previous);
            Check(kept == previous, "tray helper keeps previous menu when build throws");

            List<TrayItem> nullKept = TrayMenuHelper.SafeBuild(null, previous);
            Check(nullKept == previous, "tray helper keeps previous menu when builder is missing");

            Func<List<TrayItem>> nullBuilder = delegate { return null; };
            List<TrayItem> nullResult;
            Check(!TrayMenuHelper.TryBuildMenu(nullBuilder, out nullResult), "tray helper treats null menu as failure");
            Check(TrayMenuHelper.SafeBuild(nullBuilder, previous) == previous, "tray helper keeps previous menu when build returns null");

            Func<List<TrayItem>> emptyBuilder = delegate { return new List<TrayItem>(); };
            List<TrayItem> emptyResult;
            Check(TrayMenuHelper.TryBuildMenu(emptyBuilder, out emptyResult), "tray helper accepts an empty menu");
            Check(emptyResult != null && emptyResult.Count == 0, "tray helper returns the empty menu so the caller can rebuild");

            MethodInfo showMenu = typeof(TrayIcon).GetMethod("ShowMenu", BindingFlags.Instance | BindingFlags.NonPublic);
            Check(showMenu != null, "tray icon keeps a left-click ShowMenu path");
            MethodInfo rebuild = typeof(TrayIcon).GetMethod("RebuildMenu", BindingFlags.Instance | BindingFlags.NonPublic);
            Check(rebuild != null, "tray icon keeps a shared RebuildMenu path");
        }

        private static void CheckMenuItemFlags()
        {
            Check(TrayMenuHelper.EscapeAmpersands(null) == String.Empty, "ampersand escape handles null");
            Check(TrayMenuHelper.EscapeAmpersands("Preview & transcript") == "Preview && transcript", "ampersand is escaped so it shows literally");
            Check(TrayMenuHelper.EscapeAmpersands("a && b") == "a &&&& b", "existing escapes are preserved");
            Check(TrayMenuHelper.EscapeAmpersands("plain") == "plain", "text without ampersand is unchanged");

            using (ToolStripMenuItem plain = new ToolStripMenuItem(TrayMenuHelper.EscapeAmpersands("Preview & transcript")))
            {
                TrayMenuHelper.ConfigureItem(plain);
                Check(plain.ToolTipText == String.Empty, "menu item clears per-item tooltip text");
                Check(plain.Text == "Preview && transcript", "menu item keeps & literally via escaping");
            }

            using (ToolStripMenuItem header = new ToolStripMenuItem("Murmur"))
            {
                TrayMenuHelper.ConfigureItem(header);
                Check(header.ToolTipText == String.Empty, "menu helper clears tooltips on headers too");
            }

            using (ContextMenuStrip owner = new ContextMenuStrip())
            {
                owner.ShowItemToolTips = false;
                Check(!owner.ShowItemToolTips, "menu owner disables item tooltips");
            }
        }

        private static List<TrayItem> BuildNestedMenu()
        {
            List<TrayItem> items = new List<TrayItem>();
            TrayItem header = new TrayItem();
            header.Text = "Murmur · Ready";
            header.IsHeader = true;
            header.Enabled = false;
            items.Add(header);

            TrayItem separator = new TrayItem();
            separator.IsSeparator = true;
            items.Add(separator);

            TrayItem recent = new TrayItem();
            recent.Text = "Recent";
            TrayItem copied = new TrayItem();
            copied.Text = "Copied transcript";
            copied.OnClick = delegate { };
            recent.Children.Add(copied);
            TrayItem more = new TrayItem();
            more.Text = "More";
            TrayItem deeper = new TrayItem();
            deeper.Text = "Deeper";
            more.Children.Add(deeper);
            recent.Children.Add(more);
            items.Add(recent);

            TrayItem historyOption = new TrayItem();
            historyOption.Text = "Keep recent history";
            historyOption.Checked = true;
            items.Add(historyOption);
            return items;
        }

        private static void CheckTrayIconConstruction()
        {
            // Construct the real NotifyIcon and ContextMenuStrip with the icon hidden. The old code
            // assigned RenderMode = Custom here and threw NotSupportedException before the window
            // ever appeared, which the model-only tests above could not catch.
            using (TrayIcon tray = new TrayIcon(new Func<List<TrayItem>>(BuildNestedMenu), false))
            {
                ContextMenuStrip menu = tray.MenuForTests;
                Check(menu != null, "tray icon builds a real context menu");
                Check(!tray.NotifyVisibleForTests, "test tray icon stays hidden");
                tray.RefreshRegistration();
                Check(!tray.NotifyVisibleForTests, "registration refresh never displays a hidden test icon");
                Check(menu.Items.Count == 4, "tray icon builds root items");
                Check(menu.RenderMode == ToolStripRenderMode.Custom, "renderer assignment puts the root menu in custom mode");
                Check(menu.Renderer != null, "root menu keeps the dark renderer");
                Check(menu.Items[0] is ToolStripMenuItem && !menu.Items[0].Enabled, "header is a disabled menu item");
                Check(menu.Items[1] is ToolStripSeparator, "separator is a real separator");

                ToolStripMenuItem recent = menu.Items[2] as ToolStripMenuItem;
                Check(recent != null, "nested menu root exists");
                Check(recent.Text == "Recent" && recent.DropDownItems.Count == 2, "nested menu keeps its children");
                Check(recent.DropDown.RenderMode == ToolStripRenderMode.Custom, "nested menu is in custom mode without direct assignment");
                Check(ReferenceEquals(recent.DropDown.Renderer, menu.Renderer), "nested menu shares the root renderer");
                Check(recent.DropDown.Font != null, "nested menu keeps the menu font");

                ToolStripMenuItem more = recent.DropDownItems[1] as ToolStripMenuItem;
                Check(more != null && more.DropDownItems.Count == 1, "second-level nested menu is built");
                Check(more.DropDown.RenderMode == ToolStripRenderMode.Custom, "second-level menu is in custom mode");
                Check(ReferenceEquals(more.DropDown.Renderer, menu.Renderer), "second-level menu shares the root renderer");

                ToolStripMenuItem historyOption = menu.Items[3] as ToolStripMenuItem;
                Check(historyOption != null && historyOption.Checked, "checked state reaches the real menu item");
            }
        }

        private static void CheckThemeContrastAndPainting()
        {
            // Disabled text stays >= 4.5:1 on the surfaces disabled controls sit on
            // (Window/Sidebar/Card/DisabledSurface/menu Card), and the hierarchy is
            // Text > Muted (hints) > DisabledText on every surface: disabled text must
            // never outrank enabled secondary text. On Raised/Selection it keeps the
            // 3:1+ graphic floor those surfaces allow under that hierarchy.
            Check(Theme.ContrastRatio(Color.Black, Color.White) > 20.9, "contrast ratio sanity (black/white is 21)");
            Check(Theme.ContrastRatio(Theme.DisabledText, Theme.Window) >= 4.5, "disabled text vs Window >= 4.5:1");
            Check(Theme.ContrastRatio(Theme.DisabledText, Theme.Sidebar) >= 4.5, "disabled text vs Sidebar >= 4.5:1");
            Check(Theme.ContrastRatio(Theme.DisabledText, Theme.Card) >= 4.5, "disabled text vs Card >= 4.5:1");
            Check(Theme.ContrastRatio(Theme.DisabledText, Theme.Raised) >= 4.0, "disabled text vs Raised >= 4:1");
            Check(Theme.ContrastRatio(Theme.DisabledText, Theme.Selection) >= 3.0, "disabled text vs Selection >= 3:1");
            Check(Theme.ContrastRatio(Theme.DisabledText, Theme.Window) < Theme.ContrastRatio(Theme.Muted, Theme.Window), "disabled text dimmer than Muted on Window");
            Check(Theme.ContrastRatio(Theme.DisabledText, Theme.Card) < Theme.ContrastRatio(Theme.Muted, Theme.Card), "disabled text dimmer than Muted on Card");
            Check(Theme.ContrastRatio(Theme.Muted, Theme.Selection) >= 4.5, "Muted vs Selection >= 4.5:1");
            Check(Theme.ContrastRatio(Theme.Muted, Theme.Window) >= 6.0, "Muted vs Window >= 6:1 (guidance above disabled text)");
            // Checked blue reads against the window; the white tick reads against the blue.
            Check(Theme.ContrastRatio(Theme.CheckBlue, Theme.Window) >= 3.0, "checked blue vs Window >= 3:1");
            Check(Theme.ContrastRatio(Theme.CheckBlue, Theme.Card) >= 3.0, "checked blue vs Card >= 3:1");
            Check(Theme.ContrastRatio(Color.White, Theme.CheckBlue) >= 3.0, "white tick vs checked blue >= 3:1");
            // Disabled checked: dimmer blue than enabled, but the fill still clears
            // 3:1 against its surfaces and the (white) tick clears 4.5:1 on the fill.
            Check(Theme.ContrastRatio(Theme.CheckBlueDisabled, Theme.Window) >= 3.0, "disabled checked fill vs Window >= 3:1");
            Check(Theme.ContrastRatio(Theme.CheckBlueDisabled, Theme.Card) >= 3.0, "disabled checked fill vs Card >= 3:1");
            Check(Theme.ContrastRatio(Color.White, Theme.CheckBlueDisabled) >= 4.5, "white tick vs disabled checked fill >= 4.5:1");
            Check(Theme.ContrastRatio(Theme.CheckBlueDisabled, Theme.CheckBlue) >= 1.4, "disabled checked fill clearly dimmer than enabled blue");
            Check(Theme.ContrastRatio(Theme.CheckBorder, Theme.Window) >= 4.5, "unchecked outline vs Window >= 4.5:1");
            Check(Theme.ContrastRatio(Theme.CheckBorderDisabled, Theme.Window) >= 3.0, "disabled unchecked outline vs Window >= 3:1");
            // Enabled borders are the strong edge (~3:1); disabled borders are visibly
            // weaker but still perceptible, never stronger than enabled.
            Check(Theme.ContrastRatio(Theme.LineStrong, Theme.Window) >= 2.9, "enabled border (LineStrong) vs Window >= 2.9:1");
            Check(Theme.ContrastRatio(Theme.DisabledBorder, Theme.Window) >= 1.8, "disabled border vs Window >= 1.8:1");
            Check(Theme.ContrastRatio(Theme.DisabledBorder, Theme.Window) < Theme.ContrastRatio(Theme.LineStrong, Theme.Window), "disabled border weaker than enabled border");
            Check(Theme.ContrastRatio(Theme.LineStrong, Theme.Card) > Theme.ContrastRatio(Theme.DisabledBorder, Theme.Card), "enabled border stronger than disabled border on Card");
            Check(Theme.ContrastRatio(Theme.Text, Theme.Window) >= 7.0, "caption text vs Window >= 7:1");
            // Windows 11 DWM caption attributes: 34 text, 35 caption, 36 border.
            Check(Theme.DwmTextColorAttribute == 34, "DWM text colour attribute is 34");
            Check(Theme.DwmCaptionColorAttribute == 35, "DWM caption colour attribute is 35");
            Check(Theme.DwmBorderColorAttribute == 36, "DWM border colour attribute is 36");

            using (Panel panel = new Panel())
            {
                Button button = new Button { Text = "Copy", Enabled = false };
                CheckBox check = new CheckBox { Text = "Ask to record", AutoSize = true, Checked = true, Enabled = false };
                RadioButton radio = new RadioButton { Text = "Always ready", AutoSize = true, Checked = true };
                Label label = new Label { Text = "Note", Enabled = false };
                TextBox textBox = new TextBox { Text = "value", Enabled = false };
                NumericUpDown number = new NumericUpDown { Minimum = 1, Maximum = 200, Value = 25, Enabled = false };
                LinkLabel link = new LinkLabel { Text = "Open folder", Enabled = false };
                panel.Controls.Add(button);
                panel.Controls.Add(check);
                panel.Controls.Add(radio);
                panel.Controls.Add(label);
                panel.Controls.Add(textBox);
                panel.Controls.Add(number);
                panel.Controls.Add(link);
                Theme.StyleTree(panel);
                Check(Theme.IsPaintWired(button), "button gets the owner-draw painter");
                Check(button.FlatStyle == FlatStyle.Flat, "stock button restyled flat");
                Check(button.FlatAppearance.BorderColor == Theme.LineStrong, "stock button gets the strong enabled border");
                Check(Theme.IsPaintWired(check), "checkbox gets the owner-draw painter");
                Check(check.Appearance == Appearance.Normal, "checkbox appearance unchanged (Normal)");
                Check(check.AutoSize, "checkbox AutoSize preserved");
                Check(Theme.IsPaintWired(radio), "radio button gets the owner-draw painter");
                Check(Theme.IsPaintWired(label), "label gets the disabled painter");
                Check(Theme.IsPaintWired(textBox), "text box gets the disabled painter");
                Check(Theme.IsPaintWired(number), "numeric up-down gets the disabled painter");
                Check(Theme.IsPaintWired(link), "link label gets the disabled painter");
                Check(link.DisabledLinkColor == Theme.DisabledText, "disabled link colour is the legible token");
                bool editWired = false;
                bool buttonsWired = false;
                foreach (Control child in number.Controls)
                {
                    if (child.GetType().Name == "UpDownEdit") editWired = Theme.IsPaintWired(child);
                    if (child.GetType().Name == "UpDownButtons") buttonsWired = Theme.IsPaintWired(child);
                }
                Check(editWired, "numeric up-down edit child gets the disabled painter");
                Check(buttonsWired, "numeric up-down spinner child gets the painter");
            }
        }

        private static void CheckLiveCaptionLayoutAndAnimation()
        {
            // Word fade-in & prefix stability (promoting tentative -> committed must not re-fade).
            LiveCaptionAnimator anim = new LiveCaptionAnimator();
            anim.Update("best hiking", "trails near", 1.0);
            Check(anim.Tokens.Count == 4, "animator holds committed + tentative tokens");
            Check(!anim.Tokens[0].Tentative && !anim.Tokens[1].Tentative && anim.Tokens[2].Tentative && anim.Tokens[3].Tentative, "committed vs tentative flags");
            Check(anim.Tokens[2].AppearedAt == 1.0, "new word stamped at current time");

            anim.Update("best hiking trails", "near lake", 2.0);
            Check(anim.Tokens.Count == 5, "appended one word");
            Check(!anim.Tokens[2].Tentative && anim.Tokens[2].AppearedAt == 1.0, "promoted word keeps original AppearedAt (no flicker)");
            Check(anim.Tokens[4].Tentative && anim.Tokens[4].AppearedAt == 2.0, "newly appended word gets new AppearedAt");

            Check(LiveCaptionAnimator.WordOpacity(2.0, 2.0, true) == 0f, "word starts transparent at appearance");
            float mid = LiveCaptionAnimator.WordOpacity(2.0, 2.1, true);
            Check(mid > 0.3f && mid < 0.7f, "word eases in smoothly at mid-fade");
            Check(Math.Abs(LiveCaptionAnimator.WordOpacity(2.0, 2.5, true) - 1.0f) < 0.001f, "a word settles at full opacity (tentative words use the Muted colour instead)");
            Check(LiveCaptionAnimator.WordOpacity(2.0, 2.0, false) == 1f, "reduced motion skips word fade");
            Check(LiveCaptionAnimator.WordSlideOffset(2.0, 2.0, 1f, true) > 0f && LiveCaptionAnimator.WordSlideOffset(2.0, 2.5, 1f, true) == 0f, "word glides subtly into place");
            Check(LiveCaptionAnimator.WordSlideOffset(2.0, 2.0, 1f, false) == 0f, "reduced motion disables slide");

            LiveCaptionAnimator paced = new LiveCaptionAnimator();
            paced.Update("one two", "three four five", 1.0, 650);
            Check(paced.Tokens[0].AppearedAt == 1.0 && paced.Tokens[1].AppearedAt > 1.0,
                "caption shows the first new word immediately and paces the next");
            Check(paced.Tokens[4].AppearedAt <= 1.325, "a caption update finishes revealing words within half the decode interval");
            Check(LiveCaptionAnimator.WordOpacity(paced.Tokens[1].AppearedAt, 1.0, false) == 0f,
                "reduced motion still paces text without fading it");
            double thirdAppeared = paced.Tokens[2].AppearedAt;
            paced.Update("one two three", "four six", 1.2, 650);
            Check(paced.Tokens[2].AppearedAt == thirdAppeared && !paced.Tokens[2].Tentative,
                "a second decode keeps prior word timing while promoting tentative words");

            anim.SetFinal("best hiking trails near lake tahoe", 3.0);
            for (int i = 0; i < anim.Tokens.Count; i++)
                Check(!anim.Tokens[i].Tentative, "SetFinal marks every word non-tentative");

            // Two-line wrap + scrolling older lines out once > 2 lines.
            LiveCaptionAnimator many = new LiveCaptionAnimator();
            many.Update("one two three four five six seven eight nine ten", "eleven twelve", 0.0);
            Func<string, float> fixedWidth = delegate(string w) { return w.Length * 10f; };
            LiveCaptionBlock block = LiveCaptionLayout.Wrap(many.Tokens, many.VisibleWordCount(0.0), fixedWidth, 6f, 150f, 19f, 2);
            Check(block.Lines.Count == 2 && block.TrimmedOlder, "wraps to last 2 lines and trims older lines");
            LiveCaptionLine lastLine = block.Lines[block.Lines.Count - 1];
            Check(lastLine.Words[lastLine.Words.Count - 1].Text == "twelve", "last visible word is the newest word");
            Check(block.ContentWidth <= 150f && block.ContentHeight == 38f, "wrapped dimensions stay within max width");

            LiveCaptionAnimator rolling = new LiveCaptionAnimator();
            string repeated = "";
            for (int i = 0; i < LiveCaptionAnimator.MaxRetainedWords; i++) repeated += " echo";
            rolling.Update(repeated, "", 1.0, 550);
            double secondWord = rolling.Tokens[1].AppearedAt;
            rolling.Update(repeated + " echo", "", 2.0, 550);
            Check(rolling.Tokens[0].AppearedAt == secondWord && rolling.Tokens[47].AppearedAt == 2.0,
                "a rolling caption with repeated words gives the new occurrence its own reveal time");

            LiveCaptionAnimator future = new LiveCaptionAnimator();
            future.Update("old words stay", "newest", 1.0, 550);
            LiveCaptionBlock early = LiveCaptionLayout.Wrap(future.Tokens, future.VisibleWordCount(1.0), fixedWidth, 6f, 70f, 21f, 2);
            Check(early.Lines.Count == 1 && early.Lines[0].Words[0].Text == "old", "scheduled words do not wrap out already visible text");
            LiveCaptionBlock later = LiveCaptionLayout.Wrap(future.Tokens, future.VisibleWordCount(2.0), fixedWidth, 6f, 70f, 21f, 2);
            Check(later.Lines[1].Words[0].Text == "newest" && later.Lines[1].Words[0].Tentative,
                "wrapped card keeps the newest tentative word");

            LiveWordToken[] oversized = { new LiveWordToken("abcdefghijk😀", false, 0.0) };
            LiveCaptionBlock truncated = LiveCaptionLayout.Wrap(oversized, 1, fixedWidth, 0f, 30f, 21f, 2);
            Check(truncated.Lines[0].Words[0].Text == "…😀" && truncated.ContentWidth <= 30f,
                "an oversized token keeps its tail without splitting a surrogate pair");

            Size stock = new Size(136, 46);
            Size stack = LiveCaptionLayout.StackSize(stock, new Size(800, 640), 1f);
            Check(stack.Width == 364 && stack.Height == 114, "caption reserves a two-line slot under the voice pill");
            RectangleF pill = new RectangleF((stack.Width - 132) / 2f, 2, 132, 42);
            SizeF cardSize = LiveCaptionLayout.CardSize(block, stack.Width, 1f);
            Check(cardSize.Width == block.ContentWidth + 26f && cardSize.Height == block.ContentHeight + 18f,
                "card hugs the text with the mockup padding");
            SizeF shortCard = LiveCaptionLayout.CardSize(early, stack.Width, 1f);
            Check(shortCard.Width == LiveCaptionLayout.MinCardWidth, "a short caption keeps a minimum card width");
            LiveCaptionBlock wide = new LiveCaptionBlock();
            wide.ContentWidth = 900f;
            Check(LiveCaptionLayout.CardSize(wide, stack.Width, 1f).Width == LiveCaptionLayout.MaxCardWidth,
                "the card grows up to its maximum width, then wraps");
            SizeF eased = LiveCaptionLayout.Approach(new SizeF(144f, 39f), new SizeF(300f, 60f), 0.03);
            Check(eased.Width > 144f && eased.Width < 300f && eased.Height > 39f && eased.Height < 60f, "card size eases toward new text");
            Check(LiveCaptionLayout.Approach(eased, new SizeF(300f, 60f), 1.0) == new SizeF(300f, 60f), "card size settles exactly");
            RectangleF card = LiveCaptionLayout.CardBounds(pill, cardSize, stack.Width, 1f);
            Check(card.Top == pill.Bottom + 8f && card.Width >= LiveCaptionLayout.MinCardWidth,
                "caption has a separate rounded-card area across the eight pixel gap");
            Check(Math.Abs(card.Left + card.Width / 2f - (pill.Left + pill.Width / 2f)) < 0.001f,
                "voice pill and caption share a centre");

            Rectangle leftMonitor = new Rectangle(-1440, 100, 1440, 900);
            Size scaledStock = new Size(204, 69);
            Size scaledStack = LiveCaptionLayout.StackSize(scaledStock, new Size(1374, 867), 1.5f);
            Rectangle top = OverlayLayout.Place(leftMonitor, scaledStack, true, 33);
            Rectangle bottom = OverlayLayout.Place(leftMonitor, scaledStack, false, 33);
            Check(top.X < 0 && top.Top == leftMonitor.Top + 33 && bottom.Bottom == leftMonitor.Bottom - 33,
                "a 150% DPI caption stack honors both positions on a monitor with negative coordinates");
            Check(scaledStack.Height == (int)(stack.Height * 1.5f), "caption reserve scales with the voice pill");
            Size compactStack = LiveCaptionLayout.StackSize(stock, new Size(235, 94), 1f);
            Check(compactStack.Width <= 235 && compactStack.Height <= 94
                && (compactStack.Width - stock.Width) % 2 == 0, "narrow work areas clamp the stack and preserve whole-pixel waveform alignment");
        }

        private static List<string> ReferenceCaptionWords(string text)
        {
            List<string> words = new List<string>();
            if (String.IsNullOrWhiteSpace(text)) return words;
            string[] parts = text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++) words.Add(parts[i]);
            return words;
        }

        private static string BuildNumberedWords(int start, int count, string separator, string prefix, string suffix)
        {
            StringBuilder builder = new StringBuilder();
            builder.Append(prefix);
            for (int i = 0; i < count; i++)
            {
                if (i > 0) builder.Append(separator);
                builder.Append("word").Append(start + i);
            }
            builder.Append(suffix);
            return builder.ToString();
        }

        private static void CheckCaptionTail(string committed, string tentative, string label)
        {
            LiveCaptionAnimator animator = new LiveCaptionAnimator();
            animator.Update(committed, tentative, 1.0, 0);
            List<string> committedWords = ReferenceCaptionWords(committed);
            List<string> tentativeWords = ReferenceCaptionWords(tentative);
            int total = committedWords.Count + tentativeWords.Count;
            int skip = total > LiveCaptionAnimator.MaxRetainedWords ? total - LiveCaptionAnimator.MaxRetainedWords : 0;
            Check(animator.Tokens.Count == total - skip, label + ": retained word count");
            for (int i = skip; i < total; i++)
            {
                bool isTentative = i >= committedWords.Count;
                string expected = isTentative ? tentativeWords[i - committedWords.Count] : committedWords[i];
                LiveWordToken token = animator.Tokens[i - skip];
                Check(token.Text == expected && token.Tentative == isTentative,
                    label + ": retained token " + (i - skip) + " matches the reference tail");
            }
        }

        private static void CheckLiveCaptionTailParity()
        {
            CheckCaptionTail("", "", "empty caption");
            CheckCaptionTail(" \t\r\n ", "  \n", "whitespace-only caption");
            CheckCaptionTail("  hello   world\t\n", "  next\r\nwords  ", "mixed whitespace");
            CheckCaptionTail(BuildNumberedWords(0, 47, " ", "", ""), "", "47 words");
            CheckCaptionTail(BuildNumberedWords(0, 48, " ", "", ""), "", "exactly 48 words");
            CheckCaptionTail(BuildNumberedWords(0, 49, " ", "", ""), "", "49 words");
            CheckCaptionTail(" \u2026 one two ", "  three\t", "ellipsis prefix with whitespace");
            CheckCaptionTail("", BuildNumberedWords(0, 100, " ", "", ""), "100 tentative words");

            string committed480 = BuildNumberedWords(0, 480, " ", "", "");
            string tentative20 = BuildNumberedWords(480, 20, " ", "", "");
            CheckCaptionTail(committed480, tentative20, "480 committed + 20 tentative");
            LiveCaptionAnimator split = new LiveCaptionAnimator();
            split.Update(committed480, tentative20, 1.0, 0);
            Check(split.Tokens.Count == 48 && split.Tokens[0].Text == "word452"
                && split.Tokens[27].Text == "word479" && !split.Tokens[27].Tentative
                && split.Tokens[28].Text == "word480" && split.Tokens[28].Tentative
                && split.Tokens[47].Text == "word499" && split.Tokens[47].Tentative,
                "committed and tentative tails join in order with the exact tentative boundary");

            string[] separators = new string[] { " ", "   ", "\t", "\r\n", " \t\n ", "\u00A0" };
            string previousTail = null;
            for (int s = 0; s < separators.Length; s++)
            {
                string transcript = BuildNumberedWords(0, 500, separators[s], " \r\n", "\t ");
                CheckCaptionTail(transcript, "", "500-word transcript separator " + s);
                LiveCaptionAnimator longAnimator = new LiveCaptionAnimator();
                longAnimator.Update(transcript, "", 1.0, 0);
                Check(longAnimator.Tokens.Count == 48, "long transcript keeps exactly 48 words");
                Check(longAnimator.Tokens[0].Text == "word452" && longAnimator.Tokens[47].Text == "word499",
                    "long transcript keeps the exact last 48 words (" + s + ")");
                StringBuilder joined = new StringBuilder();
                for (int i = 0; i < longAnimator.Tokens.Count; i++)
                {
                    if (i > 0) joined.Append(' ');
                    joined.Append(longAnimator.Tokens[i].Text);
                }
                string tail = joined.ToString();
                if (previousTail == null) previousTail = tail;
                else Check(tail == previousTail, "whitespace variants produce identical tail tokens (" + s + ")");
            }
        }

        private static void CheckLiveCaptionSharesStockPill()
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Type type = typeof(OverlayWindow);
            MethodInfo draw = type.GetMethod("DrawVisual", fields);
            using (OverlayWindow window = new OverlayWindow())
            {
                OverlayState state = (OverlayState)type.GetField("state", fields).GetValue(window);
                state.Enter(OverlayMode.Recording, DateTime.UtcNow);
                type.GetField("targetSize", fields).SetValue(window, new SizeF(132, 42));
                type.GetField("fromSize", fields).SetValue(window, new SizeF(132, 42));
                type.GetField("voiceCanvasHeight", fields).SetValue(window, 46);
                type.GetField("workArea", fields).SetValue(window, new Rectangle(-1200, 0, 1200, 900));
                type.GetField("animate", fields).SetValue(window, false);
                WaveMotion wave = (WaveMotion)type.GetField("animatedWave", fields).GetValue(window);
                for (int i = 0; i < wave.Values.Length; i++) wave.Values[i] = (i % 7 + 1) / 8f;
                using (Bitmap stock = new Bitmap(136, 46, PixelFormat.Format32bppArgb))
                using (Graphics stockGraphics = Graphics.FromImage(stock))
                {
                    stockGraphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    draw.Invoke(window, new object[] { stockGraphics, stock.Width, stock.Height, 4.0 });
                    window.SetLiveCaption("Send the revised schedule to the whole team before Friday", "and include the latest forecast.",
                        0);
                    LiveCaptionBlock block = (LiveCaptionBlock)type.GetField("liveBlock", fields).GetValue(window);
                    Check(block.Lines.Count == 2 && block.Lines[1].Words[block.Lines[1].Words.Count - 1].Tentative,
                        "recording layout has two lines and the tentative tail");
                    using (Bitmap full = new Bitmap(window.Width, window.Height, PixelFormat.Format32bppArgb))
                    using (Graphics fullGraphics = Graphics.FromImage(full))
                    {
                        fullGraphics.SmoothingMode = stockGraphics.SmoothingMode;
                        draw.Invoke(window, new object[] { fullGraphics, full.Width, full.Height, 4.0 });
                        int offset = (full.Width - stock.Width) / 2;
                        bool match = true;
                        for (int y = 0; y < stock.Height; y++)
                            for (int x = 0; x < stock.Width; x++)
                                if (stock.GetPixel(x, y) != full.GetPixel(x + offset, y)) match = false;
                        Check(match, "caption and stock recordings render identical voice pixels");
                        Check(full.GetPixel(full.Width / 2, 48).A == 0, "space between pill and card stays transparent");
                        Check(full.GetPixel(full.Width / 2, 56).A == 255, "caption card has its own opaque background");
                    }
                    window.SetLiveCaption("", "", 0);
                    Check(type.GetField("liveBlock", fields).GetValue(window) == null,
                        "an empty revised hypothesis clears the caption");
                    Check(!window.Visible, "caption rendering stays off-screen during tests");
                }
            }
        }

        private static int WarningPixels(Bitmap bitmap, int left, int right)
        {
            int count = 0;
            for (int y = 0; y < bitmap.Height; y++)
                for (int x = Math.Max(0, left); x < Math.Min(bitmap.Width, right); x++)
                {
                    Color p = bitmap.GetPixel(x, y);
                    if (p.A > 200 && p.R > 150 && p.G > 90 && p.B < 90 && p.G < p.R) count++;
                }
            return count;
        }

        // The 14-minute warning: the pill widens around the text while the take's waveform, clock
        // and live caption card carry on, and the next mode change clears it.
        private static void CheckRecordingWarning()
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Type type = typeof(OverlayWindow);
            MethodInfo measure = type.GetMethod("Measure", BindingFlags.Static | BindingFlags.NonPublic);
            const string longWarning = "14 min \u2014 continuing at 15 min";

            FakeOverlayOps ops = new FakeOverlayOps();
            using (OverlayWindow window = new OverlayWindow(new OverlayFramePresenter(ops)))
            {
                window.SetRecordingWarning("1 min left");
                Check((string)type.GetField("caption", fields).GetValue(window) == "" && ops.UpdateCalls == 0,
                    "a warning while hidden does nothing");
                OverlayState state = (OverlayState)type.GetField("state", fields).GetValue(window);
                state.Enter(OverlayMode.Working, DateTime.UtcNow);
                window.SetRecordingWarning("1 min left");
                Check((string)type.GetField("caption", fields).GetValue(window) == "" && ops.UpdateCalls == 0,
                    "a warning outside recording does nothing");

                state.Enter(OverlayMode.Recording, DateTime.UtcNow);
                type.GetField("targetSize", fields).SetValue(window, new SizeF(132, 42));
                type.GetField("fromSize", fields).SetValue(window, new SizeF(132, 42));
                type.GetField("workArea", fields).SetValue(window, new Rectangle(0, 0, 1200, 900));
                type.GetField("animate", fields).SetValue(window, false);
                window.SetLiveCaption("hello there", "friend", 0);
                object block = type.GetField("liveBlock", fields).GetValue(window);
                Rectangle stacked = window.Bounds;
                SizeF card = (SizeF)type.GetField("cardTarget", fields).GetValue(window);
                WaveMotion wave = (WaveMotion)type.GetField("animatedWave", fields).GetValue(window);
                for (int i = 0; i < wave.Values.Length; i++) wave.Values[i] = (i % 7 + 1) / 8f;
                float[] before = (float[])wave.Values.Clone();
                type.GetField("nextWaveSample", fields).SetValue(window, 12.5);
                System.Diagnostics.Stopwatch clock = (System.Diagnostics.Stopwatch)type.GetField("animation", fields).GetValue(window);
                System.Threading.Thread.Sleep(5);
                TimeSpan elapsed = clock.Elapsed;

                foreach (string warning in new[] { "1 min left", longWarning })
                {
                    int updates = ops.UpdateCalls;
                    window.SetRecordingWarning(warning);
                    Check(ops.UpdateCalls == updates + 1, "setting a warning renders once");
                    Check(window.Mode == OverlayMode.Recording && window.AccessibleName == "Murmur: " + warning, "the warning keeps the recording mode and is announced");
                    Check(((SizeF)type.GetField("targetSize", fields).GetValue(window)).Width > 132f, "the pill widens for the warning");
                    window.SetRecordingWarning(warning);
                    Check(ops.UpdateCalls == updates + 1, "repeating the same warning does not render again");
                }
                bool sameWave = true;
                for (int i = 0; i < before.Length; i++) if (before[i] != wave.Values[i]) sameWave = false;
                Check(sameWave && (double)type.GetField("nextWaveSample", fields).GetValue(window) == 12.5 && clock.Elapsed >= elapsed,
                    "the waveform and the animation clock are not reset");
                Check(ReferenceEquals(block, type.GetField("liveBlock", fields).GetValue(window))
                    && card == (SizeF)type.GetField("cardTarget", fields).GetValue(window) && window.Bounds == stacked,
                    "the live caption card and its surface stay as they were");

                window.SetRecordingWarning(null);
                Check(window.AccessibleName == "Murmur recording" && ((SizeF)type.GetField("targetSize", fields).GetValue(window)).Width == 132f,
                    "an empty warning restores the stock pill");

                window.SetRecordingWarning("1 min left");
                window.ShowMode(OverlayMode.Hidden, null);
                Check((string)type.GetField("caption", fields).GetValue(window) == "", "the next mode change clears the warning");
            }

            // Whole text inside the pill, next to an intact waveform, at each display scale.
            using (OverlayDrawCache cache = new OverlayDrawCache())
            foreach (float scale in new[] { 1f, 1.25f, 1.5f, 1.75f, 2f, 3f })
            {
                Size stock = (Size)measure.Invoke(null, new object[] { OverlayMode.Recording, "", scale, cache });
                foreach (string warning in new[] { "1 min left", longWarning })
                {
                    string label = " (" + warning.Length + " chars at " + scale + ")";
                    Size pill = (Size)measure.Invoke(null, new object[] { OverlayMode.Recording, warning, scale, cache });
                    float drawScale = pill.Height / OverlayMotion.Height;
                    float room = pill.Width - 14f * drawScale - OverlayMotion.RecordingWidth * drawScale;
                    Check(pill.Height == stock.Height && (pill.Width - stock.Width) % 2 == 0 && pill.Width <= LiveCaptionLayout.MaxCardWidth * scale + 2f,
                        "warning pill keeps the height and pixel alignment" + label);
                    Check(room >= cache.MeasureTextWidth(warning, drawScale), "warning fits without trimming" + label);
                    using (Bitmap frame = new Bitmap(pill.Width, pill.Height, PixelFormat.Format32bppArgb))
                    using (Graphics g = Graphics.FromImage(frame))
                    {
                        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                        RectangleF bounds = new RectangleF(0, 0, pill.Width, pill.Height);
                        OverlayVisual.Pill(g, bounds, 1f, false, cache);
                        OverlayVisual.Content(g, bounds, OverlayMode.Recording, false, warning,
                            new float[OverlayMotion.Bars], 0f, 0f, 1.0, 1f, false, cache);
                        Check(WarningPixels(frame, stock.Width, pill.Width) > 20, "warning text is drawn in the warning colour" + label);
                        Check(WarningPixels(frame, (int)(26f * drawScale), stock.Width - 4) == 0, "warning text stays off the waveform" + label);
                        Check(WarningPixels(frame, pill.Width - (int)(10f * scale), pill.Width) == 0, "warning text stays off the pill's end" + label);
                    }
                }
            }
        }

        private static OverlayWindow RecordingOverlayForTests(bool top, bool animate)
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Type type = typeof(OverlayWindow);
            OverlayWindow window = new OverlayWindow();
            window.PlaceAtTop = top;
            ((OverlayState)type.GetField("state", fields).GetValue(window)).Enter(OverlayMode.Recording, DateTime.UtcNow);
            type.GetField("targetSize", fields).SetValue(window, new SizeF(132, 42));
            type.GetField("fromSize", fields).SetValue(window, new SizeF(132, 42));
            type.GetField("workArea", fields).SetValue(window, new Rectangle(-1200, 0, 1200, 900));
            type.GetField("animate", fields).SetValue(window, animate);
            type.GetMethod("ApplyBounds", fields).Invoke(window, new object[] { false });
            return window;
        }

        private static RectangleF OnScreen(OverlayWindow window, RectangleF local)
        {
            local.Offset(window.Left, window.Top);
            return local;
        }

        private static int MaxRed(Bitmap bitmap, RectangleF area)
        {
            int max = 0;
            for (int y = Math.Max(0, (int)area.Top); y < Math.Min(bitmap.Height, (int)Math.Ceiling(area.Bottom)); y++)
                for (int x = Math.Max(0, (int)area.Left); x < Math.Min(bitmap.Width, (int)Math.Ceiling(area.Right)); x++)
                {
                    Color pixel = bitmap.GetPixel(x, y);
                    if (pixel.A == 255 && pixel.R > max) max = pixel.R;
                }
            return max;
        }

        // Every live-preview mode keeps the Claude-mode recording pill (same rect, same pixels);
        // the caption is a separate card under it, capped at two lines, with a muted tentative tail.
        private static void CheckCaptionLayoutMatchesClaudeMode()
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Type type = typeof(OverlayWindow);
            const string committed = "Before the end of Friday afternoon let's send the revised launch plan and the budget notes to the whole team on Tuesday morning and then ask";
            const string tentative = "everyone for feedback";
            foreach (bool top in new[] { true, false })
            {
                using (OverlayWindow claude = RecordingOverlayForTests(top, false))
                using (OverlayWindow caption = RecordingOverlayForTests(top, false))
                {
                    RectangleF claudePill = OnScreen(claude, claude.PillRect(claude.Width, 4.0));
                    Check(claude.Width == 136 && claude.Height == 46, "Claude-mode recording surface is the stock 136x46");
                    caption.SetLiveCaption(committed, tentative, 0);
                    RectangleF captionPill = OnScreen(caption, caption.PillRect(caption.Width, 4.0));
                    Check(captionPill.Size == claudePill.Size && captionPill.X == claudePill.X,
                        "live caption keeps the Claude-mode pill size and horizontal position (" + (top ? "top" : "bottom") + ")");
                    LiveCaptionBlock block = (LiveCaptionBlock)type.GetField("liveBlock", fields).GetValue(caption);
                    Check(block.Lines.Count == 2 && block.TrimmedOlder, "a long caption is capped at two lines and drops the oldest (" + block.Lines.Count + ")");
                    LiveCaptionLine last = block.Lines[1];
                    Check(last.Words[last.Words.Count - 1].Text == "feedback" && last.Words[last.Words.Count - 1].Tentative,
                        "the newest tentative word stays visible");
                    RectangleF card = OnScreen(caption, caption.CardRect(caption.PillRect(caption.Width, 4.0), caption.Width));
                    Check(Math.Abs(card.Top - (captionPill.Bottom + 8f)) < 0.01f, "caption card sits 8px under the pill");
                    Check(Math.Abs(card.Height - (2 * LiveCaptionLayout.LineHeight + 2 * LiveCaptionLayout.VerticalPadding)) < 0.01f
                        && card.Width <= LiveCaptionLayout.MaxCardWidth, "two-line card height and width cap");
                    Check(Math.Abs(card.Left + card.Width / 2f - (captionPill.Left + captionPill.Width / 2f)) < 0.01f,
                        "card centred under the pill");
                    if (top)
                        Check(captionPill.Y == claudePill.Y, "at the top of the screen the pill does not move and the card goes below");
                    else
                        Check(captionPill.Y < claudePill.Y && card.Bottom <= 900 - 22, "at the bottom the pill moves up so the card stays on-screen");

                    // Tentative styling: committed words bright (Text), the tentative tail Muted.
                    using (Bitmap frame = new Bitmap(caption.Width, caption.Height, PixelFormat.Format32bppArgb))
                    using (Graphics g = Graphics.FromImage(frame))
                    {
                        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                        type.GetMethod("DrawVisual", fields).Invoke(caption, new object[] { g, frame.Width, frame.Height, 4.0 });
                        RectangleF local = caption.CardRect(caption.PillRect(caption.Width, 4.0), caption.Width);
                        float lineTop = local.Top + LiveCaptionLayout.VerticalPadding;
                        float lineLeft = local.Left + (local.Width - last.Width) / 2f;
                        LiveWordPlacement firstWord = block.Lines[0].Words[0];
                        float firstLeft = local.Left + (local.Width - block.Lines[0].Width) / 2f;
                        int bright = MaxRed(frame, new RectangleF(firstLeft + firstWord.X, lineTop, firstWord.Width, LiveCaptionLayout.LineHeight));
                        LiveWordPlacement tail = last.Words[last.Words.Count - 1];
                        int muted = MaxRed(frame, new RectangleF(lineLeft + tail.X, lineTop + LiveCaptionLayout.LineHeight, tail.Width, LiveCaptionLayout.LineHeight));
                        Check(bright >= Theme.Text.R - 24 && muted <= Theme.Muted.R + 6 && muted >= Theme.Muted.R - 40,
                            "committed words render bright and the tentative tail muted (" + bright + ", " + muted + ")");
                    }
                }
            }

            // Live typing only: no caption is ever sent, so the surface is exactly the Claude-mode one.
            using (OverlayWindow typing = RecordingOverlayForTests(false, false))
                Check(typing.Width == 136 && typing.Height == 46 && type.GetField("liveBlock", fields).GetValue(typing) == null,
                    "live-typing-only recording shows the stock pill with no caption");

            // Bottom edge with motion: the pill glides up instead of jumping, and the reserved
            // caption slot stays for the rest of the take while a dropped caption fades out.
            using (OverlayWindow glide = RecordingOverlayForTests(false, true))
            {
                int stockTop = glide.Top;
                glide.SetLiveCaption("hello there", "friend", 0);
                float lift = (float)type.GetField("liftFrom", fields).GetValue(glide);
                Check(Math.Abs(lift - (stockTop - glide.Top)) < 0.01f && lift > 0f, "the pill starts where it was and glides up");
                RectangleF startPill = OnScreen(glide, glide.PillRect(glide.Width, 4.0));
                Check(Math.Abs(startPill.Top - (stockTop + 2f)) < 1.5f, "no visible jump when the caption appears");
                Rectangle stacked = glide.Bounds;
                glide.SetLiveCaption("", "", 0);
                Check(glide.Bounds == stacked && type.GetField("fadingBlock", fields).GetValue(glide) != null,
                    "a dropped caption fades out without moving the pill back down");
            }
        }
    }
}
