using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Murmur.App.Core;
using Murmur.App.Local;

namespace Murmur.App
{
    // Live preview orchestration for offline (local) takes. Lives in its own partial file so
    // Program.cs stays small and self-contained.
    internal sealed partial class TrayApp
    {
        private const long LiveModifierWaitLimitMs = 1000;
        internal delegate LiveSendResult LiveInputSender(LiveTypingTarget target, int backspaces, string text,
            bool allowPasswordCache, out bool partialInsert, out string error);
        private static readonly LiveInputSender SendLiveInput = UnicodeTextInjector.TrySendGuarded;

        private System.Windows.Forms.Timer _livePreviewTimer;
        private System.Windows.Forms.Timer _liveTypeTimer;
        private System.Windows.Forms.Timer _livePatchTimer;
        private CancellationTokenSource _livePreviewCancellation;
        private LivePreviewScheduler _liveScheduler;
        private LocalAgreementCommitter _liveCommitter;
        private LiveTypingCommandGuard _liveCommandGuard;
        private LiveTypingTarget _liveTarget;
        private readonly Queue<string> _liveTypeQueue = new Queue<string>();
        private string _liveTypeWord;
        private int _liveTypeOffset;
        private int _liveTypeWordDelayMs;
        private readonly StringBuilder _liveTypedBuilder = new StringBuilder();
        private readonly List<string> _liveHeldPrefixWords = new List<string>();
        private Stopwatch _liveModifierWaitWatch;
        private int _livePreviewTakeId;
        private LivePreviewMode _liveActiveMode;
        private ulong _liveNextRevision;
        private ulong _liveLastAppliedRevision;
        private bool _liveInFlight;
        private bool _liveTypingEligible;
        private bool _liveTypingFocusLost;
        private bool _liveTypingPausedForCommand;
        private bool _liveTypingDiverged;
        private bool _liveTypingPasswordDetected;
        private bool _liveTypingUiaTimedOut;
        private bool _liveShownCaption;
        private int _liveRunCount, _liveCommitCount;                 // timings for the per-take log line
        private double _liveRunMsTotal, _liveLagMsTotal, _liveMaxSendMs;

        private void StartLocalLivePreview(int takeId)
        {
            StopLocalLivePreviewTimers();
            CancelPendingLivePatch();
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
            _liveCommitter = new LocalAgreementCommitter(scheduler.TailStabilityMarginMs);
            _livePreviewCancellation = new CancellationTokenSource();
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
            }

            if (_livePreviewTimer == null)
            {
                _livePreviewTimer = new System.Windows.Forms.Timer();
                _livePreviewTimer.Tick += OnLivePreviewTick;
            }
            _livePreviewTimer.Interval = scheduler.PollIntervalMs;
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
            CancellationToken cancellation = _livePreviewCancellation.Token;
            _liveInFlight = true;

