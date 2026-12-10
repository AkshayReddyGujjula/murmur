using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Murmur.App.Core;
using Murmur.App.Local;
using Murmur.App.Ui;

namespace Murmur.App
{
    // Live preview orchestration for offline (local) takes. Lives in its own partial file so
    // Program.cs stays small and self-contained.
    internal sealed partial class TrayApp
    {
        private System.Windows.Forms.Timer _livePreviewTimer;
        private System.Windows.Forms.Timer _liveTypeTimer;
        private LivePreviewScheduler _liveScheduler;
        private LocalAgreementCommitter _liveCommitter;
        private LiveTypingCommandGuard _liveCommandGuard;
        private LiveTypingTarget _liveTarget;
        private readonly Queue<string> _liveTypeQueue = new Queue<string>();
        private readonly StringBuilder _liveTypedBuilder = new StringBuilder();
        private string _liveHeldPrefixWord;
        private int _livePreviewTakeId;
        private LivePreviewMode _liveActiveMode;
        private ulong _liveNextRevision;
        private ulong _liveLastAppliedRevision;
        private bool _liveInFlight;
        private bool _liveTypingEligible;
        private bool _liveTypingFocusLost;
        private bool _liveTypingPausedForCommand;
        private bool _liveShownCaption;

        private void StartLocalLivePreview(int takeId)
        {
            StopLocalLivePreviewTimers();
            ClearLiveTakeState();

            LivePreviewMode mode = _settings.LivePreview;
            if (mode == LivePreviewMode.Off || !_takeLocal) return;

            LocalTranscriber local = EnsureLocal();
            LocalModelTier tier;
            AsrBackend backend;
            long freeVramMiB;
            if (!local.TryGetPlanInfo(out tier, out backend, out freeVramMiB)) return;

            LivePreviewScheduler scheduler = new LivePreviewScheduler(WindowsPowerStateProvider.Instance, false);
            string disabledReason;
            if (!scheduler.BeginTake(tier, backend, freeVramMiB, IsMeetingActive, out disabledReason))
            {
                _log.Info("Live preview skipped for take " + takeId + ": " + disabledReason);
                return;
            }

            _liveScheduler = scheduler;
            _liveCommitter = new LocalAgreementCommitter();
            _livePreviewTakeId = takeId;
            _liveActiveMode = mode;
            _liveNextRevision = 0;
            _liveLastAppliedRevision = 0;
            _liveInFlight = false;

            bool wantsTyping = mode == LivePreviewMode.TypeLive || mode == LivePreviewMode.Both;
            if (wantsTyping)
            {
                try { ReloadTextRules(false); }
                catch (Exception) { }
                _liveCommandGuard = new LiveTypingCommandGuard(_textRules);
                string targetReason;
                _liveTarget = _takeTarget != null
                    ? UnicodeTextInjector.InspectTarget(_takeTarget.Window, _takeTarget.Focus, out targetReason)
                    : UnicodeTextInjector.CaptureAndCheck(out targetReason);
                _liveTypingEligible = _liveTarget != null;
                if (!_liveTypingEligible)
                {
                    _log.Info("Live typing disabled for take " + takeId + ": " + targetReason);
                }
                else
                {
                    OverlayLivePreviewKind initialKind = mode == LivePreviewMode.Both
                        ? OverlayLivePreviewKind.TypingLiveTentative
                        : OverlayLivePreviewKind.TypingLive;
                    _overlay.SetLivePreview(initialKind, "", "");
                    _liveShownCaption = true;
                }
            }

            if (_livePreviewTimer == null)
            {
                _livePreviewTimer = new System.Windows.Forms.Timer();
                _livePreviewTimer.Interval = 250; // <= 4 Hz poll/update cadence, stopped whenever idle
                _livePreviewTimer.Tick += OnLivePreviewTick;
            }
            _livePreviewTimer.Start();
        }

