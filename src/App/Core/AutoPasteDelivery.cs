namespace Murmur.App.Core
{
    public enum PasteProgress { WaitingForKeys, Sent, Skipped }

    // A completion may arrive while Ctrl is still held from the stop shortcut.
    // Retry only that condition, for at most one second, and never paste twice.
    // With a release injector, keys still held after ReleaseAfterMilliseconds
    // are released synthetically and the paste is sent once.
    public sealed class AutoPasteDelivery
    {
        public const long ReleaseAfterMilliseconds = 600;
        private bool finished;

        public PasteProgress Attempt(long elapsedMilliseconds, AutoPaste.Injector send, out string error)
        {
            return Attempt(elapsedMilliseconds, send, null, out error);
        }

        public PasteProgress Attempt(long elapsedMilliseconds, AutoPaste.Injector send, AutoPaste.Injector sendReleasingHeldKeys, out string error)
        {
            error = null;
            if (finished) return PasteProgress.Skipped;
            if (elapsedMilliseconds >= 1000)
            {
                finished = true;
                error = "Auto-paste skipped: timed out waiting for shortcut keys.";
                return PasteProgress.Skipped;
            }
            bool release = sendReleasingHeldKeys != null && elapsedMilliseconds >= ReleaseAfterMilliseconds;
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