            ThreadPool.QueueUserWorkItem(delegate
            {
                AsrPreviewResult result;
                try
                {
                    result = local.Preview(windowPcm, plan.WindowStartMs, revision, vocabulary, 8000, cancellation);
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
            if (_disposed || takeId != _takeId || takeId != _livePreviewTakeId)
                return;
            _liveInFlight = false;
            if (!_takeLocal || _stopping || _liveScheduler == null)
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
            _liveRunCount++;
            _liveRunMsTotal += result.RunMs;

            LiveAgreementUpdate update = _liveCommitter.Update(result.Words, result.Text, windowStartMs, windowEndMs, _liveScheduler.MaxWindowMs);
            if (update.CommittedChanged)
            {
                _liveCommitCount++;
                _liveLagMsTotal += Math.Max(0, _takeAudio.SampleCount * 1000L / TranscribeRequest.SampleRate - update.CommittedEndMs);
            }
            ApplyLivePreviewUpdate(update);
        }

        private bool IsLiveTypingActive()
        {
            return _liveTypingEligible
                && !_liveTypingFocusLost
                && !_liveTypingPausedForCommand
                && !_liveTypingDiverged
                && !_liveTypingPasswordDetected
                && !_liveTypingUiaTimedOut;
        }

        private void ApplyLivePreviewUpdate(LiveAgreementUpdate update)
        {
            bool typingMode = _liveActiveMode == LivePreviewMode.TypeLive || _liveActiveMode == LivePreviewMode.Both;
            bool typingActive = typingMode && IsLiveTypingActive();

            if (typingActive)
            {
                if (_liveCommandGuard != null
                    && (_liveCommandGuard.ContainsCommandOrCorrection(update.NewlyCommittedText)
                        || _liveCommandGuard.ContainsCommandOrCorrection(update.TentativeText)))
                {
                    _liveTypingPausedForCommand = true;
                    _liveHeldPrefixWords.Clear();
                    _liveTypeQueue.Clear();
                    _liveModifierWaitWatch = null;
                    StopLiveTypeTimer();
                    _log.Info("Live typing paused: voice command or self-correction detected; final pass will reconcile.");
                }
                else if (update.CommittedChanged && !String.IsNullOrWhiteSpace(update.NewlyCommittedText))
                {
                    EnqueueCommittedForTyping(update.NewlyCommittedText);
                }
            }

            if (_liveActiveMode == LivePreviewMode.CaptionPill || _liveActiveMode == LivePreviewMode.Both)
            {
                _overlay.SetLiveCaption(update.CommittedText, update.TentativeText, _liveScheduler.CurrentStrideMs);
                _liveShownCaption |= !String.IsNullOrWhiteSpace(update.CommittedText) || !String.IsNullOrWhiteSpace(update.TentativeText);
            }
        }

        private void EnqueueCommittedForTyping(string newlyCommitted)
        {
            string[] words = newlyCommitted.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) return;

            List<string> ready = new List<string>(_liveHeldPrefixWords.Count + words.Length);
            if (_liveHeldPrefixWords.Count > 0)
            {
                ready.AddRange(_liveHeldPrefixWords);
                _liveHeldPrefixWords.Clear();
            }
            for (int i = 0; i < words.Length; i++) ready.Add(words[i]);

            if (_liveCommandGuard != null && _liveCommandGuard.ContainsCommandOrCorrection(String.Join(" ", ready.ToArray())))
            {
                _liveTypingPausedForCommand = true;
                _liveTypeQueue.Clear();
                _liveModifierWaitWatch = null;
                StopLiveTypeTimer();
                _log.Info("Live typing paused: voice command or self-correction completed across held prefix.");
                return;
            }

            // Hold back trailing tokens matching ANY proper prefix of a multi-word trigger
            // (e.g. "scratch" before "that", or "my sign" before "my sign off").
            int holdCount = _liveCommandGuard != null ? _liveCommandGuard.TrailingCommandPrefixWordCount(ready) : 0;
            if (holdCount > 0 && holdCount <= ready.Count)
            {
                int start = ready.Count - holdCount;
                for (int i = start; i < ready.Count; i++) _liveHeldPrefixWords.Add(ready[i]);
                ready.RemoveRange(start, holdCount);
            }

            for (int i = 0; i < ready.Count; i++)
            {
                string sanitized = UnicodeTextInjector.SanitizeForTyping(ready[i]);
                if (sanitized.Length > 0) _liveTypeQueue.Enqueue(sanitized);
            }
            if (_liveTypeQueue.Count > 0)
            {
                _liveTypeWordDelayMs = LiveTypingPace.WordDelayMs(_liveTypeQueue.Count, _liveScheduler.CurrentStrideMs);
                EnsureLiveTypeTimer();
            }
        }

        private void EnsureLiveTypeTimer()
        {
            if (_liveTypeTimer == null)
            {
                _liveTypeTimer = new System.Windows.Forms.Timer();
                _liveTypeTimer.Tick += OnLiveTypeTick;
            }
            if (!_liveTypeTimer.Enabled)
            {
                _liveTypeTimer.Interval = LiveTypingPace.RunDelayMs;
                _liveTypeTimer.Start();
            }
            else if (_liveTypeTimer.Interval > _liveTypeWordDelayMs)
                _liveTypeTimer.Interval = _liveTypeWordDelayMs;
        }

        private void OnLiveTypeTick(object sender, EventArgs e)
        {
            SendNextLiveTypeRun(SendLiveInput);
        }

        internal void SendNextLiveTypeRun(LiveInputSender send)
        {
            if (_disposed || _takeId == 0 || !_takeLocal || _stopping || _livePreviewTakeId != _takeId
                || !IsLiveTypingActive() || _liveTypeQueue.Count == 0)
            {
                StopLiveTypeTimer();
                return;
            }

            if (_liveTypeWord == null)
            {
                string word = _liveTypeQueue.Peek();
                _liveTypeWord = _liveTypedBuilder.Length > 0 && !AttachesLeftForTyping(word[0]) ? " " + word : word;
            }
            int runLength = LiveTypingPace.RunLength(_liveTypeWord, _liveTypeOffset);
            string chunk = _liveTypeWord.Substring(_liveTypeOffset, runLength);
            bool partialInsert;
            string error;
            Stopwatch sendWatch = Stopwatch.StartNew();
            LiveSendResult result = send(_liveTarget, 0, chunk, true, out partialInsert, out error);
            _liveMaxSendMs = Math.Max(_liveMaxSendMs, sendWatch.Elapsed.TotalMilliseconds);
            if (result == LiveSendResult.Sent)
            {
                _liveModifierWaitWatch = null;
                _liveTypedBuilder.Append(chunk);
                _liveTypeOffset += runLength;
                if (_liveTypeOffset < _liveTypeWord.Length)
                {
                    _liveTypeTimer.Interval = LiveTypingPace.RunDelayMs;
                    return;
                }
                _liveTypeWord = null;
                _liveTypeOffset = 0;
                _liveTypeQueue.Dequeue();
                if (_liveTypeQueue.Count == 0) StopLiveTypeTimer();
                else _liveTypeTimer.Interval = _liveTypeWordDelayMs;
                return;
            }
            if (result == LiveSendResult.ModifierHeld)
            {
                // Bounded retry while a modifier key is temporarily held.
                _liveTypeTimer.Interval = LiveTypingPace.RunDelayMs;
                if (_liveModifierWaitWatch == null) _liveModifierWaitWatch = Stopwatch.StartNew();
                if (_liveModifierWaitWatch.ElapsedMilliseconds >= LiveModifierWaitLimitMs)
                {
                    _liveTypingPausedForCommand = true;
                    _liveTypeQueue.Clear();
                    _liveHeldPrefixWords.Clear();
                    _liveModifierWaitWatch = null;
                    StopLiveTypeTimer();
                    _log.Info("Live typing paused: modifier key held.");
                }
                return;
            }

            _liveTypeQueue.Clear();
            _liveHeldPrefixWords.Clear();
            _liveModifierWaitWatch = null;
            StopLiveTypeTimer();
            if (result == LiveSendResult.PasswordField)
            {
                _liveTypingPasswordDetected = true;
                _liveTypingFocusLost = true;
                _log.Info("Live typing stopped: " + error);
            }
            else if (result == LiveSendResult.FocusLost)
            {
                _liveTypingFocusLost = true;
                _log.Info("Live typing stopped: " + error);
            }
            else if (result == LiveSendResult.UiaTimeout)
            {
                _liveTypingUiaTimedOut = true;
                _log.Info("Live typing stopped: " + error);
            }
            else
            {
                // SendInput failed or partially inserted: never retry and duplicate.
                if (partialInsert || _liveTypedBuilder.Length > 0) _liveTypingDiverged = true;
                else _liveTypingEligible = false;
                _log.Info("Live typing stopped after input failure: " + error);
            }
        }

        private static bool AttachesLeftForTyping(char c)
        {
            return c == ',' || c == '.' || c == '!' || c == '?' || c == ';' || c == ':';
        }

        // Called at key-up before starting the final local transcription: aborts any in-flight
        // preview immediately so the final decode is never delayed, while preserving the live-typed
        // record for final reconciliation. Returns committed text to display during final decoding.
        private string StopLocalLivePreviewForFinal()
        {
            if (_liveRunCount > 0 && _liveScheduler != null)
                _log.Info(String.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "Live preview timings: {0} decodes, avg {1:F0} ms, stride {2} ms, {3} commits, avg lag {4:F0} ms, slowest input {5:F0} ms.",
                    _liveRunCount, _liveRunMsTotal / _liveRunCount, _liveScheduler.CurrentStrideMs, _liveCommitCount,
                    _liveCommitCount > 0 ? _liveLagMsTotal / _liveCommitCount : 0, _liveMaxSendMs));
            StopLocalLivePreviewTimers();
            _liveTypeQueue.Clear();
            _liveHeldPrefixWords.Clear();
            _liveModifierWaitWatch = null;
            AbortLocalLivePreview();
            _liveInFlight = false;
            return _liveShownCaption && _liveCommitter != null ? _liveCommitter.CommittedText : null;
        }

