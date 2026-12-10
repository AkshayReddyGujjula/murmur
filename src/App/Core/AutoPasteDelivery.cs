namespace Murmur.App.Core
{
    public enum PasteProgress { WaitingForKeys, Sent, Skipped }

    // A completion may arrive while Ctrl is still held from the stop shortcut.
    // Retry only that condition, for at most one second, and never paste twice.
    // With a release injector, keys still held after ReleaseAfterMilliseconds
    // are released synthetically and the paste is sent once.
    //
    // The wait is measured in attempt time, not wall time: each gap between
    // attempts counts for at most MaxStepMilliseconds. UI-thread work after
    // BeginAutoPaste (history persistence, a GC pause) delays the next timer
    // tick but cannot use up the wait, so the first tick after a stall still
    // gets a real attempt instead of being skipped unseen. (Program makes the
    // first attempt synchronously inside BeginAutoPaste, at about 0 ms.)
    public sealed class AutoPasteDelivery
    {
        public const long ReleaseAfterMilliseconds = 600;
        public const long DeadlineMilliseconds = 1000;
        public const long MaxStepMilliseconds = 100;
        private bool finished;
        private bool started;
        private long lastElapsed;
        private long waited;

        public PasteProgress Attempt(long elapsedMilliseconds, AutoPaste.Injector send, out string error)
        {
            return Attempt(elapsedMilliseconds, send, null, out error);
        }

        public PasteProgress Attempt(long elapsedMilliseconds, AutoPaste.Injector send, AutoPaste.Injector sendReleasingHeldKeys, out string error)
        {
            error = null;
            if (finished) return PasteProgress.Skipped;
            // The first attempt counts wall time, so a delivery that first runs
            // after the deadline never pastes; later gaps are capped.
            long step = started ? elapsedMilliseconds - lastElapsed : elapsedMilliseconds;
            if (step < 0) step = 0;
            if (started && step > MaxStepMilliseconds) step = MaxStepMilliseconds;
            waited += step;
            lastElapsed = elapsedMilliseconds;
            started = true;
            if (waited >= DeadlineMilliseconds)
            {
                finished = true;
                error = "Auto-paste skipped: timed out waiting for shortcut keys.";
                return PasteProgress.Skipped;
            }
            bool release = sendReleasingHeldKeys != null && waited >= ReleaseAfterMilliseconds;
            if ((release ? sendReleasingHeldKeys : send)(out error))
            {
                finished = true;
                return PasteProgress.Sent;
            }
            if (!release && error == AutoPaste.KeysHeldError)
                return PasteProgress.WaitingForKeys;
            finished = true;
            return PasteProgress.Skipped;
        }
    }
}