        private void OnLivePreviewTick(object sender, EventArgs e)
        {
            if (_disposed || _takeId == 0 || !_takeLocal || _stopping || _livePreviewTakeId != _takeId || _liveScheduler == null)
            {
                StopLocalLivePreviewTimers();
                return;
            }
            if (_liveScheduler.DisabledForTake)
            {
                StopLocalLivePreviewTimers();
                return;
            }
            if (_liveInFlight) return;

            int totalSamples = _takeAudio.SampleCount;
            long totalAudioMs = totalSamples * 1000L / TranscribeRequest.SampleRate;
            PreviewWindowPlan plan = _liveScheduler.PlanNext(totalAudioMs, _liveCommitter.CommittedEndMs, false, IsMeetingActive);
            if (!plan.ShouldRun)
            {
                if (_liveScheduler.DisabledForTake)
                {
                    _log.Info("Live preview paused mid-take: " + _liveScheduler.DisabledReason);
                    StopLocalLivePreviewTimers();
                }
                return;
            }

            float[] windowPcm = _takeAudio.SnapshotFloat32(plan.StartSample, plan.SampleCount);
            if (windowPcm == null || windowPcm.Length == 0 || !TranscriberPolicy.HasSound(windowPcm)) return;

            int takeId = _takeId;
            ulong revision = ++_liveNextRevision;
            string[] vocabulary = VocabularyTerms();
            LocalTranscriber local = EnsureLocal();
            _liveInFlight = true;

            ThreadPool.QueueUserWorkItem(delegate
            {
                AsrPreviewResult result;
                try
                {
                    result = local.Preview(windowPcm, plan.WindowStartMs, revision, vocabulary, 8000);
                }
                catch (Exception error)
                {
                    result = AsrPreviewResult.Failure(0, revision, plan.WindowStartMs, AsrError.RunFailed, error.GetType().Name);
                }
                Post(delegate { OnLivePreviewResult(takeId, plan.WindowStartMs, plan.WindowEndMs, result); });
            });
        }

        private void OnLivePreviewResult(int takeId, long windowStartMs, long windowEndMs, AsrPreviewResult result)
        {
            _liveInFlight = false;
            if (_disposed || takeId != _takeId || takeId != _livePreviewTakeId || !_takeLocal || _stopping || _liveScheduler == null)
                return;
            if (result == null || result.Revision <= _liveLastAppliedRevision)
                return;
            if (result.Aborted || result.Error == AsrError.Cancelled || result.Error == AsrError.NotLoaded)
                return;

            _liveLastAppliedRevision = result.Revision;
            _liveScheduler.RecordObservation(result.RunMs, result.AudioMs, result.Ok, result.Aborted);
            if (_liveScheduler.DisabledForTake)
            {
                _log.Info("Live preview paused mid-take: " + _liveScheduler.DisabledReason);
                StopLocalLivePreviewTimers();
                return;
            }
            if (!result.Ok) return;

            LiveAgreementUpdate update = _liveCommitter.Update(result.Words, result.Text, windowStartMs, windowEndMs, _liveScheduler.MaxWindowMs);
            ApplyLivePreviewUpdate(update);
        }

        private void ApplyLivePreviewUpdate(LiveAgreementUpdate update)
        {
            bool typingMode = _liveActiveMode == LivePreviewMode.TypeLive || _liveActiveMode == LivePreviewMode.Both;
            bool typingActive = typingMode && _liveTypingEligible && !_liveTypingFocusLost && !_liveTypingPausedForCommand;

            if (typingActive)
            {
                if (_liveCommandGuard != null
                    && (_liveCommandGuard.ContainsCommandOrCorrection(update.NewlyCommittedText)
                        || _liveCommandGuard.ContainsCommandOrCorrection(update.TentativeText)))
                {
                    _liveTypingPausedForCommand = true;
                    _liveHeldPrefixWord = null;
                    _liveTypeQueue.Clear();
                    StopLiveTypeTimer();
                    _log.Info("Live typing paused: voice command or self-correction detected; final pass will reconcile.");
                }
                else if (update.CommittedChanged && !String.IsNullOrWhiteSpace(update.NewlyCommittedText))
                {
                    EnqueueCommittedForTyping(update.NewlyCommittedText);
                }
            }

            if (_liveActiveMode == LivePreviewMode.CaptionPill)
            {
                if (!String.IsNullOrEmpty(update.CommittedText) || !String.IsNullOrEmpty(update.TentativeText))
                {
                    _overlay.SetLivePreview(OverlayLivePreviewKind.Caption, update.CommittedText, update.TentativeText);
                    _liveShownCaption = true;
                }
            }
            else if (_liveActiveMode == LivePreviewMode.Both)
            {
                if (_liveTypingEligible && !_liveTypingFocusLost && !_liveTypingPausedForCommand)
                {
                    string untypedTentative = BuildUntypedPreview(update.TentativeText);
                    _overlay.SetLivePreview(OverlayLivePreviewKind.TypingLiveTentative, "", untypedTentative);
                    _liveShownCaption = true;
                }
                else if (!String.IsNullOrEmpty(update.CommittedText) || !String.IsNullOrEmpty(update.TentativeText))
                {
                    // Fallback to caption pill when live typing was blocked/paused (e.g. terminal or voice command).
                    _overlay.SetLivePreview(OverlayLivePreviewKind.Caption, update.CommittedText, update.TentativeText);
                    _liveShownCaption = true;
                }
            }
            else if (_liveActiveMode == LivePreviewMode.TypeLive)
            {
                if (_liveTypingEligible && !_liveTypingFocusLost && !_liveTypingPausedForCommand)
                {
                    _overlay.SetLivePreview(OverlayLivePreviewKind.TypingLive, "", "");
                    _liveShownCaption = true;
                }
            }
        }