        private void CancelLocalLivePreview()
        {
            StopLocalLivePreviewTimers();
            CancelPendingLivePatch();
            ClearLiveTakeState();
        }

        private void ResetLocalLivePreviewUi()
        {
            StopLocalLivePreviewTimers();
            ClearLiveTakeState();
        }

        // Returns true if live typing handled final delivery (exact match, tail patch, paste/deliver
        // remainder, empty-take erase/notice, or clipboard fallback). Returns false when nothing was
        // typed live so Deliver() runs normally.
        private bool TryDeliverLiveTypedTake(int id, string finalText, TakeTarget origin, bool rescued, bool pressEnter, bool hasLineBreakCommand)
        {
            if (id != _livePreviewTakeId || (_liveTypedBuilder.Length == 0 && !_liveTypingDiverged))
                return false;

            string typedText = _liveTypedBuilder.ToString();
            string final = finalText ?? "";
            bool focusLost = _liveTypingFocusLost;
            bool targetValid = false;
            bool targetPassword = _liveTypingPasswordDetected;
            bool inputDiverged = _liveTypingDiverged;
            if (!targetPassword && !focusLost && _liveTarget != null)
            {
                string reason;
                LiveSendResult liveCheck = UnicodeTextInjector.CheckTargetLive(_liveTarget, false, false, out reason);
                if (liveCheck == LiveSendResult.Sent) targetValid = true;
                else if (liveCheck == LiveSendResult.PasswordField) targetPassword = true;
                else if (liveCheck == LiveSendResult.FocusLost) focusLost = true;
                else if (liveCheck == LiveSendResult.UiaTimeout)
                {
                    _log.Info("Live typing reconciliation UIA check timed out: " + reason);
                    targetValid = false;
                }
            }

            ReconcilePlan plan = LiveTypingReconciler.Plan(typedText, final, focusLost, targetValid, targetPassword, inputDiverged);
            if (plan.Action == ReconcileAction.DeliverNormally)
                return false;

            string note = rescued ? " · transcribed locally" : "";
            LiveTypingTarget target = _liveTarget;
            string finalCaption = HasLiveCaptionForTake(id) ? final : null;
            EndTakeUi(false);
            if (rescued && final.Length > 0) NoteRescue();
            if (!_settings.KeepHistory && final.Length > 0) _lastTranscript = final;

            try
            {
                if (plan.Action == ReconcileAction.RefusePassword)
                {
                    _log.Info("Live typing reconciliation refused: password field.");
                    _lastResultNotice = "Not pasted into a password field - copy it from Recent";
                    _overlay.ShowResult(false, "Not pasted into a password field");
                }
                else if (plan.Action == ReconcileAction.EmptyLeftInPlace)
                {
                    _log.Info("Live typing final text is empty; typed text left in place.");
                    _lastResultNotice = plan.OverlayMessage;
                    _overlay.ShowResult(false, plan.OverlayMessage);
                }
                else if (plan.Action == ReconcileAction.ExactMatch)
                {
                    _log.Info("Live typing exact match (" + final.Length + " chars).");
                    if (pressEnter) _log.Info("Enter after live typing skipped: live typing never sends Enter automatically.");
                    _lastResultNotice = null;
                    _overlay.ShowResult(true, plan.OverlayMessage + note, finalCaption);
                }
                else if (plan.Action == ReconcileAction.TailPatch)
                {
                    BeginLiveTailPatch(id, target, plan, final, origin, note, pressEnter, hasLineBreakCommand, finalCaption);
                }
                else if (plan.Action == ReconcileAction.FocusLostDeliverRemainder)
                {
                    // Focus moved mid-take: hand the untyped remainder to the normal Deliver(origin) path
                    // so TargetRestore.Choose decides whether to switch back, paste where the user is, or copy only.
                    _log.Info("Live typing stopped on focus change; delivering remainder (" + plan.PasteText.Length + " chars) via Deliver.");
                    _resultNote = note.Length > 0 ? note : null;
                    _voiceEnter = pressEnter;
                    try { Deliver(plan.PasteText, origin, "take " + id + " remainder", false, hasLineBreakCommand, finalCaption); }
                    finally { _voiceEnter = false; }
                }
                else if (plan.Action == ReconcileAction.PasteRemainder)
                {
                    _log.Info("Live typing pasting remainder (" + plan.PasteText.Length + " chars).");
                    _resultNote = note.Length > 0 ? note : null;
                    _voiceEnter = pressEnter;
                    try { Deliver(plan.PasteText, origin, "take " + id + " remainder", true, hasLineBreakCommand, finalCaption); }
                    finally { _voiceEnter = false; }
                }
                else
                {
                    // DivergedClipboardOnly
                    _log.Info("Live typing reconciliation clipboard fallback (" + plan.Action + ").");
                    CopyFallbackAware(plan.ClipboardText, plan.OverlayMessage + note);
                }
            }
            finally
            {
                if (_settings.KeepHistory && final.Length > 0) EnsureHistory().Add(final);
                _takeAudio.Discard();
                _rescueExpiresUtc = null;
            }
            UnloadIfOnDemand();
            ScheduleIdleCheck();
            return true;
        }

