using System;
using System.Collections.Generic;

namespace Murmur.App.Ui
{
    // Which alert the pill shows and how far it is stretched for it. Pure: every method gets the time,
    // so a frame depends only on when things happened. Lengths are pixels.
    internal sealed class PillAlertLayer
    {
        internal const double OpenDamping = 0.56, OpenSpeed = 17, ShutDamping = 0.80, ShutSpeed = 20;
        internal const float Overshoot = 1.13f;         // the opening spring goes 12% past its target
        internal const double AfterResultSeconds = 0.38; // the X or tick is drawn before the pill opens
        private const double FadeOutSeconds = 0.12;
        private const double SettledSeconds = 1.2;

        internal PillAlertText Current;
        internal PillAlertText Leaving;                 // the text that is fading out
        private readonly List<PillAlertText> waiting = new List<PillAlertText>();
        private double startAt, endAt, leavingSince, moveAt;
        private float leavingOpacity, from, to, leadFrom, leadTo;
        private bool opening;

        internal PillAlertLayer() { Clear(); }

        internal double EndAt { get { return waiting.Count > 0 || Current == null ? Double.MaxValue : endAt; } }
        internal float Widest { get { return Math.Max(from, to + Math.Max(0f, to - from) * (Overshoot - 1f)); } }
        internal bool IsIdle(double now) { return Current == null && to == 0f && now - moveAt >= SettledSeconds; }
        internal bool IsMoving(double now) { return now < Math.Max(startAt, moveAt) + SettledSeconds || (Current != null && now > endAt - 0.3); }

        internal bool Holds(PillAlert alert)
        {
            return (Current != null && Current.Alert == alert) || waiting.Exists(delegate(PillAlertText t) { return t.Alert == alert; });
        }

        internal void Clear()
        {
            Current = null;
            Leaving = null;
            waiting.Clear();
            from = to = 0f;
            startAt = endAt = leavingSince = moveAt = Double.MinValue / 2;
        }

        // A newer alert replaces the old one, but a warning waits for an error. One that stays true
        // comes back afterwards. True when the shown alert changed: the caller then calls MoveTo.
        internal bool Show(PillAlertText alert, double now, double delay, bool animate)
        {
            waiting.RemoveAll(delegate(PillAlertText t) { return t.Alert == alert.Alert; });
            if (Current != null && Current.IsError && !alert.IsError)
            {
                waiting.Add(alert);
                return false;
            }
            if (Current != null && Current.Alert == alert.Alert && Current.Text == alert.Text)
            {
                if (!Current.Stays) endAt = Math.Max(endAt, now + alert.Seconds);
                return false;
            }
            if (Current != null && Current.Stays && Current.Alert != alert.Alert) waiting.Add(Current);
            Replace(alert, now, delay, animate);
            return true;
        }

        // It is no longer true. True when the shown alert changed.
        internal bool End(PillAlert alert, double now, bool animate)
        {
            waiting.RemoveAll(delegate(PillAlertText t) { return t.Alert == alert; });
            return Current != null && Current.Alert == alert && Next(now, animate);
        }

        // The recording is over, and with it what was only true while recording.
        internal bool EndStanding(double now, bool animate)
        {
            waiting.RemoveAll(delegate(PillAlertText t) { return t.Stays; });
            return Current != null && Current.Stays && Next(now, animate);
        }

        // Call once a frame. keepLast: a finished take's pill fades out as a whole, with its last alert.
        internal bool Tick(double now, bool keepLast, bool animate)
        {
            if (Current == null || now < endAt || (keepLast && waiting.Count == 0)) return false;
            return Next(now, animate);
        }

        private bool Next(double now, bool animate)
        {
            PillAlertText next = null;
            if (waiting.Count > 0)
            {
                next = waiting[waiting.Count - 1];
                waiting.RemoveAt(waiting.Count - 1);
            }
            Replace(next, now, 0, animate);
            return true;
        }

        private void Replace(PillAlertText next, double now, double delay, bool animate)
        {
            leavingOpacity = animate ? Opacity(now, true) : 0f;
            Leaving = Current;
            leavingSince = now;
            Current = next;
            startAt = now + (animate ? delay : 0);
            endAt = next == null || next.Stays ? Double.MaxValue : startAt + next.Seconds;
        }

        // Stretches to width, with the text starting at lead, from wherever the pill is now.
        internal void MoveTo(float width, float lead, double now, bool animate)
        {
            if (Current == null) lead = leadTo; // a text that is leaving stays where it is
            if (width == to && lead == leadTo) return;
            bool closed = to == 0f && Extension(now, animate) < 0.5f;
            float current = Extension(now, animate);
            leadFrom = closed ? lead : Lead(now, animate);
            from = current;
            opening = width > from;
            to = width;
            leadTo = lead;
            moveAt = Math.Max(now, Current == null ? now : startAt);
        }

        // Another display scale: the same stretch, measured again, without moving.
        internal void Resize(float width, float lead)
        {
            from = to = width;
            leadFrom = leadTo = lead;
        }

        private float Progress(double now, bool animate)
        {
            if (!animate) return 1f;
            return opening ? OverlayMotion.Spring(now - moveAt, OpenDamping, OpenSpeed) : OverlayMotion.Spring(now - moveAt, ShutDamping, ShutSpeed);
        }

        internal float Extension(double now, bool animate) { return Math.Max(0f, from + (to - from) * Progress(now, animate)); }

        internal float Lead(double now, bool animate) { return leadFrom + (leadTo - leadFrom) * Math.Min(1f, Progress(now, animate)); }

        // Rubber keeps its volume: while it is pulled wider it gets a little lower.
        internal float Squash(double now, bool animate, float scale)
        {
            if (!animate) return 1f;
            float speed = opening ? OverlayMotion.SpringSpeed(now - moveAt, OpenDamping, OpenSpeed) : OverlayMotion.SpringSpeed(now - moveAt, ShutDamping, ShutSpeed);
            float amount = Math.Min(1f, Math.Abs(to - from) / (40f * scale));
            return 1f - amount * (speed >= 0f ? 0.15f * speed : 0.30f * speed);
        }

        internal float Opacity(double now, bool animate)
        {
            if (Current == null) return 0f;
            return animate ? OverlayMotion.Ease((now - startAt - 0.09) / 0.18) : 1f;
        }

        internal float LeavingOpacity(double now, bool animate)
        {
            if (Leaving == null || !animate) return 0f;
            float left = leavingOpacity * (1f - OverlayMotion.Ease((now - leavingSince) / FadeOutSeconds));
            if (left <= 0f) Leaving = null;
            return left;
        }

        // The text slides out from behind the waveform: 1 = still hidden, 0 = in place.
        internal float Slide(double now, bool animate)
        {
            return animate ? 1f - Math.Min(1.15f, OverlayMotion.Spring(now - startAt - 0.06, OpenDamping, OpenSpeed)) : 0f;
        }
    }
}