        private string BuildUntypedPreview(string tentative)
        {
            StringBuilder sb = new StringBuilder();
            if (!String.IsNullOrEmpty(_liveHeldPrefixWord)) sb.Append(_liveHeldPrefixWord);
            foreach (string queued in _liveTypeQueue)
            {
                string trimmed = queued.Trim();
                if (trimmed.Length == 0) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(trimmed);
            }
            if (!String.IsNullOrEmpty(tentative))
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(tentative);
            }
            return sb.ToString();
        }

        private void EnqueueCommittedForTyping(string newlyCommitted)
        {
            string[] words = newlyCommitted.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) return;

            List<string> ready = new List<string>(words.Length + 1);
            if (!String.IsNullOrEmpty(_liveHeldPrefixWord))
            {
                string combined = _liveHeldPrefixWord + " " + words[0];
                if (_liveCommandGuard != null && _liveCommandGuard.ContainsCommandOrCorrection(combined))
                {
                    _liveTypingPausedForCommand = true;
                    _liveHeldPrefixWord = null;
                    _liveTypeQueue.Clear();
                    StopLiveTypeTimer();
                    return;
                }
                ready.Add(_liveHeldPrefixWord);
                _liveHeldPrefixWord = null;
            }
            for (int i = 0; i < words.Length; i++) ready.Add(words[i]);

            // Hold back the final word by one update if it starts a multi-word voice command (e.g. "scratch" before "that").
            if (ready.Count > 0 && _liveCommandGuard != null && _liveCommandGuard.EndsWithCommandPrefix(ready[ready.Count - 1]))
            {
                _liveHeldPrefixWord = ready[ready.Count - 1];
                ready.RemoveAt(ready.Count - 1);
            }