        private void BeginLiveTailPatch(int id, LiveTypingTarget target, ReconcilePlan plan, string finalText,
            TakeTarget origin, string note, bool pressEnter, bool hasLineBreakCommand, string finalCaption)
        {
            CancelPendingLivePatch();
            System.Windows.Forms.Timer patchTimer = new System.Windows.Forms.Timer();
            _livePatchTimer = patchTimer;
            patchTimer.Interval = 25;
            Stopwatch elapsed = Stopwatch.StartNew();
            TailPatchDelivery delivery = new TailPatchDelivery();

            EventHandler attempt = delegate
            {
                if (_disposed || _livePatchTimer != patchTimer) return;
                if (_takeId != 0) { CancelPendingLivePatch(); return; }
                LiveSendResult sendResult;
                string patchError;
                bool partialInsert = false;
                TailPatchProgress progress = delivery.Attempt(elapsed.ElapsedMilliseconds,
                    delegate(out string message)
                    {
                        return UnicodeTextInjector.TrySendGuarded(target, plan.Backspaces, plan.TypeText, false, out partialInsert, out message);
                    },
                    out sendResult, out patchError);
                if (progress == TailPatchProgress.WaitingForKeys) return;
                CancelPendingLivePatch();
                if (progress == TailPatchProgress.Sent)
                {
                    _log.Info("Live typing tail reconciled (" + plan.Backspaces + " bs, +" + plan.TypeText.Length + " chars).");
                    if (pressEnter) _log.Info("Enter after live typing skipped: live typing never sends Enter automatically.");
                    if (String.IsNullOrEmpty(finalText))
                    {
                        _lastResultNotice = "No text";
                        _overlay.ShowResult(false, "No text");
                    }
                    else
                    {
                        _lastResultNotice = null;
                        _overlay.ShowResult(true, plan.OverlayMessage + note, finalCaption);
                    }
                }
                else
                {
                    HandleTailPatchFailure(id, plan, finalText, origin, note, pressEnter, hasLineBreakCommand, sendResult, patchError);
                }
            };
            patchTimer.Tick += attempt;
            attempt(null, EventArgs.Empty);
            if (_livePatchTimer == patchTimer) patchTimer.Start();
        }

        private void HandleTailPatchFailure(int id, ReconcilePlan plan, string finalText, TakeTarget origin,
            string note, bool pressEnter, bool hasLineBreakCommand, LiveSendResult sendResult, string patchError)
        {
            if (sendResult == LiveSendResult.PasswordField)
            {
                _log.Info("Live typing tail patch refused: password field.");
                _lastResultNotice = "Not pasted into a password field - copy it from Recent";
                _overlay.ShowResult(false, "Not pasted into a password field");
                return;
            }
            if (String.IsNullOrEmpty(finalText))
            {
                _log.Info("Live typing erase fell back to notice (" + sendResult + "): " + patchError);
                _lastResultNotice = LiveTypingReconciler.EmptyLeftInPlaceMessage;
                _overlay.ShowResult(false, _lastResultNotice);
                return;
            }
            if (plan.Backspaces == 0)
            {
                _log.Info("Live typing final append fell back to Deliver (" + sendResult + "): " + patchError);
                _resultNote = note.Length > 0 ? note : null;
                _voiceEnter = pressEnter;
                try { Deliver(plan.TypeText, origin, "take " + id + " remainder", false, hasLineBreakCommand); }
                finally { _voiceEnter = false; }
                return;
            }

            _log.Info("Live typing tail patch failed (" + sendResult + "): " + patchError);
            if (_settings.RestoreClipboardAfterPaste)
            {
                // Preserve the user's clipboard instead of clobbering it without a restore path.
                string notice = _settings.KeepHistory
                    ? (sendResult == LiveSendResult.FocusLost ? "Focus changed - copy final text from Recent" : "Couldn't finish typing - copy final text from Recent")
                    : (sendResult == LiveSendResult.FocusLost ? "Focus changed - use Paste last to replace" : "Couldn't finish typing - use Paste last to replace");
                _lastResultNotice = notice;
                _overlay.ShowResult(false, notice);
            }
            else
            {
                CopyFallbackAware(finalText, sendResult == LiveSendResult.FocusLost
                    ? "Focus changed - final text copied"
                    : "Final text copied - Ctrl+Z to replace");
            }
        }