            for (int i = 0; i < ready.Count; i++)
            {
                string sanitized = UnicodeTextInjector.SanitizeForTyping(ready[i]);
                if (sanitized.Length > 0) _liveTypeQueue.Enqueue(sanitized);
            }
            if (_liveTypeQueue.Count > 0) EnsureLiveTypeTimer();
        }

        private void EnsureLiveTypeTimer()
        {
            if (_liveTypeTimer == null)
            {
                _liveTypeTimer = new System.Windows.Forms.Timer();
                _liveTypeTimer.Interval = 12; // paced inter-word typing (~12 ms) so apps never drop input
                _liveTypeTimer.Tick += OnLiveTypeTick;
            }
            if (!_liveTypeTimer.Enabled) _liveTypeTimer.Start();
        }

        private void OnLiveTypeTick(object sender, EventArgs e)
        {
            if (_disposed || _takeId == 0 || !_takeLocal || _stopping || _livePreviewTakeId != _takeId
                || !_liveTypingEligible || _liveTypingFocusLost || _liveTypingPausedForCommand
                || _liveTypeQueue.Count == 0)
            {
                StopLiveTypeTimer();
                return;
            }

            string word = _liveTypeQueue.Peek();
            string chunk = (_liveTypedBuilder.Length > 0 && !AttachesLeftForTyping(word[0])) ? (" " + word) : word;
            bool focusLost;
            string error;
            if (!UnicodeTextInjector.TrySendGuarded(_liveTarget, 0, chunk, out focusLost, out error))
            {
                if (focusLost)
                {
                    _liveTypingFocusLost = true;
                    _liveTypeQueue.Clear();
                    _liveHeldPrefixWord = null;
                    StopLiveTypeTimer();
                    _log.Info("Live typing stopped: " + error);
                }
                // If only a modifier key was temporarily held, keep the word queued and retry on the next tick.
                return;
            }
            _liveTypeQueue.Dequeue();
            _liveTypedBuilder.Append(chunk);
            if (_liveTypeQueue.Count == 0) StopLiveTypeTimer();
        }

        private static bool AttachesLeftForTyping(char c)
        {
            return c == ',' || c == '.' || c == '!' || c == '?' || c == ';' || c == ':';
        }

        // Called at key-up before starting the final local transcription: aborts any in-flight
        // preview immediately so the final decode is never delayed, while preserving the live-typed
        // record for final reconciliation. Returns committed caption text to hold steady if Caption pill was visible.
        private string StopLocalLivePreviewForFinal()
        {
            StopLocalLivePreviewTimers();
            _liveTypeQueue.Clear();
            _liveHeldPrefixWord = null;
            if (_local != null) _local.CancelPreview();
            _liveInFlight = false;
            if (_liveShownCaption && _liveCommitter != null
                && (_liveActiveMode == LivePreviewMode.CaptionPill
                    || (_liveActiveMode == LivePreviewMode.Both && _liveTypedBuilder.Length == 0)))
                return _liveCommitter.CommittedText;
            return null;
        }

        private void CancelLocalLivePreview()
        {
            StopLocalLivePreviewTimers();
            if (_local != null) _local.CancelPreview();
            ClearLiveTakeState();
        }

        private void ResetLocalLivePreviewUi()
        {
            StopLocalLivePreviewTimers();
            ClearLiveTakeState();
        }

        // Returns true if live typing handled final delivery (exact match, tail patch, paste/deliver
        // remainder, or clipboard fallback). Returns false when nothing was typed live so Deliver() runs normally.
        private bool TryDeliverLiveTypedTake(int id, string finalText, TakeTarget origin, bool rescued, bool pressEnter, bool hasLineBreakCommand)
        {
            if (id != _livePreviewTakeId || _liveTypedBuilder.Length == 0)
                return false;

            string typedText = _liveTypedBuilder.ToString();
            bool focusLost = _liveTypingFocusLost;
            bool targetValid = false;
            bool targetPassword = false;
            if (!focusLost && _liveTarget != null)
            {
                bool liveLost;
                string reason;
                targetValid = UnicodeTextInjector.CheckTargetLive(_liveTarget, false, out liveLost, out targetPassword, out reason);
                if (liveLost) focusLost = true;
            }

            ReconcilePlan plan = LiveTypingReconciler.Plan(typedText, finalText, focusLost, targetValid, targetPassword);
            if (plan.Action == ReconcileAction.DeliverNormally)
                return false;

            string note = rescued ? " · transcribed locally" : "";
            LiveTypingTarget target = _liveTarget;
            EndTakeUi(false);
            if (rescued) NoteRescue();
            if (!_settings.KeepHistory) _lastTranscript = finalText;

            try
            {
                if (plan.Action == ReconcileAction.RefusePassword)
                {
                    _log.Info("Live typing reconciliation refused: password field.");
                    _lastResultNotice = "Not pasted into a password field - copy it from Recent";
                    _overlay.ShowResult(false, "Not pasted into a password field");
                }
                else if (plan.Action == ReconcileAction.ExactMatch)
                {
                    _log.Info("Live typing exact match (" + finalText.Length + " chars).");
                    if (pressEnter) _log.Info("Enter after live typing skipped: live typing never sends Enter automatically.");
                    _lastResultNotice = null;
                    _overlay.ShowResult(true, plan.OverlayMessage + note);
                }
                else if (plan.Action == ReconcileAction.TailPatch)
                {
                    bool patchFocusLost;
                    string patchError;
                    if (UnicodeTextInjector.TrySendGuarded(target, plan.Backspaces, plan.TypeText, out patchFocusLost, out patchError))
                    {
                        _log.Info("Live typing tail reconciled (" + plan.Backspaces + " bs, +" + plan.TypeText.Length + " chars).");
                        if (pressEnter) _log.Info("Enter after live typing skipped: live typing never sends Enter automatically.");
                        _lastResultNotice = null;
                        _overlay.ShowResult(true, plan.OverlayMessage + note);
                    }
                    else if (patchFocusLost && plan.Backspaces == 0)
                    {
                        _log.Info("Live typing focus changed during final append; handing remainder to Deliver.");
                        _resultNote = note.Length > 0 ? note : null;
                        _voiceEnter = pressEnter;
                        try { Deliver(plan.TypeText, origin, "take " + id + " remainder", false, hasLineBreakCommand); }
                        finally { _voiceEnter = false; }
                    }
                    else
                    {
                        _log.Info("Live typing tail patch fell back to clipboard: " + patchError);
                        CopyFallbackWithoutRestore(finalText, patchFocusLost ? "Focus changed - final text copied" : "Final text copied - Ctrl+Z to replace");
                    }
                }
                else if (plan.Action == ReconcileAction.FocusLostDeliverRemainder)
                {
                    // Focus moved mid-take: hand the untyped remainder to the normal Deliver(origin) path
                    // so TargetRestore.Choose decides whether to switch back, paste where the user is, or copy only.
                    _log.Info("Live typing stopped on focus change; delivering remainder (" + plan.PasteText.Length + " chars) via Deliver.");
                    _resultNote = note.Length > 0 ? note : null;
                    _voiceEnter = pressEnter;
                    try { Deliver(plan.PasteText, origin, "take " + id + " remainder", false, hasLineBreakCommand); }
                    finally { _voiceEnter = false; }
                }
                else if (plan.Action == ReconcileAction.PasteRemainder)
                {
                    _log.Info("Live typing pasting remainder (" + plan.PasteText.Length + " chars).");
                    _resultNote = note.Length > 0 ? note : null;
                    _voiceEnter = pressEnter;
                    try { Deliver(plan.PasteText, origin, "take " + id + " remainder", true, hasLineBreakCommand); }
                    finally { _voiceEnter = false; }
                }
                else
                {
                    // DivergedClipboardOnly
                    _log.Info("Live typing reconciliation clipboard fallback (" + plan.Action + ").");
                    CopyFallbackWithoutRestore(plan.ClipboardText, plan.OverlayMessage + note);
                }
            }
            finally
            {
                if (_settings.KeepHistory) EnsureHistory().Add(finalText);
                _takeAudio.Discard();
                _rescueExpiresUtc = null;
            }
            UnloadIfOnDemand();
            ScheduleIdleCheck();
            return true;
        }

        private void CopyFallbackWithoutRestore(string text, string overlayMessage)
        {
            string error;
            Guid marker;
            if (ClipboardWriter.TrySetText(text, _settings.PrivateClipboard, out marker, out error))
            {
                _lastResultNotice = overlayMessage;
                _overlay.ShowResult(true, overlayMessage);
            }
            else
            {
                _log.Info("Clipboard fallback write failed: " + error);
                _lastResultNotice = "Couldn't copy - open Recent to try again";
                _overlay.ShowResult(false, "Couldn't copy - open Recent in the tray menu");
            }
        }

        private bool ShouldSwapCaptionPillToFinal(int id)
        {
            return id == _livePreviewTakeId && _liveShownCaption
                && (_liveActiveMode == LivePreviewMode.CaptionPill
                    || (_liveActiveMode == LivePreviewMode.Both && _liveTypedBuilder.Length == 0));
        }

        private void StopLocalLivePreviewTimers()
        {
            if (_livePreviewTimer != null) _livePreviewTimer.Stop();
            StopLiveTypeTimer();
        }

        private void StopLiveTypeTimer()
        {
            if (_liveTypeTimer != null) _liveTypeTimer.Stop();
        }

        private void ClearLiveTakeState()
        {
            _liveScheduler = null;
            _liveCommitter = null;
            _liveCommandGuard = null;
            _liveTarget = null;
            _liveTypeQueue.Clear();
            _liveTypedBuilder.Length = 0;
            _liveHeldPrefixWord = null;
            _livePreviewTakeId = 0;
            _liveActiveMode = LivePreviewMode.Off;
            _liveInFlight = false;
            _liveTypingEligible = false;
            _liveTypingFocusLost = false;
            _liveTypingPausedForCommand = false;
            _liveShownCaption = false;
        }

        private void DisposeLocalLivePreview()
        {
            StopLocalLivePreviewTimers();
            if (_livePreviewTimer != null) { _livePreviewTimer.Dispose(); _livePreviewTimer = null; }
            if (_liveTypeTimer != null) { _liveTypeTimer.Dispose(); _liveTypeTimer = null; }
            ClearLiveTakeState();
        }
    }
}