        private void CopyFallbackAware(string text, string overlayMessage)
        {
            if (String.IsNullOrEmpty(text)) return;
            string error;
            Guid marker;
            uint sequence;
            if (_clipboardRestore.TryWrite(text, _settings.PrivateClipboard, _settings.RestoreClipboardAfterPaste,
                null, _ui.Handle, _log, out marker, out sequence, out error))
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

        private bool HasLiveCaptionForTake(int id)
        {
            return id == _livePreviewTakeId && _liveShownCaption;
        }

        private void StopLocalLivePreviewTimers()
        {
            if (_livePreviewTimer != null) _livePreviewTimer.Stop();
            StopLiveTypeTimer();
        }

        private void StopLiveTypeTimer()
        {
            if (_liveTypeTimer != null) _liveTypeTimer.Stop();
            _liveTypeWord = null;
            _liveTypeOffset = 0;
        }

        private void CancelPendingLivePatch()
        {
            System.Windows.Forms.Timer timer = _livePatchTimer;
            _livePatchTimer = null;
            if (timer != null) { timer.Stop(); timer.Dispose(); }
        }

        private void ClearLiveTakeState()
        {
            AbortLocalLivePreview();
            _liveScheduler = null;
            _liveCommitter = null;
            _liveCommandGuard = null;
            _liveTarget = null;
            _liveTypeQueue.Clear();
            _liveTypedBuilder.Length = 0;
            _liveHeldPrefixWords.Clear();
            _liveModifierWaitWatch = null;
            _livePreviewTakeId = 0;
            _liveActiveMode = LivePreviewMode.Off;
            _liveInFlight = false;
            _liveTypingEligible = false;
            _liveTypingFocusLost = false;
            _liveTypingPausedForCommand = false;
            _liveTypingDiverged = false;
            _liveTypingPasswordDetected = false;
            _liveTypingUiaTimedOut = false;
            _liveShownCaption = false;
            _liveRunCount = _liveCommitCount = 0;
            _liveRunMsTotal = _liveLagMsTotal = _liveMaxSendMs = 0;
        }

        private void AbortLocalLivePreview()
        {
            if (_livePreviewCancellation == null) return;
            _livePreviewCancellation.Cancel();
            _livePreviewCancellation.Dispose();
            _livePreviewCancellation = null;
            if (_local != null) _local.CancelPreview();
        }

        private void DisposeLocalLivePreview()
        {
            StopLocalLivePreviewTimers();
            CancelPendingLivePatch();
            if (_livePreviewTimer != null) { _livePreviewTimer.Dispose(); _livePreviewTimer = null; }
            if (_liveTypeTimer != null) { _liveTypeTimer.Dispose(); _liveTypeTimer = null; }
            ClearLiveTakeState();
        }
    }
}
