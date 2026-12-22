using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Murmur.App.Audio;
using Murmur.App.Core;
using Murmur.App.Ui;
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
        private PendingLivePatchState _pendingLivePatch;   // set while _livePatchTimer's patch is not settled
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
        private Stopwatch _liveModifierWaitWatch;
        private volatile int _livePreviewTakeId;
        private LivePreviewMode _liveActiveMode;
        private ulong _liveNextRevision;
        private ulong _liveLastAppliedRevision;
        private volatile bool _liveInFlight;
        private volatile bool _livePauseDetected;
        private volatile bool _liveSpeculativePause;
        private int _lastActivityPauseEpoch;
        private int _lastSpeechFrames;
        private bool _liveVadUsed;
        private bool _liveVadHasSpeech;
        private long _liveVadTrailingSilenceMs;
        private int _liveVadSilenceUpToSamples;
        private double _liveLastDecodeMs;
        private LiveSpeculativePatcher _livePatcher;
        private LiveTargetTier _liveTargetTier;
        private bool _liveUseSpeculative;
        private string _liveQueuedCommittedText;
        private LiveInputSender _liveSenderOverride;
        private const int ReloadKickIntervalMs = 5000;
        private const int PreviewTimeoutMs = 8000;
        private int _liveCrashes;       // of the worker since the last decode that worked
        private int _liveLastReloadKickTick;
        // Pause while the target window is away, verified resume and chunked catch-up.
        internal delegate void LiveClickInspector(int x, int y, IntPtr targetWindow, out IntPtr rootWindow, out bool inTargetClientRect);
        private const int MaxCatchUpTailRetries = 5;
        private const int CatchUpTailRetryMs = 50;
        private static readonly Stopwatch LivePauseClock = Stopwatch.StartNew();
        private LivePauseResumeGate _livePauseGate = new LivePauseResumeGate();
        private System.Windows.Forms.Timer _liveCatchUpTimer;
        private bool _liveCatchUpFlushing;
        private long _liveCatchUpPinnedGeneration;
        private int _liveCatchUpVerifiedChars;
        private int _liveCatchUpTailRetries;
        private string _liveLastCleanCommitted = "";
        private string _liveLastCleanTentative = "";
        private string _liveLastStableCommitted = "";   // what committed-only typing queues
        private bool _liveHasLatestUpdate;
        private bool _livePausedAwayLogged;
        // Foreign input up to the first value belongs to an earlier take; a jump past the second
        // means that the hook's bounded queue dropped events.
        private long _liveTakeStartForeignGeneration;
        private long _liveLastClassifiedForeignGeneration;
        // A click or a failed check showed that the caret may no longer be after the typed text.
        private bool _liveCaretUnverified;
        // The user edited the dictation during the take. Memory only, for this take.
        private string _liveLastRawCommitted = "";
        private string _liveLastRawTentative = "";
        private string _liveTypedRaw = "";        // the newest raw text that typing could have come from
        private string _liveFinalRaw;             // the transcript of the whole take, before the text rules
        private string _liveSealedRaw = "";       // raw text that is finished with; see LiveSeal
        private string _liveBoxUpToTyped;         // the box up to the last words typed before the last seal
        private string _liveStopBelongsTo;        // the same, until it was sent or emptied; see HeldStop
        private string _liveTextAfterCaret;       // what followed the caret at the end of the dictation; null: never read
        private string _liveEmptyTextAfter;       // the same at take start, when nothing stood before the caret; else null
        private int _liveTextAfterReadsLeft;      // see ReadTextAfterFirstWords
        private long _liveTextAfterReadAtMs;      // when the next such read is due; 0: not set
        private bool _liveWordsSeen;              // a read has shown the typed words: the box tells its real text
        private string _liveBeforeCut = "";       // the last of the sealed part, as the transcript has it now
        private bool _liveTargetEdited;           // keys in the target since the caret was last confirmed
        private string _liveCaretProblem;         // why the caret was last not confirmed: a fixed code for the log
        private bool _liveTargetLeft;             // ... and something that may have led to another text
        private bool _liveTargetAway;             // ... and another app was in front, not just a menu or dialog of this one
        private bool _liveTextStillHere;          // ... but a read has shown the same text since then
        private bool _liveSentByEnter;            // ... and the last key that could empty the box was Enter, pressed in this text
        private bool _liveEnterPressed;           // ... and Enter was among them
        private bool _liveEnterLast;              // ... and the very last key or click was Enter
        private bool _liveOnNewLine;              // the last seal was on a new line that the box does not report before the caret
        private int _liveTargetClicks;            // ... and clicks in the target, or in a menu or other window of its process
        private bool _liveMenuOpen;               // the last input opened a menu in the target: letters would go there
        private int _liveShownChars = -1;         // how much of the typed text a read showed when its end was missing
        private long _liveShownAtMs;              // and when it did so first
        private long _liveTargetInputAtMs;        // when the last such key or click came
        private int _liveWordsAtRest;             // how many words were recognized until then
        private int _liveCaretMoves;              // tries to put the caret back since then
        private int _liveCaretExcused;            // and those that did not count
        private bool _liveCaretMoving;            // one is on its way
        private int _liveWordsHeard;              // the most words a hypothesis of this take had
        private long _liveLastWordHeardMs;        // how far the recognizer was when the last new one came
        private bool _livePauseSeen;              // the user paused, and has not touched the text since speaking on
        private int _liveWordsAtPause;            // how many words there were in that pause
        private long _livePauseHeardMs;           // how far the recognizer was when it last found silence there
        private long _liveEditAudioMs;            // how much audio there was at the last key that edits, or Enter
        private long _liveEditKeyAtMs;            // when the last key that edits came; 0: none, or Enter since
        private long _liveEditGapMs = -1;         // the longest time between two keys or clicks of this edit; -1: there is none
        private long _liveWentOnAtMs;             // when live typing went on after an edit or put the caret back; 0: never
        private int _liveTypedWhenWentOn;         // how much was typed then; -1: the caret was put back
        private bool _liveEditDisturbed;          // the user was not finished then: longer waits, and the caret stays, in this take
        private int _liveWordsAtEdit;             // how many words had been heard when this edit began; 0: there is none
        private bool _liveSpokeWhileEditing;      // and more came before its last key or click
        private bool _livePauseShown;             // the pill shows the paused bars
        private bool _liveWaitingShown;           // ... and asks for a click back into the text
        private bool _liveStopShown;              // ... and has said that live typing ended
        private long _liveWaitingSinceMs = -1;    // since when new words wait for the caret; -1: they don't
        private long _liveAnswerTriedAtMs;        // the last try of those
        private long _liveAnswerWaitSinceMs;      // since when no words went out as the app is too slow to answer; 0: they do
        private LateTailRead _liveLateRead;       // a read of the box that is still waiting for its answer, or has one to use
        private long _liveTailWrongSinceMs;       // since when the box has not ended with the typed text; 0: it does
        // Test seams; null in production.
        private Func<LiveTypingTarget, bool, bool, LiveSendResult> _liveCheckTargetOverride;
        private Func<long> _livePauseClockOverride;
        private LiveClickInspector _liveClickInspectorOverride;
        private bool _liveStreamingWanted;
        private volatile bool _liveStreamingBegun;
        private volatile bool _liveStreamingFailed;
        private volatile bool _liveStreamingSealed;
        private volatile int _liveStreamSampleCursor;
        private string _liveStreamCommittedText;
        private string _liveStreamTentativeText;
        private string _liveStreamLastCommittedText;
        private double _liveStreamRunMsTotal;
        private object _speculativeLock = new object();
        private SpeculativeFinalRun _speculativeFinal;
        private SpeculativeFinalRun _lastPauseDecode;   // also after it was cancelled: it may still hold the engine
        private int _speculativePauseEpoch;
        private int _speculativeAttemptedEpoch = -1;
        private LiveStreamTakeState _liveStreamState;
        // Caret context is frozen by the first live input of a take: every later tick and the
        // final text format against the same snapshot, so they always share the typed prefix.
        private bool _liveCaretContextLocked;
        // Committed-only typing splits text into words, so the caret space that belongs before
        // the first word is remembered until that word has been sent.
        private bool _liveCaretLeadingSpacePending;
        private int _liveStopReasonsLogged;        // one bit per LivePatchStopReason
        private bool _liveTailUnverifiedLogged;
        // Signalled by the stream worker's finally block (Astra L5) so key-up finalization
        // waits on a real completion signal instead of polling _liveInFlight.
        private ManualResetEventSlim _liveStreamDone;

        // What a final tail patch still owes the user: if something else ends it first, the text is
        // preserved exactly as after a failed patch. Memory only.
        private sealed class PendingLivePatchState
        {
            public int TakeId;
            public ReconcilePlan Plan;
            public string TypedText;
            public string FinalText;
            public TakeTarget Origin;
            public string Note;
            public bool PressEnter;
            public bool HasLineBreakCommand;
            public string EditorRuntimeId;
        }

        // Background chunk cache for long rolling takes (>34.5 s): sealed chunks store only
        // their core range + decoded text (no PCM), so key-up decodes just the tail.
        private sealed class CachedChunkEntry
        {
            public readonly int TakeId;
            public readonly int CoreStartSample;
            public readonly int CoreEndSample;
            public readonly string Text;
            public readonly string ModelId;
            public readonly string Backend;
            public readonly AsrStyle Style;
            public readonly bool Suspect;
            public readonly bool Truncated;
            public readonly int SeamSilenceMs;   // quiet span around CoreEnd, -1 when unknown

            public CachedChunkEntry(int takeId, int coreStartSample, int coreEndSample, string text,
                string modelId, string backend, AsrStyle style, bool suspect, bool truncated)
                : this(takeId, coreStartSample, coreEndSample, text, modelId, backend, style, suspect, truncated, -1)
            {
            }

            public CachedChunkEntry(int takeId, int coreStartSample, int coreEndSample, string text,
                string modelId, string backend, AsrStyle style, bool suspect, bool truncated, int seamSilenceMs)
            {
                TakeId = takeId;
                CoreStartSample = coreStartSample;
                CoreEndSample = coreEndSample;
                Text = text ?? "";
                ModelId = modelId ?? "";
                Backend = backend ?? "";
                Style = style;
                Suspect = suspect;
                Truncated = truncated;
                SeamSilenceMs = seamSilenceMs;
            }
        }

        private const int ChunkCacheThresholdSamples = 552000; // 34.5 s at 16 kHz
        private const int ChunkPauseGraceSamples = 3 * TranscribeRequest.SampleRate;
        private const int SlowChunkWaitSamples = 15 * TranscribeRequest.SampleRate, SlowChunkMs = 5000;
        private readonly List<CachedChunkEntry> _cachedChunks = new List<CachedChunkEntry>();
        private object _cachedChunkLock = new object();
        private int _cachedChunkNextCoreStart;
        private bool _cachedChunkDecodeInFlight;
        private bool _cachedChunkFailed;
        private int _cachedChunkFailedAtTick;
        private int _cachedChunkFailCount;         // in this take
        private const int ChunkRetryDelayMs = 10000, MaxChunkFailures = 5;
        // Identifies the newest background decode. A worker from an older run or take finds a
        // different token and may not touch the in-flight flag, the failure flag or the cache.
        private int _cachedChunkRunToken;

        // Immutable per-run speculative pause decode: identity/samples/epoch never change, the
        // outcome is published exactly once (Outcome before Completed), and Done is always set
        // by the worker so key-up can adopt an in-flight decode instead of re-decoding.
        private sealed class SpeculativeFinalRun
        {
            public readonly int TakeId;
            public readonly int SampleCount;
            public readonly int PauseEpoch;
            public volatile LocalOutcome Outcome;
            public volatile bool Completed;
            public volatile bool Cancelled;
            public volatile bool Slow;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);

            public SpeculativeFinalRun(int takeId, int sampleCount, int pauseEpoch)
            {
                TakeId = takeId;
                SampleCount = sampleCount;
                PauseEpoch = pauseEpoch;
            }
        }

        // Per-take streaming identity: background stream callbacks capture the instance and
        // bail when it is no longer current, so a stale worker can never mutate a new take.
        private sealed class LiveStreamTakeState
        {
            public readonly int TakeId;
            public volatile bool Abandoned;

            public LiveStreamTakeState(int takeId)
            {
                TakeId = takeId;
            }
        }

        private bool IsLiveStreamStateCurrent(LiveStreamTakeState state)
        {
            return state != null && state == _liveStreamState && !state.Abandoned
                && state.TakeId == _livePreviewTakeId;
        }
        private bool _liveTypingEligible;
        private bool _liveTargetAsleep;           // not eligible only because a Chromium app has not built its text yet
        private bool _liveTargetUnchecked;        // no target only because the password check was too slow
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
            long foreignGeneration = CurrentForeignGeneration();
            PauseGate.Reset(foreignGeneration);
            _liveTakeStartForeignGeneration = foreignGeneration;
            _liveLastClassifiedForeignGeneration = foreignGeneration;

            LivePreviewMode mode = _settings.LivePreview;
            if (mode == LivePreviewMode.Off || !_takeLocal) return;

            LocalTranscriber local = EnsureLocal();
            LocalModelTier tier;
            AsrBackend backend;
            long freeVramMiB;
            if (!local.TryGetPlanInfo(out tier, out backend, out freeVramMiB)) return;

            // Battery is never throttled: live preview runs identically on any power state.
            LivePreviewScheduler scheduler = new LivePreviewScheduler(WindowsPowerStateProvider.Instance, true);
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
            _livePauseDetected = false;
            _liveSpeculativePause = false;
            _lastActivityPauseEpoch = 0;
            _lastSpeechFrames = 0;
            _liveVadUsed = false;
            _liveVadHasSpeech = false;
            _liveVadTrailingSilenceMs = 0;
            _liveVadSilenceUpToSamples = 0;
            _liveLastDecodeMs = 0;
            _liveTargetTier = LiveTargetTier.TierC_CommittedOnly;
            _livePatcher = new LiveSpeculativePatcher();
            _liveUseSpeculative = false;
            _liveQueuedCommittedText = "";
            _liveStreamingWanted = local.SupportsStreaming;
            _liveStreamingBegun = false;
            _liveStreamingFailed = false;
            _liveStreamingSealed = false;
            _liveStreamSampleCursor = 0;
            _liveStreamCommittedText = "";
            _liveStreamTentativeText = "";
            _liveStreamLastCommittedText = "";
            _liveStreamRunMsTotal = 0;
            _liveStreamState = new LiveStreamTakeState(takeId);
            _liveStreamDone = new ManualResetEventSlim(false);
            ResetCachedChunkState();
            lock (SpeculativeLock())
            {
                _speculativeFinal = _lastPauseDecode = null;
                _speculativePauseEpoch = 0;
                _speculativeAttemptedEpoch = -1;
            }

            bool wantsTyping = mode == LivePreviewMode.TypeLive || mode == LivePreviewMode.Both;
            if (wantsTyping)
            {
                try { ReloadTextRules(false); }
                catch (Exception) { }
                try
                {
                    if (_textPipeline == null && _textRules != null) _textPipeline = NewTextPipeline(_textRules);
                }
                catch (Exception) { }
                _liveCommandGuard = new LiveTypingCommandGuard(_textRules);
                string targetReason;
                UiaPasswordCheck.ForgetTakeAnswers();
                _liveTarget = _takeTarget != null
                    ? UnicodeTextInjector.InspectTarget(_takeTarget.Window, _takeTarget.Focus, out targetReason)
                    : UnicodeTextInjector.CaptureAndCheck(out targetReason);
                _liveTypingEligible = _liveTarget != null;
                _liveTargetUnchecked = _takeTarget != null && targetReason == LiveTypingGuard.PasswordCheckTooSlow;
                if (_takeTarget != null && _takeTarget.EditUnfinished)
                {
                    _liveTypingEligible = false;
                    targetReason = "the caret was still in an edit when the last take reached 15 minutes; the text follows at the end.";
                }
                if (!_liveTypingEligible)
                {
                    _log.Info("Live typing disabled for take " + takeId + ": " + targetReason);
                }
                ReadLiveTarget(takeId);
            }

            if (_livePreviewTimer == null)
            {
                _livePreviewTimer = new System.Windows.Forms.Timer();
                _livePreviewTimer.Tick += OnLivePreviewTick;
            }
            _livePreviewTimer.Interval = scheduler.PollIntervalMs;
            _livePreviewTimer.Start();
        }

        // What the box says before the first word, and how live typing works there.
        private void ReadLiveTarget(int takeId)
        {
            _liveTargetTier = LiveTargetTier.TierC_CommittedOnly;
            if (_liveTarget != null)
            {
                // The logical editor's id (in memory only) ties every later tail read to the
                // editor the take started in, even inside one shared browser window.
                string editorRuntimeId;
                UiaTextTailResult initialTail;
                _liveTargetTier = LiveTargetClassifier.Classify(_liveTarget, out editorRuntimeId, out initialTail);
                _liveTextAfterCaret = initialTail.TextAfter;
                _liveTextAfterReadsLeft = MaxTextAfterReads;
                _liveCaretProblem = null;
                if (_liveTypingEligible) CheckLiveTargetEditable(takeId, initialTail, ref editorRuntimeId);
                _liveTarget = new LiveTypingTarget(_liveTarget.WindowHandle, _liveTarget.FocusHandle, _liveTarget.Decision,
                    _liveTarget.ProcessName, _liveTarget.ClassName, editorRuntimeId);
                _liveEmptyTextAfter = LiveSeal.TrimBox(initialTail.TailText).Length == 0 ? _liveTextAfterCaret : null;
            }
            bool speculativeSetting = _settings != null && _settings.LiveSpeculativeTyping;
            // Without the hook there is no foreign-input detection (RegisterHotKey fallback):
            // committed-only typing, zero mid-speech backspaces.
            _liveUseSpeculative = speculativeSetting && _liveTargetTier != LiveTargetTier.TierC_CommittedOnly && _input != null;
        }

        // The app was too slow to say at take start whether its box is a password box. Its answer is kept when it comes
        // (see UiaPasswordCheck), so this asks for it again until then, unless the user has left or touched anything.
        private void CheckLiveTargetAgain()
        {
            if (_stopping || _takeTarget == null || CurrentForeignGeneration() != _liveTakeStartForeignGeneration || QueryLiveForeground() != _takeTarget.Window)
            {
                _liveTargetUnchecked = false;
                return;
            }
            if (!UiaPasswordCheck.HasTakeAnswer(_takeTarget.Window, _takeTarget.Focus)) return;
            _liveTargetUnchecked = false;
            string reason;
            _liveTarget = UnicodeTextInjector.InspectTarget(_takeTarget.Window, _takeTarget.Focus, out reason, true);
            _liveTypingEligible = _liveTarget != null && !_takeTarget.EditUnfinished;
            ReadLiveTarget(_takeId);
            if (_liveTypingEligible) _log.Info("Live typing starts after all in take " + _takeId + ": the app has answered.");
        }

        // The app has built its text only after live typing looked: look once more, unless the user has left or
        // touched anything meanwhile.
        private void WakeLiveTarget(int takeId)
        {
            _liveTargetAsleep = false;
            if (_stopping || _liveTarget == null || _livePreviewTakeId != takeId || CurrentForeignGeneration() != _liveTakeStartForeignGeneration
                || QueryLiveForeground() != _liveTarget.WindowHandle) return;
            _liveTypingEligible = true;
            ReadLiveTarget(takeId);
            if (_liveTypingEligible) _log.Info("Live typing starts after all in take " + takeId + ": the app has built its text.");
        }

        private const int UiaControlTypePane = 50033;

        // Chromium builds its accessibility tree on the first request and answers that one with the bare window pane.
        private static bool IsBarePane(UiaTextTailResult tail)
        {
            return !tail.Supported && tail.IdentityVerified && tail.ControlTypeId == UiaControlTypePane;
        }

        private static bool IsChromium(string className)
        {
            return !String.IsNullOrEmpty(className) && className.StartsWith("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase);
        }

        // Live typing needs an element that takes text: keys sent to a focused button or list would
        // trigger it. The caption and the final delivery are not affected.
        private void CheckLiveTargetEditable(int takeId, UiaTextTailResult initialTail, ref string editorRuntimeId)
        {
            string process = _liveTarget.ProcessName, className = _liveTarget.ClassName;
            LiveTargetEditableState editable = LiveTypingGuard.EvaluateEditable(initialTail, process, className);
            if (editable == LiveTargetEditableState.NotEditable && IsBarePane(initialTail) && IsChromium(className))
            {
                UiaTextTailResult retryTail = UiaPasswordCheck.TryReadTailBeforeCaret(_liveTarget.WindowHandle, _liveTarget.FocusHandle, 1, 60, false, true);
                editable = LiveTypingGuard.EvaluateEditable(retryTail, process, className);
                if (editable != LiveTargetEditableState.NotEditable && retryTail.IdentityVerified
                    && !String.IsNullOrEmpty(retryTail.ElementRuntimeId) && String.IsNullOrEmpty(editorRuntimeId))
                {
                    editorRuntimeId = retryTail.ElementRuntimeId;
                    _liveTextAfterCaret = retryTail.TextAfter;
                }
                _liveTargetAsleep = editable == LiveTargetEditableState.NotEditable && IsBarePane(retryTail);
            }
            if (editable != LiveTargetEditableState.NotEditable) return;
            _liveTypingEligible = false;
            _log.Info("Live typing skipped for take " + takeId + ": focused element is not editable.");
        }

        // Zero-copy Int16 range writer over the take buffer: segment slices are borrowed
        // read-only for the duration of one emit pass, so no float32/short[] copy is made.
        private Int16SegmentWriter TakeAudioSegmentWriter(int takeId, int startSample, int sampleCount)
        {
            TakeAudioBuffer buffer = _takeAudio;
            int expectedTakeId = takeId;
            int start = startSample;
            int count = sampleCount;
            return delegate(Action<short[], int, int> emit)
            {
                // -1: the buffer moved to a new take, so this writer's audio is stale.
                // Throwing before any segment is emitted aborts the pipe write cleanly
                // (AsrClient propagates OperationCanceledException pre-write).
                if (buffer != null && buffer.ForEachInt16Segment(expectedTakeId, start, count, emit) < 0)
                    throw new OperationCanceledException("Take superseded.");
            };
        }

        private bool HasActiveSpeculativeRun()
        {
            lock (SpeculativeLock())
            {
                SpeculativeFinalRun run = _speculativeFinal;
                return run != null && !run.Cancelled;
            }
        }

        // Applies one O(1) activity snapshot (called on every preview tick): speech
        // resume after a pause cancels the speculative run and advances its epoch at
        // once, and the preview/speculative pause flags follow the buffer immediately.
        // A latest Silero verdict of VadUsed && !VadHasSpeech wins over activity, so
        // room noise/clicks never clear a VAD pause or cancel its speculative decode.
        private void ApplyActivitySnapshot(TakeActivitySnapshot activity, LocalTranscriber local)
        {
            if (activity == null) return;
            bool vadSaysSilence = _liveVadUsed && !_liveVadHasSpeech;
            if (vadSaysSilence && activity.TotalSamples > _liveVadSilenceUpToSamples + 1600)
            {
                // The negative Silero verdict covered audio only up to the watermark
                // (+100 ms grace): newer samples are judged by activity so fresh
                // speech is detected immediately instead of staying suppressed.
                _liveVadUsed = false;
                _liveVadHasSpeech = false;
                vadSaysSilence = false;
            }
            bool resumed = activity.PauseEpoch != _lastActivityPauseEpoch
                || (activity.TrailingSilenceMs < 100 && activity.SpeechFrames > _lastSpeechFrames);
            _lastActivityPauseEpoch = activity.PauseEpoch;
            _lastSpeechFrames = activity.SpeechFrames;
            if (vadSaysSilence) return;
            if (resumed) HandlePossibleSpeechResume(activity, local);
            _livePauseDetected = activity.PreviewPauseDetected;
            _liveSpeculativePause = activity.SpeculativePauseDetected;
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
            int totalSamples = _takeAudio.SampleCount;
            if (totalSamples <= 0) return;
            long totalAudioMs = totalSamples * 1000L / TranscribeRequest.SampleRate;
            int takeId = _takeId;
            LocalTranscriber local = EnsureLocal();
            string[] vocabulary = TakeVocabularyTerms();

            // O(1) incremental activity: no PCM copy on the tick. Applied even while a
            // preview is in flight so speech resume cancels a stale speculative decode
            // within one tick (~30 ms) instead of waiting for the next preview stride.
            TakeActivitySnapshot activity = _takeAudio.GetActivitySnapshot();
            ApplyActivitySnapshot(activity, local);

            // Before the in-flight and chunk-decode returns: leaving or returning to the target
            // must be noticed within one tick, however busy the engine is.
            PollLiveTypingPauseResume();

            if (_liveInFlight) return;

            // Astra L3: start the speculative pre-final directly from the tick as soon as
            // the 400 ms pause turns true, not only after a preview result lands.
            bool streamingActive = _liveStreamingWanted && !_liveStreamingFailed;
            if (_liveSpeculativePause && !_stopping && !streamingActive)
                MaybeStartSpeculativeFinal(takeId, totalSamples, true, vocabulary, local);

            // Background chunk cache (rolling takes >34.5 s): at most one decode between
            // previews, single-flight, and never contending with a stream/preview worker.
            if (MaybeStartBackgroundChunkDecode(takeId, totalSamples, local)) return;

            // Lazy switch: the model may finish loading (Prewarm) after the take started.
            // Adopt native streaming only before anything has been previewed either way.
            if (!_liveStreamingWanted && !_liveStreamingFailed && _liveRunCount == 0 && local.SupportsStreaming
                && String.IsNullOrEmpty(_liveStreamLastCommittedText)
                && (_liveCommitter == null || String.IsNullOrEmpty(_liveCommitter.CommittedText)))
                _liveStreamingWanted = true;

            if (_liveStreamingWanted && !_liveStreamingFailed)
            {
                if (_liveStreamingBegun && totalSamples - _liveStreamSampleCursor < StreamFeedMinSamples) return;
                ulong streamRevision = ++_liveNextRevision;
                CancellationToken streamCancellation = _livePreviewCancellation.Token;
                ManualResetEventSlim streamDone = _liveStreamDone;
                if (streamDone != null) streamDone.Reset();
                _liveInFlight = true;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    RunStreamPreviewWorker(takeId, totalSamples, streamRevision, vocabulary, local, streamCancellation);
                });
                return;
            }

            // No caption, and live typing never began in this box: the text comes with the final pass only.
            _liveScheduler.Unseen = _liveActiveMode == LivePreviewMode.TypeLive && !_liveTypingEligible && !_liveTargetAsleep && !HasLiveTypedText();
            PreviewWindowPlan plan = _liveScheduler.PlanNext(totalAudioMs, _liveCommitter.CommittedEndMs, false, IsMeetingActive, _livePauseDetected);
            if (!plan.ShouldRun)
            {
                if (_liveScheduler.DisabledForTake)
                {
                    _log.Info("Live preview paused mid-take: " + _liveScheduler.DisabledReason);
                    StopLocalLivePreviewTimers();
                }
                return;
            }

            // Silence short-circuit on the tick: no thread-pool dispatch and no IPC for a
            // silent window; hand the trigger back so the next plan re-checks sooner.
            if (!_takeAudio.HasSoundInRange(plan.StartSample, plan.SampleCount))
            {
                _liveScheduler.CancelLastTrigger(totalAudioMs);
                _liveScheduler.NoteSilence(plan.WindowStartMs, plan.WindowEndMs, null);
                NoteLiveWords(totalAudioMs);
                return;
            }

            int pauseStart, pauseEnd, soundStart;
            if (_liveCommitter.CommittedEndMs > 0 && (_liveScheduler.HasDetector
                ? !_livePauseDetected && _liveScheduler.LastPause(out pauseStart, out pauseEnd, out soundStart)
                : _takeAudio.FindPause(plan.StartSample + plan.SampleCount, out pauseStart, out pauseEnd, out soundStart)))
                plan.AddMemory(pauseStart, pauseEnd, soundStart, _liveScheduler.CurrentWindowMs * TranscribeRequest.SampleRate / 1000);

            ulong revision = ++_liveNextRevision;
            CancellationToken cancellation = _livePreviewCancellation.Token;
            _liveInFlight = true;

            ThreadPool.QueueUserWorkItem(delegate
            {
                RunRollingPreviewWorker(takeId, plan, revision, vocabulary, local, cancellation);
            });
        }

        private const int StreamFeedMinSamples = 1920; // ~120 ms of new audio per native-stream tick

        // Rolling-window worker (ThreadPool): pause state comes from the tick's O(1)
        // activity snapshot, silent windows are skipped without burning a stride, and
        // the window streams to the worker as Int16 segments with no PCM copy. A
        // speculative full-take decode is queued during a >= 400 ms pause.
        private void RunRollingPreviewWorker(int takeId, PreviewWindowPlan plan, ulong revision,
            string[] vocabulary, LocalTranscriber local, CancellationToken cancellation)
        {
            int totalSamplesAtPlan = plan.StartSample + plan.SampleCount;
            if (plan.SampleCount <= 0 || _takeAudio == null || !_takeAudio.HasSoundInRange(plan.StartSample, plan.SampleCount))
            {
                long windowEndMs = plan.WindowEndMs;
                Post(delegate
                {
                    if (takeId != _livePreviewTakeId) return;
                    _liveInFlight = false;
                    if (_liveScheduler != null) _liveScheduler.CancelLastTrigger(windowEndMs);
                });
                return;
            }

            AsrPreviewResult result;
            try
            {
                // Current style override keeps live previews in sync when Clean/Verbatim
                // changes, instead of sticking to the load-time style.
                byte styleOverride = StreamStyleForTake() == AsrStyle.Verbatim ? (byte)2 : (byte)1;
                Int16SegmentWriter writer = TakeAudioSegmentWriter(takeId, plan.StartSample, plan.SampleCount);
                if (plan.CutCount > 0)
                {
                    int rest = plan.CutStart + plan.CutCount;
                    writer = TakeAudioSegmentWriter(takeId, plan.StartSample, plan.CutStart - plan.StartSample);
                    writer += TakeAudioSegmentWriter(takeId, rest, totalSamplesAtPlan - rest);
                }
                result = local.PreviewInt16(writer, plan.SampleCount - plan.CutCount, plan.WindowStartMs, revision, vocabulary, PreviewTimeoutMs, cancellation, false, styleOverride);
            }
            catch (Exception error)
            {
                result = AsrPreviewResult.Failure(0, revision, plan.WindowStartMs, AsrError.RunFailed, error.GetType().Name);
            }
            plan.ToTakeTime(result);
            MaybeStartSpeculativeFinal(takeId, totalSamplesAtPlan, _liveSpeculativePause, vocabulary, local);
            Post(delegate { OnLivePreviewResult(takeId, plan.WindowStartMs, plan.WindowEndMs, result); });
        }

        // Native-streaming worker (ThreadPool): begins the stream lazily, feeds only the new
        // samples since the cursor, and posts committed/tentative text to the UI thread.
        // Astra L5: the finally block signals _liveStreamDone directly, so key-up
        // finalization waits bounded on this event instead of polling _liveInFlight.
        private void RunStreamPreviewWorker(int takeId, int totalSamplesAtTick, ulong revision,
            string[] vocabulary, LocalTranscriber local, CancellationToken cancellation)
        {
            ManualResetEventSlim done = _liveStreamDone;
            try
            {
                RunStreamPreviewWorkerCore(takeId, totalSamplesAtTick, revision, vocabulary, local, cancellation);
            }
            finally
            {
                if (done != null)
                {
                    try { done.Set(); }
                    catch (Exception) { }
                }
            }
        }

        private void RunStreamPreviewWorkerCore(int takeId, int totalSamplesAtTick, ulong revision,
            string[] vocabulary, LocalTranscriber local, CancellationToken cancellation)
        {
            LiveStreamTakeState state = _liveStreamState;
            if (_liveStreamingSealed || takeId != _livePreviewTakeId || !IsLiveStreamStateCurrent(state))
            {
                Post(delegate { if (takeId == _livePreviewTakeId) _liveInFlight = false; });
                return;
            }
            if (!_liveStreamingBegun)
            {
                StreamBeginRequest begin = new StreamBeginRequest();
                begin.Id = revision;
                begin.Vocabulary = vocabulary;
                begin.Style = StreamStyleForTake();
                StreamUpdateResult beginResult;
                try { beginResult = local.StreamBegin(begin); }
                catch (Exception error) { beginResult = StreamUpdateResult.Failure(revision, AsrError.RunFailed, error.GetType().Name); }
                if (beginResult == null || !beginResult.Ok)
                {
                    if (IsLiveStreamStateCurrent(state))
                    {
                        _liveStreamingFailed = true;
                        try { local.StreamReset(); }
                        catch (Exception) { }
                    }
                    Post(delegate { OnStreamPreviewResult(takeId, state, totalSamplesAtTick, beginResult); });
                    return;
                }
                if (!IsLiveStreamStateCurrent(state))
                {
                    Post(delegate { if (takeId == _livePreviewTakeId) _liveInFlight = false; });
                    return;
                }
                _liveStreamingBegun = true;
            }

            int cursor = _liveStreamSampleCursor;
            if (totalSamplesAtTick <= cursor)
            {
                Post(delegate { if (takeId == _livePreviewTakeId) _liveInFlight = false; });
                return;
            }
            int deltaSamples = totalSamplesAtTick - cursor;
            // A sealed stream (key-up raced this worker) must not feed past the cursor the
            // finalizer will use: the finalizer feeds the tail itself.
            if (_liveStreamingSealed || !IsLiveStreamStateCurrent(state))
            {
                Post(delegate { if (takeId == _livePreviewTakeId) _liveInFlight = false; });
                return;
            }
            StreamUpdateResult result;
            try
            {
                Int16SegmentWriter writer = TakeAudioSegmentWriter(takeId, cursor, deltaSamples);
                result = local.StreamFeedInt16(writer, deltaSamples);
            }
            catch (OperationCanceledException) { result = StreamUpdateResult.Failure(revision, AsrError.Cancelled, "Take superseded."); }
            catch (Exception error) { result = StreamUpdateResult.Failure(revision, AsrError.RunFailed, error.GetType().Name); }
            if (!IsLiveStreamStateCurrent(state))
            {
                Post(delegate { if (takeId == _livePreviewTakeId) _liveInFlight = false; });
                return;
            }
            if (result != null && result.Ok)
            {
                _liveStreamSampleCursor = cursor + deltaSamples;
                _liveStreamRunMsTotal += result.RunMs;
            }
            else
            {
                _liveStreamingFailed = true;
                try { local.StreamReset(); }
                catch (Exception) { }
            }
            Post(delegate { OnStreamPreviewResult(takeId, state, totalSamplesAtTick, result); });
        }

        private AsrStyle StreamStyleForTake()
        {
            try
            {
                if (_settings != null && _settings.LocalStyle == LocalStyleMode.Verbatim) return AsrStyle.Verbatim;
                if (_textRules != null && _textRules.Verbatim) return AsrStyle.Verbatim;
            }
            catch (Exception) { }
            return AsrStyle.Clean;
        }

        private void OnStreamPreviewResult(int takeId, LiveStreamTakeState state, int totalSamplesAtTick, StreamUpdateResult result)
        {
            if (_disposed || takeId != _takeId || takeId != _livePreviewTakeId) return;
            _liveInFlight = false;
            if (!_takeLocal || _stopping) return;
            if (!IsLiveStreamStateCurrent(state)) return;
            if (result == null || !result.Ok)
            {
                if (result != null && IsLostModelError(result.Error)) KickLocalReloadAfterWorkerError(EnsureLocal());
                // Any stream error abandons native streaming for this take; the rolling
                // window takes over on the next ticks and the final pass stays authoritative.
                // Astra Q8: if words were already live-typed, suspend live typing instead of
                // letting a fresh rolling committer type a duplicate prefix (the final pass
                // reconciles against what is already in the document).
                _liveStreamingFailed = true;
                _liveStreamingWanted = false;
                // A paused take that already has words would otherwise catch up from the middle.
                if (HasLiveTypedText() || (PauseGate.IsPaused && _liveHasLatestUpdate))
                {
                    _liveTypingEligible = false;
                    ClearLiveTypingQueues();
                    if (_log != null) _log.Info("Live typing suspended: native stream failed; final pass will reconcile.");
                }
                return;
            }
            _liveRunCount++;
            _liveRunMsTotal += result.RunMs;
            if (result.RunMs > 0) _liveLastDecodeMs = result.RunMs;
            _liveStreamCommittedText = result.CommittedText ?? "";
            _liveStreamTentativeText = result.TentativeText ?? "";
            LiveAgreementUpdate update = new LiveAgreementUpdate();
            update.CommittedText = _liveStreamCommittedText;
            update.TentativeText = _liveStreamTentativeText;
            update.LatestHypothesisText = result.FullText ?? LiveSpeculativePatcher.JoinParts(update.CommittedText, update.TentativeText);
            update.CommittedEndMs = update.HeardMs = totalSamplesAtTick * 1000L / TranscribeRequest.SampleRate;
            string previousCommitted = _liveStreamLastCommittedText ?? "";
            if (_liveStreamCommittedText.StartsWith(previousCommitted, StringComparison.Ordinal))
                update.NewlyCommittedText = _liveStreamCommittedText.Substring(previousCommitted.Length).TrimStart();
            else
                update.NewlyCommittedText = _liveStreamCommittedText;
            update.CommittedChanged = update.NewlyCommittedText.Length > 0;
            _liveStreamLastCommittedText = _liveStreamCommittedText;
            ApplyLivePreviewUpdate(update);
        }

        private object SpeculativeLock()
        {
            object existing = _speculativeLock;
            if (existing != null) return existing;
            _speculativeLock = new object();
            return _speculativeLock;
        }

        // Claims the single speculative attempt for one pause epoch. The 1.5 s..20 s cap keeps
        // the decode fast (~150-300 ms on Vulkan) and bounds adoption wait at key-up; a rejected
        // claim never consumes the epoch.
        private SpeculativeFinalRun ClaimSpeculativeFinal(int takeId, int sampleCount, int pauseEpoch)
        {
            if (sampleCount < TranscribeRequest.SampleRate * 3 / 2) return null;
            if (sampleCount > 20 * TranscribeRequest.SampleRate) return null;
            lock (SpeculativeLock())
            {
                if (_speculativeAttemptedEpoch == pauseEpoch) return null;
                SpeculativeFinalRun existing = _speculativeFinal;
                if (existing != null && !existing.Cancelled && existing.TakeId == takeId && existing.PauseEpoch == pauseEpoch)
                    return null;
                _speculativeAttemptedEpoch = pauseEpoch;
                SpeculativeFinalRun run = new SpeculativeFinalRun(takeId, sampleCount, pauseEpoch);
                _speculativeFinal = run;
                return run;
            }
        }

        // Speech resumed after a pause: advance the epoch (a new pause may claim again), cancel
        // the paused run and drop it. The caller cancels the in-flight decode on the transcriber.
        private SpeculativeFinalRun NoteSpeechResumedAfterPause()
        {
            lock (SpeculativeLock())
            {
                _speculativePauseEpoch++;
                SpeculativeFinalRun run = _speculativeFinal;
                _speculativeFinal = null;
                if (run != null) run.Cancelled = true;
                return run;
            }
        }

        // Speech resume after a pause is handled here from the activity snapshot (see
        // ApplyActivitySnapshot, called before the pause flags are overwritten).
        private void HandlePossibleSpeechResume(TakeActivitySnapshot activity, LocalTranscriber local)
        {
            if (activity == null || activity.SpeculativePauseDetected) return;
            if (!_livePauseDetected && !_liveSpeculativePause && !HasActiveSpeculativeRun()) return;
            SpeculativeFinalRun run = NoteSpeechResumedAfterPause();
            // Cancel() frees the transcriber gate/request lock immediately for live preview.
            if (run != null && !run.Completed && local != null)
            {
                try { local.Cancel(); }
                catch (Exception) { }
            }
        }

        private const int SlowPauseDecodeMs = 1200;

        // A pause decode only saves a moment at key-up, but the live decodes are refused while it runs. So there is none
        // while the last one, cancelled or not, still runs, none after a slow one, and none when the engine was late.
        private void MaybeStartSpeculativeFinal(int takeId, int totalSamplesAtPlan, bool speculativePause,
            string[] vocabulary, LocalTranscriber local)
        {
            if (!speculativePause || _liveStreamingWanted) return;
            if (_stopping || _disposed || _takeAudio == null || totalSamplesAtPlan <= 0) return;
            lock (CachedChunkLock()) { if (_cachedChunkDecodeInFlight) return; }
            if (_livePreviewTakeId != takeId) return;
            CancellationTokenSource cancellation = _livePreviewCancellation;
            if (cancellation == null || cancellation.IsCancellationRequested) return;
            LivePreviewScheduler scheduler = _liveScheduler;
            if (scheduler != null && scheduler.StartedLate) return;
            SpeculativeFinalRun run;
            lock (SpeculativeLock())
            {
                if (_lastPauseDecode != null && (!_lastPauseDecode.Completed || _lastPauseDecode.Slow)) return;
                run = ClaimSpeculativeFinal(takeId, totalSamplesAtPlan, _speculativePauseEpoch);
                if (run == null) return;
                _lastPauseDecode = run;
            }
            string[] vocabularySnapshot = vocabulary;
            int sampleCount = totalSamplesAtPlan;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    LocalOutcome outcome;
                    if (run.Cancelled || _stopping || takeId != Volatile.Read(ref _takeId))
                    {
                        outcome = CancelledOutcome();
                    }
                    else
                    {
                        Stopwatch watch = Stopwatch.StartNew();
                        try
                        {
                            Int16SegmentWriter writer = TakeAudioSegmentWriter(takeId, 0, sampleCount);
                            outcome = local.TranscribeInt16(writer, sampleCount, vocabularySnapshot);
                        }
                        catch (OperationCanceledException)
                        {
                            outcome = CancelledOutcome();
                        }
                        catch (Exception error)
                        {
                            outcome = new LocalOutcome();
                            outcome.Error = AsrError.RunFailed;
                            outcome.Message = error.GetType().Name;
                        }
                        run.Slow = watch.ElapsedMilliseconds > SlowPauseDecodeMs;
                        if (run.Slow) _log.Info("Pause decode held the engine for " + watch.ElapsedMilliseconds + " ms; no more of them in take " + takeId + ".");
                    }
                    run.Outcome = outcome;
                    if (outcome != null && outcome.RunMs > 0) _liveLastDecodeMs = outcome.RunMs;
                }
                finally
                {
                    run.Completed = true;
                    run.Done.Set();
                }
            });
        }

        // Atomic snapshot for key-up: the field is cleared under the same lock that publishes
        // runs, so each run is taken exactly once.
        private SpeculativeFinalRun TakeSpeculativeFinalRun()
        {
            lock (SpeculativeLock())
            {
                SpeculativeFinalRun run = _speculativeFinal;
                _speculativeFinal = null;
                return run;
            }
        }

        // Sound check over one [offset, offset+count) range in 100 ms windows aligned to
        // the range start, mirroring TranscriberPolicy.HasSound without copying the tail.
        private static bool HasSoundFloatRange(float[] pcm, int offset, int count)
        {
            if (pcm == null || count <= 0) return false;
            const int window = 1600;
            int end = Math.Min(pcm.Length, offset + count);
            for (int start = offset; start < end; start += window)
            {
                int windowEnd = Math.Min(end, start + window);
                double sum = 0;
                for (int i = start; i < windowEnd; i++) sum += pcm[i] * (double)pcm[i];
                if (windowEnd > start && Math.Sqrt(sum / (windowEnd - start)) >= TranscriberPolicy.SoundThresholdRms) return true;
            }
            return false;
        }

        private static bool HasSoundInt16InRange(short[] pcm16, int offset, int count)
        {
            if (pcm16 == null || count <= 0) return false;
            const int window = 1600;
            int end = Math.Min(pcm16.Length, offset + count);
            for (int start = offset; start < end; start += window)
            {
                int windowEnd = Math.Min(end, start + window);
                double sum = 0;
                for (int i = start; i < windowEnd; i++)
                {
                    double value = pcm16[i] / 32768.0;
                    sum += value * value;
                }
                if (windowEnd > start && Math.Sqrt(sum / (windowEnd - start)) >= TranscriberPolicy.SoundThresholdRms) return true;
            }
            return false;
        }

        // Eligible only for the same take, never cancelled, covering no more audio than the
        // final pcm, with nothing but silence after the speculative sample count.
        private static bool IsSpeculativeRunEligible(SpeculativeFinalRun run, int takeId, float[] pcm)
        {
            if (run == null || pcm == null || run.Cancelled || run.TakeId != takeId) return false;
            if (run.SampleCount < 0 || run.SampleCount > pcm.Length) return false;
            if (pcm.Length - run.SampleCount > 0 && HasSoundFloatRange(pcm, run.SampleCount, pcm.Length - run.SampleCount)) return false;
            return true;
        }

        private static bool IsSpeculativeRunEligibleInt16(SpeculativeFinalRun run, int takeId, short[] pcm16)
        {
            if (run == null || pcm16 == null || run.Cancelled || run.TakeId != takeId) return false;
            if (run.SampleCount < 0 || run.SampleCount > pcm16.Length) return false;
            if (pcm16.Length - run.SampleCount > 0 && HasSoundInt16InRange(pcm16, run.SampleCount, pcm16.Length - run.SampleCount)) return false;
            return true;
        }

        // Adoption: waits (when still running) on the worker's Done signal, then yields the
        // outcome only when it completed successfully and was never cancelled. The caller bounds
        // the wait when adopting at key-up.
        private static bool TryAdoptSpeculativeFinal(SpeculativeFinalRun run, out LocalOutcome outcome)
        {
            outcome = null;
            if (run == null || run.Cancelled) return false;
            if (!run.Completed) run.Done.Wait();
            if (run.Cancelled) return false;
            outcome = run.Outcome;
            return outcome != null && outcome.Ok;
        }

        // Pool-thread streaming finalization: waits for any in-flight feed, feeds the trailing
        // delta, and finalizes. Returns null when the stream had any error or gap (caller
        // falls back to a normal Transcribe).
        private LocalOutcome FinishStreamingTake(int id, LiveStreamTakeState capturedStream, float[] pcm, LocalTranscriber local)
        {
            return FinishStreamingTakeCore(id, capturedStream, pcm, null, local);
        }

        private LocalOutcome FinishStreamingTakeInt16(int id, LiveStreamTakeState capturedStream, short[] pcm16, LocalTranscriber local)
        {
            return FinishStreamingTakeCore(id, capturedStream, null, pcm16, local);
        }

        // The take id and stream state are captured immutably on the UI thread at
        // StartLocalTranscriptionCore; this pool worker never reads the mutable
        // _liveStreamState field, so a superseded take can never finalize (or feed)
        // a newer take's stream. A cancelled/superseded take returns a Cancelled
        // outcome; other stream failures return null so the caller falls back to
        // the authoritative offline decode.
        private LocalOutcome FinishStreamingTakeCore(int id, LiveStreamTakeState capturedStream, float[] pcm, short[] pcm16, LocalTranscriber local)
        {
            int totalSamples = pcm16 != null ? pcm16.Length : (pcm == null ? 0 : pcm.Length);
            if (local == null) return null;
            if (id != Volatile.Read(ref _takeId) || capturedStream == null || capturedStream.Abandoned || capturedStream.TakeId != id)
                return CancelledOutcome();
            // Astra L5: wait bounded on the stream worker's completion signal (its finally
            // block), not a 2 s poll loop. Any remaining _liveInFlight time is just the UI
            // thread running the already-posted result callback, capped by the same budget.
            Stopwatch waitWatch = Stopwatch.StartNew();
            ManualResetEventSlim done = _liveStreamDone;
            if (done != null)
            {
                done.Wait(1500);
                while (_liveInFlight && waitWatch.ElapsedMilliseconds < 1750)
                    Thread.Sleep(5);
            }
            else
            {
                while (_liveInFlight && waitWatch.ElapsedMilliseconds < 1500)
                    Thread.Sleep(5);
            }
            if (_liveInFlight) return null;
            if (id != Volatile.Read(ref _takeId) || capturedStream.Abandoned || capturedStream.TakeId != id)
                return CancelledOutcome();
            int cursor = _liveStreamSampleCursor;
            if (cursor < 0 || cursor > totalSamples) return null;
            if (cursor < totalSamples)
            {
                if (id != Volatile.Read(ref _takeId)) return CancelledOutcome();
                StreamUpdateResult feed;
                try
                {
                    if (pcm16 != null) feed = local.StreamFeedInt16(pcm16, cursor, totalSamples - cursor);
                    else
                    {
                        float[] tail = new float[totalSamples - cursor];
                        Array.Copy(pcm, cursor, tail, 0, tail.Length);
                        feed = local.StreamFeed(tail);
                    }
                }
                catch (Exception) { return null; }
                if (id != Volatile.Read(ref _takeId) || capturedStream.Abandoned || capturedStream.TakeId != id)
                    return CancelledOutcome();
                if (feed == null || !feed.Ok) return null;
                _liveStreamSampleCursor = totalSamples;
                _liveStreamRunMsTotal += feed.RunMs;
            }
            if (id != Volatile.Read(ref _takeId) || capturedStream.Abandoned || capturedStream.TakeId != id)
                return CancelledOutcome();
            StreamUpdateResult final;
            try { final = local.StreamFinalize(); }
            catch (Exception) { return null; }
            if (final == null || !final.Ok) return null;
            string text = !String.IsNullOrWhiteSpace(final.FullText) ? final.FullText : (final.CommittedText ?? "");
            RepetitionResult guard = RepetitionGuard.Check(text ?? "");
            LocalOutcome outcome = new LocalOutcome();
            outcome.Ok = true;
            outcome.Error = AsrError.Ok;
            outcome.Text = guard.Text ?? "";
            outcome.Suspect = guard.Suspect;
            // RepetitionResult carries no Truncated flag: a suspect guard cut the
            // loop tail off, which is exactly the truncation long-stream recovery
            // must see (ShouldRecoverLongStreamFinal checks Truncated || Suspect).
            outcome.Truncated = guard.Suspect && guard.Text != null && text != null && guard.Text.Length < text.Length;
            outcome.RunMs = _liveStreamRunMsTotal + final.RunMs;
            outcome.AudioSeconds = totalSamples / (double)TranscribeRequest.SampleRate;
            return outcome;
        }

        // The worker has no model any more (memory pressure, a crash); a reload brings it back.
        private static bool IsLostModelError(AsrError error)
        {
            return error == AsrError.NotLoaded || error == AsrError.MemoryLimit || error == AsrError.WorkerCrashed;
        }

        private void KickLocalReloadAfterWorkerError(LocalTranscriber local)
        {
            int now = Environment.TickCount;
            // A worker that keeps crashing is loaded less often: after 5, 10 and then every 15 s. A load that memory refuses costs nothing.
            if (unchecked(now - _liveLastReloadKickTick) < ReloadKickIntervalMs * Math.Max(1, Math.Min(3, _liveCrashes))) return;
            _liveLastReloadKickTick = now;
            local.NoteWorkerModelUnloaded();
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
            if (IsLostModelError(result.Error)) // also when a memory problem stopped the decode: the model is gone
            {
                _liveLastAppliedRevision = result.Revision;
                if (result.Error == AsrError.WorkerCrashed) _liveCrashes++;
                KickLocalReloadAfterWorkerError(EnsureLocal());
                // Before the first preview of a take the model may just be loading still, which can
                // take longer than three previews.
                if (result.Error == AsrError.NotLoaded && _liveRunCount == 0) return;
                _liveScheduler.RecordObservation(result.RunMs, result.AudioMs, false, false);
                _liveVadUsed = false;
                return;
            }
            if (result.Aborted || result.Error == AsrError.Cancelled)
            {
                _liveScheduler.RecordObservation(0, 0, false, true);
                return;
            }

            _liveLastAppliedRevision = result.Revision;
            _liveScheduler.RecordObservation(result.Error == AsrError.Timeout ? PreviewTimeoutMs : result.RunMs, result.AudioMs, result.Ok, result.Aborted);
            if (result.RunMs > 0) _liveLastDecodeMs = result.RunMs;
            // Record the latest Silero verdict: the tick's activity handling respects
            // VadUsed && !VadHasSpeech, otherwise trusts the O(1) activity snapshot.
            _liveVadUsed = result.VadUsed;
            _liveVadHasSpeech = result.VadHasSpeech;
            _liveVadTrailingSilenceMs = result.VadTrailingSilenceMs;
            if (result.VadUsed && !result.VadHasSpeech)
            {
                int windowEndSamples = (int)(windowEndMs * TranscribeRequest.SampleRate / 1000L);
                _liveVadSilenceUpToSamples = Math.Max(_liveVadSilenceUpToSamples, windowEndSamples);
            }
            // Silero VAD drives pause feedback when the worker used it; the O(1)
            // activity snapshot drives pauses as the fallback when VadUsed is false.
            if (result.VadUsed)
            {
                if (result.Ok) _liveScheduler.NoteSilence(windowEndMs - result.VadTrailingSilenceMs, windowEndMs, result);
                bool wasSpeculativePause = _liveSpeculativePause;
                _livePauseDetected = result.VadTrailingSilenceMs >= 250;
                _liveSpeculativePause = result.VadTrailingSilenceMs >= 400;
                if (!result.VadHasSpeech)
                {
                    // Silence window: back the scheduler trigger off, but never invalidate
                    // an existing valid speculative final decode. Quiet speech may have been decoded all the same.
                    _liveScheduler.CancelLastTrigger(windowEndMs, (result.Words != null && result.Words.Length > 0) || !String.IsNullOrWhiteSpace(result.Text));
                }
                else if (wasSpeculativePause && result.VadTrailingSilenceMs < 250)
                {
                    SpeculativeFinalRun resumed = NoteSpeechResumedAfterPause();
                    if (resumed != null && !resumed.Completed && _local != null)
                    {
                        try { _local.Cancel(); }
                        catch (Exception) { }
                    }
                }
            }
            if (!result.Ok) return;
            _liveCrashes = 0;
            _liveRunCount++;
            _liveRunMsTotal += result.RunMs;

            int maxWindowMs = _liveScheduler.MaxWindowMs + (int)result.LeftOutMs;
            bool realTimes = result.Words != null && result.Words.Length > 0;
            LiveAgreementUpdate update = _liveScheduler.HeardPart
                ? _liveCommitter.UpdatePart(result.Words, result.Text, windowStartMs, windowEndMs, maxWindowMs, _livePauseDetected, realTimes)
                : _liveCommitter.Update(result.Words, result.Text, windowStartMs, windowEndMs, maxWindowMs, _livePauseDetected, realTimes);
            _liveScheduler.UnsettledFromMs = _liveCommitter.TentativeStartMs;
            update.HeardMs = windowEndMs;
            if (update.CommittedChanged)
            {
                _liveCommitCount++;
                _liveLagMsTotal += Math.Max(0, _takeAudio.SampleCount * 1000L / TranscribeRequest.SampleRate - update.CommittedEndMs);
            }
            ApplyLivePreviewUpdate(update);
        }

        private bool IsLiveTypingActive()
        {
            return IsLiveTypingUsable() && !PauseGate.IsPaused;
        }

        // Everything that ends live typing for the rest of the take; a pause does not.
        private bool IsLiveTypingUsable()
        {
            return _liveTypingEligible
                && !_liveTypingFocusLost
                && !_liveTypingPausedForCommand
                && !_liveTypingDiverged
                && !_liveTypingPasswordDetected
                && !_liveTypingUiaTimedOut;
        }

        private string ApplyLiveSafeText(string text)
        {
            return ApplyLiveSafeText(text, _takeContextTerms);
        }

        private string ApplyLiveSafeText(string text, string[] contextTerms)
        {
            if (text == null) return "";
            try
            {
                TextPipeline pipeline = _textPipeline;
                if (pipeline == null && _textRules != null)
                {
                    pipeline = NewTextPipeline(_textRules);
                    _textPipeline = pipeline;
                }
                if (pipeline == null) return text;
                if (contextTerms != null && contextTerms.Length > 0)
                    return pipeline.ApplyLiveSafe(text, contextTerms) ?? "";
                return pipeline.ApplyLiveSafe(text) ?? "";
            }
            catch (Exception) { return text; }
        }

        private LiveInputSender GetLiveSender()
        {
            LiveInputSender custom = _liveSenderOverride;
            return custom != null ? custom : SendLiveInput;
        }

        private bool HasLiveTypedText()
        {
            return LiveTakeSealed || HasTextSinceSeal();
        }

        private bool HasTextSinceSeal()
        {
            if (_liveTypedBuilder != null && _liveTypedBuilder.Length > 0) return true;
            return _livePatcher != null && !String.IsNullOrEmpty(_livePatcher.TypedText);
        }

        // Caret formatting for the COMPLETE desired live text, on every update: the first tick
        // types " hello", so every later hypothesis needs the same leading space and casing or it
        // no longer shares a prefix with the document. The context is frozen, not the result, so a
        // tentative "The" that becomes "Tuesday" or "TypeScript" still gets its own casing.
        private string FormatLiveDesiredText(string text)
        {
            if (String.IsNullOrEmpty(text)) return text;
            if (_liveCaretContextLocked) return FormatTextForTakeCaret(text);
            return FormatDeliveryTextForCaret(text, false);
        }

        // Splits one caret-formatted hypothesis back into its committed and tentative parts.
        // Formatting only ever touches the first character and may prepend a stop and a space, so the
        // boundary moves by that difference. Neither part is trimmed afterwards.
        private void FormatLivePartsForCaret(ref string committed, ref string tentative)
        {
            committed = committed ?? "";
            tentative = tentative ?? "";
            if (committed.Length == 0)
            {
                tentative = FormatLiveDesiredText(tentative);
                return;
            }
            string joined = LiveSpeculativePatcher.JoinParts(committed, tentative);
            string formatted = FormatLiveDesiredText(joined);
            committed = formatted.Substring(0, committed.Length + formatted.Length - joined.Length);
        }

        // Derives the tentative part of the combined hypothesis, which was cleaned in a single
        // pass over the raw text (cleaning already-clean text again can apply a second, unrelated
        // replacement to words that are typed already).
        internal static void SplitCleanHypothesis(string cleanCommitted, string cleanedCombined, string cleanedTentative,
            out string committed, out string tentative)
        {
            committed = cleanCommitted ?? "";
            string combined = cleanedCombined ?? "";
            if (committed.Length == 0)
            {
                tentative = combined;
                return;
            }
            if (!combined.StartsWith(committed, StringComparison.Ordinal))
            {
                // Cleaning changed a committed word across the seam: keep the committed text
                // stable and let the final pass reconcile that word.
                tentative = cleanedTentative ?? "";
                return;
            }
            string rest = combined.Substring(committed.Length);
            if (rest.Length > 0 && !Char.IsWhiteSpace(rest[0]) && !UnicodeTextInjector.AttachesLeftForTyping(rest[0]))
            {
                // The seam fell inside one token ("src" + "/app"): the whole token is tentative,
                // otherwise joining the parts again would put a space inside it.
                int tokenStart = committed.Length;
                while (tokenStart > 0 && !Char.IsWhiteSpace(committed[tokenStart - 1])) tokenStart--;
                rest = combined.Substring(tokenStart);
                committed = committed.Substring(0, tokenStart).TrimEnd();
            }
            tentative = rest.TrimStart();
        }

        // VerifyUiaTail compares the editor identity before it looks at timeouts, and a timed-out
        // or unsupported read carries no identity. That is "unknown", never proof of another
        // editor: one slow read must not end live typing for the whole take.
        internal static void VerifyLiveTail(string typedText, UiaTextTailResult tail, string editorRuntimeId,
            out bool verified, out bool diverged, out int verifiedChars)
        {
            if (tail.TimedOut || !tail.Supported || tail.IsPassword || !tail.IdentityVerified
                || (!String.IsNullOrEmpty(editorRuntimeId) && String.IsNullOrEmpty(tail.ElementRuntimeId)))
            {
                verified = false;
                diverged = false;
                verifiedChars = 0;
                return;
            }
            LiveTypingReconciler.VerifyUiaTail(typedText ?? "", tail, editorRuntimeId, out verified, out diverged, out verifiedChars);
        }

        // Astra Q3: every live send re-checks the foreign-input generation inside the
        // shouldAbort callback right before SendInput. A test sender override stays a plain
        // delegate call (the caller already checked HasForeignInputNow before sending).
        private LiveSendResult SendLiveGuarded(LiveTypingTarget target, int backspaces, string text,
            bool allowPasswordCache, out bool partialInsert, out string error)
        {
            return SendLiveGuardedPinned(target, backspaces, text, allowPasswordCache, CurrentForeignGeneration(),
                out partialInsert, out error);
        }

        // Aborts right before SendInput when any foreign input arrived after pinnedGeneration.
        private LiveSendResult SendLiveGuardedPinned(LiveTypingTarget target, int backspaces, string text,
            bool allowPasswordCache, long pinnedGeneration, out bool partialInsert, out string error)
        {
            LiveInputSender custom = _liveSenderOverride;
            if (custom != null)
                return custom(target, backspaces, text, allowPasswordCache, out partialInsert, out error);
            return UnicodeTextInjector.TrySendGuarded(target, backspaces, text, allowPasswordCache,
                out partialInsert, out error,
                delegate { return HasForeignInputNow() || CurrentForeignGeneration() != pinnedGeneration; });
        }

        private void ApplyLivePreviewUpdate(LiveAgreementUpdate update)
        {
            if (update == null) return;
            bool typingMode = _liveActiveMode == LivePreviewMode.TypeLive || _liveActiveMode == LivePreviewMode.Both;

            _liveLastRawCommitted = update.CommittedText ?? "";
            _liveLastRawTentative = update.TentativeText ?? "";
            if (update.OpenFrom >= 0 && !_liveUseSpeculative)
            {
                // Where typed words are never taken back, what may still change waits.
                _liveLastRawTentative = LiveSpeculativePatcher.JoinParts(_liveLastRawCommitted.Substring(update.OpenFrom), _liveLastRawTentative);
                _liveLastRawCommitted = _liveLastRawCommitted.Substring(0, update.OpenFrom);
            }
            if (!PauseGate.IsPaused) NoteLiveTypedRaw();
            NoteLiveWords(update.HeardMs);
            bool commandSpoken;
            bool whole = UpdateLiveSnapshot(typingMode, out commandSpoken);

            if (typingMode && _liveHasLatestUpdate && IsLiveTypingUsable())
            {
                if (commandSpoken)
                {
                    PauseLiveTypingForCommand();
                }
                else if (PauseGate.IsPaused)
                {
                    // The target is away: nothing is sent or queued. Returning derives the
                    // missing text from the snapshot above.
                }
                else if (_liveUseSpeculative && _livePatcher != null)
                {
                    // A running catch-up reads the snapshot itself on its next chunk.
                    if (!_liveCatchUpFlushing) ApplySpeculativeUpdate(_liveLastCleanCommitted, _liveLastCleanTentative);
                }
                else if (update.CommittedChanged && !String.IsNullOrWhiteSpace(_liveLastStableCommitted)
                    && !String.IsNullOrWhiteSpace(update.NewlyCommittedText))
                {
                    QueueStableCommitted();
                }
            }
            if (_liveActiveMode == LivePreviewMode.CaptionPill || _liveActiveMode == LivePreviewMode.Both)
            {
                // The caption goes on showing everything that was said.
                string ignored, captionCommitted = _liveLastCleanCommitted, captionTentative = _liveLastCleanTentative;
                if (!whole) CleanLiveHypothesis(_liveLastRawCommitted, _liveLastRawTentative, out ignored, out captionCommitted, out captionTentative);
                int strideMs = _liveScheduler != null ? _liveScheduler.CurrentStrideMs : 0;
                _overlay.SetLiveCaption(captionCommitted, captionTentative, strideMs);
                _liveShownCaption |= !String.IsNullOrWhiteSpace(captionCommitted) || !String.IsNullOrWhiteSpace(captionTentative);
            }
        }

        // What live typing aims for: the newest hypothesis from the last seal on, up to a command. Kept
        // on every update, also while paused: catching up types the newest snapshot. Returns whether it
        // is everything that was said. Without a place for the seal there is nothing to type.
        private bool UpdateLiveSnapshot(bool typingMode, out bool commandSpoken)
        {
            string committed = _liveLastRawCommitted ?? "", tentative = _liveLastRawTentative ?? "";
            commandSpoken = false;
            _liveHasLatestUpdate = CutSealedText(ref committed, ref tentative);
            if (!_liveHasLatestUpdate) return false;
            bool resolved = typingMode && ResolveSpokenEdits(ref committed, ref tentative, out commandSpoken);
            CleanLiveHypothesis(committed, tentative, out _liveLastStableCommitted, out _liveLastCleanCommitted, out _liveLastCleanTentative);
            HoldBackEnd(_liveCommandGuard, ref _liveLastStableCommitted);
            return !resolved && !LiveTakeSealed;
        }

        // The raw committed text and the raw combined hypothesis are each cleaned exactly once; the
        // tentative tail comes from the combined result (the seam filler between committed and
        // tentative is dropped there).
        private void CleanLiveHypothesis(string rawCommitted, string rawTentative, out string stableCommitted,
            out string committed, out string tentative)
        {
            string[] contextTerms = _takeContextTerms;
            stableCommitted = ApplyLiveSafeText(rawCommitted, contextTerms);
            string cleanedCombined = ApplyLiveSafeText(LiveSpeculativePatcher.JoinParts(rawCommitted, rawTentative), contextTerms);
            string prefix = stableCommitted;
            if (!cleanedCombined.StartsWith(prefix, StringComparison.Ordinal))
            {
                // The next word has decided about the stop or the filler the committed words ended with.
                HoldBackEnd(_liveCommandGuard, ref prefix);
                if (!cleanedCombined.StartsWith(prefix, StringComparison.Ordinal)) prefix = stableCommitted;
            }
            string cleanedTentative = cleanedCombined.StartsWith(prefix, StringComparison.Ordinal)
                ? "" : ApplyLiveSafeText(rawTentative, contextTerms);
            SplitCleanHypothesis(prefix, cleanedCombined, cleanedTentative, out committed, out tentative);
        }

        // Commands and spoken corrections, found in the raw text by the rules of the final pass, so
        // "Please send the file" and "I am sorry" are ordinary words. Text from a command on is held
        // back; a command that can no longer change ends live typing until the final pass. A spoken
        // correction is typed corrected where committed words may be replaced, and otherwise left to
        // the final pass as well. Returns whether the text was changed.
        private bool ResolveSpokenEdits(ref string committed, ref string tentative, out bool commandSpoken)
        {
            commandSpoken = false;
            string raw = LiveSpeculativePatcher.JoinParts(committed, tentative);
            int end = 0;
            bool closed = false;
            int command = _liveCommandGuard != null ? _liveCommandGuard.FindCommand(raw, out end, out closed) : -1;
            if (command >= 0)
            {
                commandSpoken = closed && end <= committed.Length;
                tentative = command > committed.Length ? raw.Substring(committed.Length, command - committed.Length).TrimStart() : "";
                if (command < committed.Length) committed = committed.Substring(0, command);
                raw = raw.Substring(0, command);
            }

            TextPipeline pipeline = _textPipeline;
            string corrected = pipeline != null ? pipeline.ApplyCorrections(raw) : raw;
            if (String.Equals(corrected, raw, StringComparison.Ordinal)) return command >= 0;
            string correctedCommitted = pipeline.ApplyCorrections(committed);
            if (!corrected.StartsWith(correctedCommitted, StringComparison.Ordinal))
            {
                // The correction reaches from the tentative into the committed words.
                int keep = LiveTypingReconciler.CommonPrefixLength(correctedCommitted, corrected);
                while (keep > 0 && !Char.IsWhiteSpace(corrected[keep - 1])) keep--;
                correctedCommitted = corrected.Substring(0, keep);
            }
            if (_liveUseSpeculative && _liveTargetTier == LiveTargetTier.TierA_Verified)
            {
                committed = correctedCommitted;
                tentative = corrected.Substring(correctedCommitted.Length).TrimStart();
            }
            else if (String.Equals(correctedCommitted, committed, StringComparison.Ordinal))
                tentative = corrected.Substring(committed.Length).TrimStart(); // only tentative words change
            else
            {
                commandSpoken |= !String.Equals(pipeline.ApplyCorrections(committed), committed, StringComparison.Ordinal);
                tentative = "";
            }
            return true;
        }

        private void PauseLiveTypingForCommand()
        {
            _liveTypingPausedForCommand = true;
            ClearLiveTypingQueues();
            NoteLiveTypingStopped("Command", "voice command or self-correction; the final pass finishes the text.");
        }

        // Goes on after the key is released where the caret can be confirmed then; elsewhere, and once
        // the take is finishing, the final pass delivers the rest.
        private void PauseForHeldModifier()
        {
            if (!_stopping && CanResumeAfterEdit)
            {
                EnterLiveTypingPendingClickVerify("ModifierHeld");
                return;
            }
            _liveTypingPausedForCommand = true;
            ClearLiveTypingQueues();
            NoteLiveTypingStopped("ModifierHeld", "a modifier key is held.");
        }

        // Full stop of everything queued: used when live typing ends for this take.
        private void ClearLiveTypingQueues()
        {
            StopLiveCatchUpTimer();
            if (_liveTypeQueue != null) _liveTypeQueue.Clear();
            _liveModifierWaitWatch = null;
            StopLiveTypeTimer();
        }

        // Removes trailing words in place: leading and inner whitespace stays exactly as it was.
        internal static string TrimTrailingWords(string text, int wordCount)
        {
            if (String.IsNullOrEmpty(text) || wordCount <= 0) return text ?? "";
            int end = text.Length;
            for (int i = 0; i < wordCount; i++)
            {
                while (end > 0 && Char.IsWhiteSpace(text[end - 1])) end--;
                while (end > 0 && !Char.IsWhiteSpace(text[end - 1])) end--;
            }
            while (end > 0 && Char.IsWhiteSpace(text[end - 1])) end--;
            return text.Substring(0, end);
        }

        // Holds back what the next word decides: trailing words that may still become a voice command, counted over
        // the combined hypothesis so a prefix split across the seam ("scratch" + "that") is seen too, a word that may
        // be a misheard name, fillers the clean-up drops then, and the stop or comma before them. In a pause to think
        // nobody knows yet whether the sentence is over. At the end of the take the final pass adds it.
        internal static void HoldBackEnd(LiveTypingCommandGuard guard, ref string committed, ref string tentative)
        {
            if (guard != null)
            {
                string[] words = LiveSpeculativePatcher.JoinParts(committed, tentative)
                    .Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                int fillers = guard.TrailingFillerWordCount(words), hold = Math.Max(guard.TrailingCommandPrefixWordCount(words), fillers);
                if (guard.EndsWithOpenName(words, hold)) hold++;
                int tentativeWords = (tentative ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Length;
                tentative = TrimTrailingWords(tentative, Math.Min(hold, tentativeWords));
                if (hold > tentativeWords) committed = TrimTrailingWords(committed, hold - tentativeWords);
                // Without the filler a stop may take the place of the comma before it.
                if (fillers > 0)
                {
                    tentative = (tentative ?? "").TrimEnd(',');
                    if (tentative.Length == 0) committed = (committed ?? "").TrimEnd(',');
                }
            }
            LiveSpeculativePatcher.HoldBackSentenceEnd(ref committed, ref tentative);
        }

        private static void HoldBackEnd(LiveTypingCommandGuard guard, ref string committed)
        {
            string none = "";
            HoldBackEnd(guard, ref committed, ref none);
        }

        // Reason-coded and at most once per reason and take; never contains text.
        private void NoteLivePatchDeferred(LivePatchStopReason reason)
        {
            if (reason == LivePatchStopReason.None || reason == LivePatchStopReason.NoOp) return;
            int bit = 1 << (int)reason;
            if ((_liveStopReasonsLogged & bit) != 0) return;
            _liveStopReasonsLogged |= bit;
            if (_log != null) _log.Info("Live typing patch deferred (reason=" + reason + ").");
        }

        private void ApplySpeculativeUpdate(string cleanCommitted, string cleanTentative)
        {
            if (_liveTarget == null) return;
            // Every trim happens on the cleaned text BEFORE caret formatting, so the space that
            // separates the dictation from the text before the caret can never be stripped.
            string plannedCommitted = cleanCommitted ?? "";
            string plannedTentative = cleanTentative ?? "";
            HoldBackEnd(_liveCommandGuard, ref plannedCommitted, ref plannedTentative);
            plannedCommitted = plannedCommitted.TrimEnd();
            plannedTentative = plannedTentative.TrimStart();
            FormatLivePartsForCaret(ref plannedCommitted, ref plannedTentative);

            bool patchDiverged;
            LivePatchPlan patch = _livePatcher.PlanUpdate(plannedCommitted, plannedTentative, _liveTargetTier, true, out patchDiverged, -1);
            if (patchDiverged) { NoteLivePatchDeferred(patch.StopReason); return; }
            if (patch.IsNoOp) return;
            if (patch.Backspaces > 0)
            {
                IntPtr focusHandle = _liveTarget.FocusHandle;
                if (ImeState.IsComposing(focusHandle))
                {
                    // IME opened mid-take: never backspace into a composition. Downgrade for the
                    // rest of the take and stop live typing so the final pass stays authoritative.
                    _liveTargetTier = LiveTargetTier.TierC_CommittedOnly;
                    _liveUseSpeculative = false;
                    _liveTypingDiverged = true;
                    ClearLiveTypingQueues();
                    NoteLiveTypingStopped("Ime", "IME composition during the take.");
                    return;
                }
            }

            // Only a destructive patch needs the document tail (TierA). A pure append removes
            // nothing and goes straight to the guarded send, which still checks the foreground
            // window, focus, password state and foreign input.
            if (patch.Backspaces > 0 && _liveTargetTier == LiveTargetTier.TierA_Verified)
            {
                string typedText = _liveTypedBuilder.ToString();
                UiaTextTailResult tail = ReadTailOrLater(_liveTarget.FocusHandle, TailProbeChars(typedText), 40, false);
                bool tailVerified;
                bool tailDiverged;
                int verifiedChars;
                VerifyLiveTail(typedText, tail, _liveTarget.EditorRuntimeId, out tailVerified, out tailDiverged, out verifiedChars);
                if (tailVerified) _liveTailWrongSinceMs = 0;
                if (tailDiverged)
                {
                    // A click or window switch that is not classified yet explains the mismatch.
                    if (DeferLiveSendForForeignInput() || PauseIfLiveTargetLeft()) return;
                    // So does a busy app that has not shown the last words yet: only what stays wrong is wrong.
                    if (_liveTailWrongSinceMs == 0 || PauseClockMs() - _liveTailWrongSinceMs > 4 * LiveTailWrongMs) _liveTailWrongSinceMs = PauseClockMs();
                    string problem = CaretProblem(tail, _liveTarget.EditorRuntimeId);
                    if ((problem == "OtherText" || problem == "EmptyBox") && PauseClockMs() - _liveTailWrongSinceMs < LiveTailWrongMs) return;
                    _liveTypingDiverged = true;
                    StopLiveTypeTimer();
                    NoteLiveTypingStopped(problem, "the box no longer ends with the typed text.");
                    return;
                }
                if (!tailVerified)
                {
                    // Never backspace blind: skip only this patch. The next tick plans again.
                    if (!_liveTailUnverifiedLogged)
                    {
                        _liveTailUnverifiedLogged = true;
                        if (_log != null) _log.Info("Live typing patch deferred (reason=" + (tail.TimedOut ? "TailTimedOut" : "TailUnverified") + ").");
                    }
                    return;
                }
                if (patch.Backspaces > verifiedChars)
                {
                    // Plan again within what UIA verified; the patch that is sent must be the last
                    // one planned, because RecordApplied consumes that plan's state.
                    patch = _livePatcher.PlanUpdate(plannedCommitted, plannedTentative, _liveTargetTier, true, out patchDiverged, verifiedChars);
                    if (patchDiverged) { NoteLivePatchDeferred(patch.StopReason); return; }
                    if (patch.IsNoOp) return;
                }
            }

            if (DeferLiveSendForForeignInput()) return;

            bool partialInsert;
            string error;
            Stopwatch sendWatch = Stopwatch.StartNew();
            LiveSendResult result = SendLiveGuarded(_liveTarget, patch.Backspaces, patch.InsertText, true, out partialInsert, out error);
            _liveMaxSendMs = Math.Max(_liveMaxSendMs, sendWatch.Elapsed.TotalMilliseconds);
            if (result == LiveSendResult.Sent)
            {
                _liveEditGapMs = -1; // what the user changes from now on is another edit
                _liveCaretContextLocked = true; // only now does the document depend on it
                _liveModifierWaitWatch = null;
                _liveAnswerWaitSinceMs = 0;
                _livePatcher.RecordApplied(patch.Backspaces, patch.InsertText);
                _liveTypedBuilder.Length = 0;
                _liveTypedBuilder.Append(_livePatcher.TypedText);
                return;
            }
            if (result == LiveSendResult.ModifierHeld)
            {
                // The patch is not recorded, so the next preview tick replans the same batch.
                // Bounded like the queued path: a key held past the limit pauses live typing.
                if (_liveModifierWaitWatch == null) _liveModifierWaitWatch = Stopwatch.StartNew();
                if (_liveModifierWaitWatch.ElapsedMilliseconds >= LiveModifierWaitLimitMs) PauseForHeldModifier();
                return;
            }
            if (HandleLiveSendInterrupted(result, partialInsert)) return;
            StopLiveTypingAfterSend(result, partialInsert, patch.Backspaces, patch.InsertText, error);
        }

        private const int LiveTailWrongMs = 3000;
        private const int LateReadMs = 2500;
        private const int LateReadKeptMs = 500;   // the box may change without a key or a click

        private sealed class LateTailRead
        {
            public IntPtr Focus;
            public string Typed;
            public int Chars;
            public bool WithTextAfter;
            public long Generation;
            public bool Answered;
            public long AnsweredAtMs;
            public UiaTextTailResult Tail;
        }

        // Waits for the box no longer than timeoutMs. A slow one (a busy PC) answers later, and the next call gets that
        // answer, if it is new and nothing was typed, pressed or clicked since the question. Until then every call says TimedOut at once.
        private UiaTextTailResult ReadTailOrLater(IntPtr focus, int tailChars, int timeoutMs, bool withTextAfter)
        {
            string typed = _liveTypedBuilder.ToString();
            long generation = CurrentForeignGeneration();
            LateTailRead late = _liveLateRead;
            if (late != null && !late.Answered) return new UiaTextTailResult(false, false, "", true);
            _liveLateRead = null;
            if (late != null && PauseClockMs() - late.AnsweredAtMs < LateReadKeptMs && late.Generation == generation && late.Focus == focus && late.Chars == tailChars
                && late.WithTextAfter == withTextAfter && late.Typed == typed) return late.Tail;

            LateTailRead read = new LateTailRead();
            read.Focus = focus;
            read.Typed = typed;
            read.Chars = tailChars;
            read.WithTextAfter = withTextAfter;
            read.Generation = generation;
            bool answersLater;
            UiaTextTailResult tail = UiaPasswordCheck.TryReadTailBeforeCaret(_liveTarget.WindowHandle, focus, tailChars, timeoutMs, false, withTextAfter,
                LateReadMs, delegate(UiaTextTailResult answer) { Post(delegate { OnLateTailRead(read, answer); }); }, out answersLater);
            if (answersLater) _liveLateRead = read;
            return tail;
        }

        // The words that waited for this answer go out now, not with the next words that are recognized.
        private void OnLateTailRead(LateTailRead read, UiaTextTailResult answer)
        {
            if (_liveLateRead != read) return; // another take
            read.Answered = true;
            read.AnsweredAtMs = PauseClockMs();
            read.Tail = answer;
            if (answer.TimedOut) _liveLateRead = null;
            else if (PauseGate.IsPaused) PauseGate.VerifySoon();
            else if (!_stopping && !_liveCatchUpFlushing && _liveUseSpeculative && _livePatcher != null && _liveHasLatestUpdate && IsLiveTypingUsable() && !HasForeignInputNow())
                ApplySpeculativeUpdate(_liveLastCleanCommitted, _liveLastCleanTentative);
        }

        // The target refused, or input failed and stayed so. Never retried here, as that could duplicate text.
        private void StopLiveTypingAfterSend(LiveSendResult result, bool partialInsert, int backspaces, string text, string error)
        {
            ClearLiveTypingQueues();
            if (result == LiveSendResult.PasswordField) _liveTypingPasswordDetected = _liveTypingFocusLost = true;
            else if (result == LiveSendResult.FocusLost || result == LiveSendResult.TargetChanged) _liveTypingFocusLost = true;
            else if (result == LiveSendResult.UiaTimeout) _liveTypingUiaTimedOut = true;
            else
            {
                if (partialInsert)
                {
                    // The record must say what is really on screen, or the final text repeats or loses a part of a word.
                    string landed = UnicodeTextInjector.AfterPartialSend(_liveTypedBuilder.ToString(), backspaces, text, UnicodeTextInjector.LastSentInputs);
                    _liveTypedBuilder.Length = 0;
                    _liveTypedBuilder.Append(landed);
                }
                if (partialInsert || HasLiveTypedText()) _liveTypingDiverged = true;
                else _liveTypingEligible = false;
            }
            NoteLiveTypingStopped(result + (partialInsert ? "Partial" : ""), error);
        }

        // Committed-only queue input: enqueue only the cleaned suffix that has not been queued
        // before (prefix derivation), falling back to the cleaned newly-committed delta when
        // live-safe re-cleaning changed the prefix (batch e.g. a filler dropping out).
        // A committed snapshot extends already-queued text only at a word boundary:
        // "send the file" -> "send the files today" is a textual prefix match but
        // would enqueue "s today" after the typed "file", duplicating text.
        private static bool IsCommittedTextExtension(string queued, string cleanCommitted)
        {
            if (queued == null || cleanCommitted == null) return false;
            if (!cleanCommitted.StartsWith(queued, StringComparison.Ordinal)) return false;
            if (cleanCommitted.Length == queued.Length) return true;
            char next = cleanCommitted[queued.Length];
            char last = queued.Length > 0 ? queued[queued.Length - 1] : ' ';
            // Sentence punctuation is confirmed one preview after its word and is typed without a
            // separating space, so it extends the queued text as well.
            return Char.IsWhiteSpace(next) || Char.IsWhiteSpace(last) || UnicodeTextInjector.AttachesLeftForTyping(next);
        }

        // Queues the newest committed text. Caret formatting applies to typing only; the caption
        // shows the cleaned text. Until something has reached the editor the caret context may
        // still arrive or change, so an unsent queue is rebuilt with it instead of extended.
        private void QueueStableCommitted()
        {
            string typedCommitted = FormatLiveDesiredText(_liveLastStableCommitted);
            // Shorter: its last words are held back, as they may be a command.
            if ((_liveQueuedCommittedText ?? "").StartsWith(typedCommitted, StringComparison.Ordinal)) return;
            if (!HasTextSinceSeal())
            {
                _liveQueuedCommittedText = "";
                _liveTypeQueue.Clear();
                _liveTypeWord = null;
                _liveTypeOffset = 0;
                _liveCaretLeadingSpacePending = false;
            }
            EnqueueCleanCommittedForTyping(typedCommitted, "");
        }

        // True when the first run, still unsent, was queued with an older caret context.
        private bool QueuedWithStaleCaretContext()
        {
            return !HasTextSinceSeal() && _liveHasLatestUpdate && !String.IsNullOrEmpty(_liveQueuedCommittedText)
                && !String.Equals(FormatLiveDesiredText(_liveLastStableCommitted), _liveQueuedCommittedText, StringComparison.Ordinal);
        }

        private void EnqueueCleanCommittedForTyping(string cleanCommitted, string cleanDelta)
        {
            string queued = _liveQueuedCommittedText ?? "";
            string delta;
            if (String.IsNullOrEmpty(queued))
            {
                delta = cleanCommitted;
                _liveCaretLeadingSpacePending = !String.IsNullOrEmpty(cleanCommitted) && cleanCommitted[0] == ' ';
            }
            else if (IsCommittedTextExtension(queued, cleanCommitted)) delta = cleanCommitted.Substring(queued.Length);
            else
            {
                // Prefix break (stream snapshot rewrote already-queued committed
                // text): stop live typing cleanly for the rest of the take and let
                // final reconciliation handle the replacement. Never append the
                // whole replacement string after text that is already typed.
                _liveTypingEligible = false;
                if (_liveTypeQueue != null) _liveTypeQueue.Clear();
                _liveModifierWaitWatch = null;
                StopLiveTypeTimer();
                _liveQueuedCommittedText = cleanCommitted ?? "";
                NoteLiveTypingStopped("Reworded", "committed text changed its beginning; the final pass finishes the text.");
                return;
            }
            _liveQueuedCommittedText = cleanCommitted ?? "";
            if (!String.IsNullOrWhiteSpace(delta)) EnqueueCommittedForTyping(delta);
        }

        private void EnqueueCommittedForTyping(string newlyCommitted)
        {
            string[] words = newlyCommitted.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) return;

            bool wasIdle = _liveTypeQueue.Count == 0 && _liveTypeWord == null && _liveTypeOffset == 0;
            string stop = "";
            for (int i = 0; i < words.Length; i++)
            {
                string sanitized = stop + UnicodeTextInjector.SanitizeForTyping(words[i]);
                // The stop that was held back goes out in one piece with the word after it.
                stop = i == 0 && words.Length > 1 && sanitized.Length > 0 && !LiveTypingReconciler.HasWords(sanitized) ? sanitized + " " : "";
                if (stop.Length == 0 && sanitized.Length > 0) _liveTypeQueue.Enqueue(sanitized);
            }
            if (_liveTypeQueue.Count > 0)
            {
                int strideMs = _liveScheduler != null ? _liveScheduler.CurrentStrideMs : 0;
                _liveTypeWordDelayMs = LiveTypingPace.WordDelayMs(_liveTypeQueue.Count, strideMs);
                EnsureLiveTypeTimer();
                // Send the first run synchronously when the queue was idle (zero timer wait);
                // remaining runs keep the paced timer cadence.
                if (wasIdle && _liveTarget != null) SendNextLiveTypeRun(GetLiveSender());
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
            // Deliberately no _stopping bail: already-committed words keep draining on the type
            // timer while the final decode runs. TryDeliverLiveTypedTake stops the timer before
            // reconciliation so no run can interleave with the final patch.
            if (_disposed || _takeId == 0 || !_takeLocal || _livePreviewTakeId != _takeId
                || !IsLiveTypingActive() || _liveTypeQueue.Count == 0)
            {
                // A paused take keeps its place inside the current word.
                if (PauseGate.IsPaused) PauseLiveTypeTimer();
                else StopLiveTypeTimer();
                StopLiveCatchUpTimer();
                return;
            }

            if (QueuedWithStaleCaretContext())
            {
                QueueStableCommitted(); // sends the rebuilt first run itself
                return;
            }

            if (_liveTypeWord == null)
            {
                if (_liveCatchUpFlushing) CoalesceLiveTypeQueue();
                string word = _liveTypeQueue.Peek();
                bool leadingSpace = _liveTypedBuilder.Length > 0 || _liveCaretLeadingSpacePending;
                _liveTypeWord = leadingSpace && !UnicodeTextInjector.AttachesLeftForTyping(word[0]) ? " " + word : word;
            }
            int runLength = _liveCatchUpFlushing ? LiveTypingPace.CatchUpRunLength(_liveTypeWord, _liveTypeOffset)
                : LiveTypingPace.RunLength(_liveTypeWord, _liveTypeOffset);
            string chunk = _liveTypeWord.Substring(_liveTypeOffset, runLength);
            if (DeferLiveSendForForeignInput()) return;
            bool partialInsert;
            string error;
            Stopwatch sendWatch = Stopwatch.StartNew();
            // Default sender path re-checks foreign input inside shouldAbort right before
            // SendInput; an injected sender (tests) keeps the plain delegate call above.
            LiveSendResult result = send == SendLiveInput && _liveSenderOverride == null
                ? SendLiveGuarded(_liveTarget, 0, chunk, true, out partialInsert, out error)
                : send(_liveTarget, 0, chunk, true, out partialInsert, out error);
            _liveMaxSendMs = Math.Max(_liveMaxSendMs, sendWatch.Elapsed.TotalMilliseconds);
            if (result == LiveSendResult.Sent)
            {
                _liveEditGapMs = -1; // what the user changes from now on is another edit
                _liveCaretContextLocked = true;
                _liveModifierWaitWatch = null;
                _liveAnswerWaitSinceMs = 0;
                _liveTypedBuilder.Append(chunk);
                _liveCaretLeadingSpacePending = false;
                _liveTypeOffset += runLength;
                if (_liveTypeOffset < _liveTypeWord.Length)
                {
                    _liveTypeTimer.Interval = LiveTypingPace.RunDelayMs;
                    return;
                }
                _liveTypeWord = null;
                _liveTypeOffset = 0;
                _liveTypeQueue.Dequeue();
                if (_liveTypeQueue.Count == 0)
                {
                    StopLiveTypeTimer();
                    StopLiveCatchUpTimer();
                }
                else _liveTypeTimer.Interval = _liveCatchUpFlushing ? LiveTypingPace.RunDelayMs : _liveTypeWordDelayMs;
                return;
            }
            if (result == LiveSendResult.ModifierHeld)
            {
                if (_liveCatchUpFlushing && !_stopping)
                {
                    EnterLiveTypingPauseAway();
                    return;
                }
                // Bounded retry while a modifier key is temporarily held.
                _liveTypeTimer.Interval = LiveTypingPace.RunDelayMs;
                if (_liveModifierWaitWatch == null) _liveModifierWaitWatch = Stopwatch.StartNew();
                if (_liveModifierWaitWatch.ElapsedMilliseconds >= LiveModifierWaitLimitMs) PauseForHeldModifier();
                return;
            }

            if (HandleLiveSendInterrupted(result, partialInsert)) return;
            StopLiveTypingAfterSend(result, partialInsert, 0, chunk, error);
        }

        // Called at key-up before starting the final local transcription: aborts any in-flight
        // preview immediately so the final decode is never delayed, while preserving the live-typed
        // record for final reconciliation. Returns committed text to display during final decoding.
        private string StopLocalLivePreviewForFinal()
        {
            string committed;
            string tentative;
            StopLocalLivePreviewForFinal(out committed, out tentative);
            return committed;
        }

        // Full form: also returns the tentative tail so the caption freezes with tentative words
        // softly visible during finalization instead of vanishing. The type queue is NOT cleared
        // and the type timer keeps draining committed words during the final decode;
        // TryDeliverLiveTypedTake stops it before reconciliation.
        private void StopLocalLivePreviewForFinal(out string committed, out string tentative)
        {
            committed = null;
            tentative = null;
            if (_liveRunCount > 0 && _liveScheduler != null)
                _log.Info(String.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "Live preview timings: {0} decodes, avg {1:F0} ms, stride {2} ms, {3} commits, avg lag {4:F0} ms, slowest input {5:F0} ms.",
                    _liveRunCount, _liveRunMsTotal / _liveRunCount, _liveScheduler.CurrentStrideMs, _liveCommitCount,
                    _liveCommitCount > 0 ? _liveLagMsTotal / _liveCommitCount : 0, _liveMaxSendMs));
            if (_livePreviewTimer != null) _livePreviewTimer.Stop();
            ShowLiveTypingPaused(false);
            // Catching up ends here, so the typed record is exact for the final pass.
            StopLiveCatchUpTimer();
            _liveStreamingSealed = true;
            // Key-up cancels any background chunk decode immediately; sealed chunks stay
            // usable for the cached final, an unfinished decode is discarded.
            bool chunkInFlight = false;
            lock (CachedChunkLock()) chunkInFlight = _cachedChunkDecodeInFlight;
            if (chunkInFlight && _local != null)
            {
                try { _local.Cancel(); }
                catch (Exception) { }
            }
            AbortLocalLivePreview();
            if (_liveShownCaption)
            {
                if (_liveStreamingBegun || _liveStreamingWanted)
                {
                    committed = _liveStreamCommittedText;
                    tentative = _liveStreamTentativeText;
                }
                if (_liveCommitter != null)
                {
                    if (String.IsNullOrEmpty(committed)) committed = _liveCommitter.CommittedText;
                    if (String.IsNullOrEmpty(tentative)) tentative = _liveCommitter.TentativeText;
                }
            }
        }

        // ---- Pause while the target is away, verified resume, catch-up ----

        // Lazy so a partially constructed instance still has a gate.
        private LivePauseResumeGate PauseGate
        {
            get { return _livePauseGate ?? (_livePauseGate = new LivePauseResumeGate()); }
        }

        // Whether UI Automation can prove that the caret still follows the text typed live: the
        // only thing that may resume a paused take. This holds for a committed-only editor whose
        // id was captured as well; it says nothing about speculative backspaces.
        private bool CanVerifyLiveCaret
        {
            get
            {
                return _liveTarget != null && (_liveTargetTier == LiveTargetTier.TierA_Verified
                    || !String.IsNullOrEmpty(_liveTarget.EditorRuntimeId));
            }
        }

        // The box was really read in this take, so an edit in it can be recognized and followed. Any
        // other box keeps the simple rule: the first key ends live typing.
        private bool CanResumeAfterEdit
        {
            get
            {
                return _liveTextAfterCaret != null && _liveTarget != null && !String.IsNullOrEmpty(_liveTarget.EditorRuntimeId)
                    && HasLiveTypedText();
            }
        }

        private long CurrentForeignGeneration()
        {
            ShortcutHook input = _input;
            return input != null ? input.ForeignInputGeneration : 0;
        }

        private long PauseClockMs()
        {
            Func<long> clock = _livePauseClockOverride;
            return clock != null ? clock() : LivePauseClock.ElapsedMilliseconds;
        }

        // Same queries and seams as the guarded sender, so the poll and a send never disagree
        // about whether the target is in front.
        private static IntPtr QueryLiveForeground()
        {
            Func<IntPtr> probe = UnicodeTextInjector.ForegroundWindowOverride;
            return probe != null ? probe() : TargetRestore.Native.Foreground();
        }

        private static IntPtr QueryLiveFocus(IntPtr window)
        {
            Func<IntPtr, IntPtr> probe = UnicodeTextInjector.FocusOfOverride;
            return probe != null ? probe(window) : AutoPaste.FocusOf(window);
        }

        private static bool IsLiveTargetInFront(LiveTypingTarget target, out IntPtr currentFocus)
        {
            currentFocus = IntPtr.Zero;
            if (target == null || QueryLiveForeground() != target.WindowHandle) return false;
            currentFocus = QueryLiveFocus(target.WindowHandle);
            return target.FocusHandle == IntPtr.Zero || currentFocus == target.FocusHandle;
        }

        // Same window and process instance as at take start. Without the hung check, which can
        // block the UI thread for 250 ms.
        private bool IsLiveTargetAlive()
        {
            TakeTarget origin = _takeTarget;
            if (origin == null || origin.Window == IntPtr.Zero) return true;
            IWindowApi api = TargetRestore.Native;
            if (!api.Exists(origin.Window)) return false;
            if (origin.ProcessId == 0) return true;
            return api.ProcessOf(origin.Window) == origin.ProcessId
                && (origin.ProcessStart == 0 || api.ProcessStart(origin.ProcessId) == origin.ProcessStart);
        }

        private LiveSendResult CheckLiveTarget(LiveTypingTarget target, bool requireNoModifiers, bool allowPasswordCache, out string reason)
        {
            Func<LiveTypingTarget, bool, bool, LiveSendResult> custom = _liveCheckTargetOverride;
            if (custom == null) return UnicodeTextInjector.CheckTargetLive(target, requireNoModifiers, allowPasswordCache, out reason);
            LiveSendResult result = custom(target, requireNoModifiers, allowPasswordCache);
            reason = result.ToString();
            return result;
        }

        // Hook thread. The foreground window comes from the hook callback, while the input was being
        // routed: later, a key typed in a dialog could look like one typed in the target, or the
        // other way round.
        private void OnForeignInputDetailDuringTake(ForeignInputInfo info)
        {
            IntPtr foreground = info.ForegroundWindow != IntPtr.Zero ? info.ForegroundWindow : QueryLiveForeground();
            Post(delegate { HandleForeignInputDetailOnUi(info, foreground); });
        }

        private void HandleForeignInputDetailOnUi(ForeignInputInfo info, IntPtr foreground)
        {
            if (_disposed || _takeId == 0 || !_takeLocal || _liveTarget == null
                || _liveTypingDiverged || _liveTypingPasswordDetected) return;
            // Queued during an earlier take.
            if (info.Generation > 0 && info.Generation <= _liveTakeStartForeignGeneration) return;
            // Counted before any other return, or input that needs no action would look like a gap.
            bool inputMissed = info.Generation > _liveLastClassifiedForeignGeneration + 1;
            _liveLastClassifiedForeignGeneration = Math.Max(_liveLastClassifiedForeignGeneration, info.Generation);

            // Live typing that has ended (or is finishing) neither pauses nor resumes, but an edit
            // in the target still decides where the final text may go.
            bool usable = !_stopping && IsLiveTypingUsable();
            if (!usable && !HasLiveTypedText()) return;

            LivePauseResumeGate gate = PauseGate;
            // The hook's queue overflowed while the target was being typed into: what is missing may
            // have been an edit. While paused, the caret check on return covers it.
            if (inputMissed && !gate.IsPaused)
            {
                if (!CanVerifyLiveCaret)
                {
                    HandleForeignInputDuringTakeOnUi("InputMissed", true);
                    return;
                }
                NoteInputInTarget(false);
                if (usable) EnterLiveTypingPendingClickVerify("InputMissed");
            }
            IntPtr targetWindow = _liveTarget.WindowHandle;
            if (gate.IsPaused && info.Kind == ForeignInputKind.Keyboard && foreground != targetWindow) return;

            IntPtr clickRoot = IntPtr.Zero;
            bool inTargetClientRect = false;
            if (info.Kind == ForeignInputKind.MouseButton)
            {
                LiveClickInspector inspect = _liveClickInspectorOverride;
                if (inspect != null) inspect(info.MouseX, info.MouseY, targetWindow, out clickRoot, out inTargetClientRect);
                else ShortcutHook.InspectClickPoint(info.MouseX, info.MouseY, targetWindow, out clickRoot, out inTargetClientRect);
            }
            ForeignInputDisposition disposition = ShortcutHook.ClassifyForeignInput(info, targetWindow, foreground,
                clickRoot, inTargetClientRect, CanVerifyLiveCaret);
            bool menuWasOpen = _liveMenuOpen;
            bool inTarget = disposition == ForeignInputDisposition.DivergeTargetEdit || disposition == ForeignInputDisposition.VerifyOnTargetClick;
            // The arrow keys only move about in it.
            _liveMenuOpen = inTarget && (ShortcutHook.OpensMenu(info) || (menuWasOpen && ShortcutHook.IsCaretKey(info)));
            if (disposition == ForeignInputDisposition.DivergeTargetEdit)
            {
                bool key = info.Kind == ForeignInputKind.Keyboard;
                if (!CanResumeAfterEdit)
                {
                    HandleForeignInputDuringTakeOnUi(key ? "Key" : "Click", key);
                    return;
                }
                bool edits = key && ShortcutHook.IsEditKey(info);
                NoteInputInTarget(!key || edits || ShortcutHook.IsCaretKey(info));
                if (edits) _liveEditKeyAtMs = PauseClockMs();
                else if (info.Vk == 0x0D) _liveEditKeyAtMs = 0;
                if (edits || info.Vk == 0x0D) _liveEditAudioMs = LiveAudioMs();
                _liveEnterLast = info.Vk == 0x0D;
                _liveEnterPressed |= _liveEnterLast;
                if (info.Vk == 0x0D) _liveSentByEnter |= !info.Shift && (!_liveTargetLeft || _liveTextStillHere);
                else if (edits && info.Vk != 0x08 && info.Vk != 0x2E) _liveSentByEnter = false; // those two leave an empty box empty
                if (ShortcutHook.StaysInDocument(info)) _liveTargetEdited = true;
                else NoteLiveTargetLeft();
                if (usable) EnterLiveTypingPendingClickVerify("Key", true); // else the read at the end of the take decides
                return;
            }
            if (disposition == ForeignInputDisposition.VerifyOnTargetClick && inTargetClientRect)
            {
                NoteInputInTarget(true);
                _liveTargetClicks++;
                NoteLiveTargetLeft(); // also after the stop: the click may have opened another conversation
            }
            if (disposition == ForeignInputDisposition.PauseAway && clickRoot != targetWindow && IsOfTargetProcess(clickRoot)) _liveTargetClicks++; // Undo in a menu, perhaps
            if (menuWasOpen && !inTarget) NoteInputInTarget(true);
            if (!usable) return; // the read at the end of the take decides

            // Clicking elsewhere without editing only waits for the caret to come back.
            if (disposition == ForeignInputDisposition.VerifyOnTargetClick)
            {
                NoteLiveTargetLeft();
                EnterLiveTypingPendingClickVerify("Click");
            }
            else if (menuWasOpen)
            {
                NoteLiveTargetLeft();
                EnterLiveTypingPendingClickVerify("Menu", true); // the box needs a moment, as after a key
            }
            else if (disposition == ForeignInputDisposition.PauseAway) EnterLiveTypingPauseAway("SwitchingAway");
            // Input away from the target that came before the last resume is settled already.
            else if (!gate.IsPaused && info.Generation > gate.SafeForeignGeneration) EnterLiveTypingPauseAway("InputElsewhere");
        }

        private void EnterLiveTypingPauseAway(string reason = "FocusLeft")
        {
            NoteLiveTargetLeft();
            NoteLiveTargetAway();
            SuspendLiveTypingInput();
            PauseGate.EnterPausedAway(true);
            NoteLiveTypingPaused(reason, CanVerifyLiveCaret ? "will catch up on return."
                : "the caret cannot be checked there, so the final pass delivers the rest.");
        }

        private void NoteLiveTargetLeft()
        {
            _liveTargetLeft = true;
            _liveTextStillHere = false;
        }

        // What is chosen in a menu of the target, like Undo, is an edit and no trip to another window. Chrome's menu
        // has no owner, so every window of the same process counts as the target's own.
        private void NoteLiveTargetAway()
        {
            if (_liveTargetAway || _liveTarget == null) return;
            IntPtr front = QueryLiveForeground();
            if (front == IntPtr.Zero || front == _liveTarget.WindowHandle) return;
            _liveTargetAway = !IsOfTargetProcess(front);
        }

        private bool IsOfTargetProcess(IntPtr window)
        {
            uint process = TargetRestore.Native.ProcessOf(window);
            return process != 0 && process == TargetRestore.Native.ProcessOf(_liveTarget.WindowHandle);
        }

        private void EnterLiveTypingPendingClickVerify(string reason, bool afterKey = false)
        {
            SuspendLiveTypingInput();
            PauseGate.EnterPendingTargetClickVerify(afterKey);
            NoteLiveTypingPaused(reason, "checking the caret.");
        }

        // Stops sending, but keeps the queue, the held words and the place inside the current word.
        private void SuspendLiveTypingInput()
        {
            StopLiveCatchUpTimer();
            PauseLiveTypeTimer();
            _liveModifierWaitWatch = null;
        }

        // Every pause, stop, resume and fallback logs a fixed reason code and counts, never any text. The three
        // Note... methods are the only places where live typing pauses, goes on and ends for the take, so the
        // pill follows them.
        private void NoteLiveTypingPaused(string reason, string message)
        {
            ShowLiveTypingPaused(true);
            if (_livePausedAwayLogged) return;
            _livePausedAwayLogged = true;
            _liveCaretProblem = null;
            if (_log != null) _log.Info("Live typing paused (reason=" + reason + ", typed=" + _liveTypedBuilder.Length + "): " + message);
        }

        private void NoteLiveTypingStopped(string reason, string message)
        {
            if (_log != null) _log.Info("Live typing stopped (reason=" + reason + ", typed=" + _liveTypedBuilder.Length + "): " + message);
            ShowLiveTypingPaused(false);
            // Only while the user speaks on, and expects more words in a text that has some.
            if (_stopping || _liveStopShown || _liveTypingPasswordDetected || !HasLiveTypedText()) return;
            _liveStopShown = true;
            ShowAlert(PillAlert.LiveTypingStopped);
        }

        private void NoteLiveTypingResumed(LiveCaretPlace place)
        {
            _livePausedAwayLogged = false;
            _liveCaretProblem = null;
            _log.Info("Live typing resumed (reason=" + place + "); catching up.");
            ShowLiveTypingPaused(false);
        }

        // Bars on the pill for every pause. The end of a pause also ends the request to click.
        private void ShowLiveTypingPaused(bool paused)
        {
            _livePauseShown = paused;
            if (_overlay != null) _overlay.SetLiveTypingPaused(paused);
            if (!paused) ShowLiveTypingWaiting(false);
        }

        private void ShowLiveTypingWaiting(bool waiting)
        {
            if (!waiting) _liveWaitingSinceMs = -1;
            if (waiting == _liveWaitingShown) return;
            _liveWaitingShown = waiting;
            if (waiting) ShowAlert(PillAlert.LiveTypingWaiting);
            else EndAlert(PillAlert.LiveTypingWaiting);
        }

        private const int LiveWaitingAlertMs = 3000;

        // Asks for a click only when one helps: the user is back in the window and speaks, and for three
        // seconds the caret was neither found at the end of the dictation nor put back there.
        private void CheckLiveTypingWaiting()
        {
            if (!PauseGate.IsPaused || !IsLiveTypingUsable() || !CanVerifyLiveCaret || LiveWordCount() <= _liveWordsAtRest || LiveEditGoesOn()
                || QueryLiveForeground() != _liveTarget.WindowHandle) ShowLiveTypingWaiting(false);
            else if (_liveWaitingSinceMs < 0) _liveWaitingSinceMs = PauseClockMs();
            else if (PauseClockMs() - _liveWaitingSinceMs >= LiveWaitingAlertMs) ShowLiveTypingWaiting(true);
        }

        // Another message on the pill has wiped them off.
        private void PutBackLiveTypingSigns()
        {
            if (_livePauseShown) _overlay.SetLiveTypingPaused(true);
            if (_liveWaitingShown) AlertOnPill(PillAlert.LiveTypingWaiting, true);
        }

        // Once per reason, not for every check of the same pause.
        private void NoteCaretProblem(string problem)
        {
            if (problem == _liveCaretProblem) return;
            _liveCaretProblem = problem;
            if (_log != null && problem != null) _log.Info("Live typing caret not confirmed (reason=" + problem + ").");
        }

        // Why a read does not show the caret after the typed text.
        internal static string CaretProblem(UiaTextTailResult tail, string editorRuntimeId)
        {
            return tail.TimedOut ? "Timeout" : tail.IsPassword ? "Password" : !tail.Supported ? "Unreadable"
                : !tail.IdentityVerified || (!String.IsNullOrEmpty(editorRuntimeId) && String.IsNullOrEmpty(tail.ElementRuntimeId)) ? "NoIdentity"
                : !UiaPasswordCheck.EditorIdentityMatches(editorRuntimeId, tail.ElementRuntimeId) ? "OtherBox"
                : tail.HasSelection ? "Selection" : LiveSeal.TrimBox(tail.TailText).Length == 0 ? "EmptyBox" : "OtherText";
        }

        // Pauses when the target is gone from the front. False when it is still there, or when
        // the take is finishing.
        private bool PauseIfLiveTargetLeft()
        {
            IntPtr ignored;
            return !IsLiveTargetInFront(_liveTarget, out ignored) && PauseForLostTarget();
        }

        private bool PauseForLostTarget()
        {
            if (_stopping) return false;
            EnterLiveTypingPauseAway();
            return true;
        }

        // True when unclassified foreign input forbids a send. The classifier is already queued on
        // this thread and decides between pause and divergence; at key-up the final pass does.
        private bool DeferLiveSendForForeignInput()
        {
            if (!HasForeignInputNow()) return false;
            if (_stopping || _liveTypingDiverged) StopLiveTypeTimer();
            else PauseIfLiveTargetLeft();
            return true;
        }

        // Sends that stopped only because the user did something: nothing was typed, so the take
        // waits instead of ending.
        private bool HandleLiveSendInterrupted(LiveSendResult result, bool partialInsert)
        {
            if (result == LiveSendResult.Aborted)
            {
                DeferLiveSendForForeignInput();
                return true;
            }
            // A slow answer says nothing about the target: look again, as after a click. In a box that cannot be read the
            // words wait for the answer, which is kept when it comes.
            if (result == LiveSendResult.UiaTimeout && CanVerifyLiveCaret && !_stopping)
            {
                EnterLiveTypingPendingClickVerify("PasswordCheckTimeout");
                return true;
            }
            // The same goes for input that did not go in at all: Notepad did not answer in time.
            if ((result == LiveSendResult.UiaTimeout || (result == LiveSendResult.InputFailed && !partialInsert)) && !_stopping && _input != null && AppMayStillAnswer())
            {
                if (_liveTypeTimer != null) _liveTypeTimer.Interval = 100;
                return true;
            }
            return (result == LiveSendResult.FocusLost || result == LiveSendResult.TargetChanged) && PauseForLostTarget();
        }

        private const int LiveAnswerWaitMs = 5000;
        private const int LiveAnswerPauseMs = 2000;   // no try for so long (silence, a pause): the wait starts again

        private bool AppMayStillAnswer()
        {
            long now = PauseClockMs();
            if (_liveAnswerWaitSinceMs == 0 || now - _liveAnswerTriedAtMs > LiveAnswerPauseMs) _liveAnswerWaitSinceMs = now;
            _liveAnswerTriedAtMs = now;
            return now - _liveAnswerWaitSinceMs < LiveAnswerWaitMs;
        }

        // Foreign input the pause gate has not accounted for: either still to be classified or,
        // at key-up, possibly an edit in the target. _input is null in the RegisterHotKey
        // fallback (no detection).
        private bool HasForeignInputNow()
        {
            return _liveTypingDiverged
                || (_input != null && !PauseGate.IsPaused && CurrentForeignGeneration() != PauseGate.SafeForeignGeneration);
        }

        // The user edited the target: live typing ends for this take.
        private void HandleForeignInputDuringTakeOnUi(string reason, bool mayBeEdit)
        {
            if (_disposed || _takeId == 0 || !_takeLocal) return;
            if (_liveTypingDiverged) return;
            if (!HasLiveTypedText())
            {
                // Nothing was typed live: no divergence, so the normal Deliver/AutoPaste path
                // still runs at take end.
                if (!_liveTypingEligible) return;
                _liveTypingEligible = false;
                ClearLiveTypingQueues();
                NoteLiveTypingStopped(reason, "input in the target before any live text was typed.");
                return;
            }
            _liveTypingDiverged = true;
            if (mayBeEdit) _liveTargetEdited = true;
            ClearLiveTypingQueues();
            NoteLiveTypingStopped(reason, "input in a target whose text cannot be followed.");
        }

        // Every preview tick: notices a lost target even without any hook event (an elevated window
        // in front hides all input) and resumes after a settled, verified return. The gate spaces
        // the checks out and, after repeated timeouts, goes on checking slowly.
        private void PollLiveTypingPauseResume()
        {
            if (_liveActiveMode != LivePreviewMode.TypeLive && _liveActiveMode != LivePreviewMode.Both) return;
            if (_liveTargetUnchecked) CheckLiveTargetAgain();
            if (_liveTarget == null || _liveCatchUpFlushing || !IsLiveTypingUsable()) return;

            IntPtr currentFocus;
            bool inFront = IsLiveTargetInFront(_liveTarget, out currentFocus);
            LivePauseResumeGate gate = PauseGate;
            if (inFront && !gate.IsPaused) UiaPasswordCheck.RenewTakeCache(_liveTarget.WindowHandle);
            if (_liveTextAfterReadsLeft > 0 && inFront && !gate.IsPaused) ReadTextAfterFirstWords();
            bool wasPaused = gate.IsPaused;
            LiveResumeAction action = gate.EvaluateTick(PauseClockMs(), inFront, UnicodeTextInjector.IsModifierHeld(),
                UnicodeTextInjector.IsMouseButtonHeld(), true, _liveMenuOpen || LiveEditGoesOn());
            if (!wasPaused)
            {
                if (gate.IsPaused) EnterLiveTypingPauseAway();
                return;
            }
            if (!inFront)
            {
                NoteLiveTargetAway();
                _liveMenuOpen = false; // it has closed
            }
            if (action == LiveResumeAction.VerifyNow && !_liveCaretMoving) TryVerifyAndResumeLiveTyping(currentFocus);
            CheckLiveTypingWaiting();
        }

        private const int MaxTextAfterReads = 3;
        private const int TextAfterReadDelayMs = 300;

        // Once per take, in the background: what follows the caret is only certain when the first words
        // have arrived. Before that an empty box may report its label or a line break as its text, and a
        // browser that was just started no text at all. Tried again when the box did not answer.
        private void ReadTextAfterFirstWords()
        {
            if (!HasTextSinceSeal() || LiveTakeSealed || HasForeignInputNow()) return;
            long now = PauseClockMs();
            if (_liveTextAfterReadAtMs == 0) _liveTextAfterReadAtMs = now + TextAfterReadDelayMs;
            if (now < _liveTextAfterReadAtMs) return;
            _liveTextAfterReadsLeft--;
            _liveTextAfterReadAtMs = now + 5 * TextAfterReadDelayMs;
            int takeId = _takeId;
            long generation = CurrentForeignGeneration();
            string typed = _liveTypedBuilder.ToString();
            IntPtr window = _liveTarget.WindowHandle, focus = _liveTarget.FocusHandle;
            ThreadPool.QueueUserWorkItem(delegate
            {
                UiaTextTailResult tail;
                try { tail = UiaPasswordCheck.TryReadTailBeforeCaret(window, focus, UiaPasswordCheck.MaxTailChars, 1500, true, true); }
                catch (Exception) { return; }
                Post(delegate { if (takeId == _takeId) OnTextAfterFirstWords(tail, typed, generation); });
            });
        }

        private void OnTextAfterFirstWords(UiaTextTailResult tail, string typed, long generation)
        {
            if (_liveTarget == null || LiveTakeSealed || PauseGate.IsPaused || HasForeignInputNow() || CurrentForeignGeneration() != generation
                || !tail.Supported || tail.TimedOut || tail.IsPassword || tail.HasSelection || !tail.IdentityVerified || tail.TextAfter == null
                || String.IsNullOrEmpty(tail.ElementRuntimeId)
                || !UiaPasswordCheck.EditorIdentityMatches(_liveTarget.EditorRuntimeId, tail.ElementRuntimeId)) return;
            if (!ShowsTypedWords(tail.TailText, typed) && !ShowsTypedWords(tail.TailText, _liveTypedBuilder.ToString()))
            {
                // Words may still be on their way, so only the last try decides. VS Code shows every reader
                // "The editor is not accessible" instead of its text: such a box is not followed in this take.
                if (_liveTextAfterReadsLeft > 0) return;
                _liveTextAfterCaret = null;
                NoteCaretProblem("WordsNotReadable");
                return;
            }
            _liveWordsSeen = true;
            _liveTextAfterReadsLeft = 0;
            _liveTextAfterCaret = tail.TextAfter;
            if (String.IsNullOrEmpty(_liveTarget.EditorRuntimeId)) _liveTarget = LiveTargetWithFocus(_liveTarget.FocusHandle, tail.ElementRuntimeId);
        }

        // The typed text before the caret, or a long end of it with newer words behind.
        private static bool ShowsTypedWords(string tailText, string typed)
        {
            string shown = LiveSeal.PlainChars(tailText), end = LiveSeal.PlainChars(typed.Substring(Math.Max(0, typed.Length - 32))).Trim();
            return end.Length > 0 && (LiveSeal.TrimBoxEnd(shown).EndsWith(end, StringComparison.Ordinal)
                || (end.Length >= 12 && shown.IndexOf(end, StringComparison.Ordinal) >= 0));
        }

        private void StopLiveTypingForLostTarget(string reason)
        {
            _liveTypingFocusLost = true;
            ClearLiveTypingQueues();
            NoteLiveTypingStopped("WindowClosed", reason);
        }

        private void StopLiveTypingForPassword()
        {
            _liveTypingPasswordDetected = true;
            _liveTypingFocusLost = true;
            ClearLiveTypingQueues();
            NoteLiveTypingStopped("PasswordField", "the focused field is a password box.");
        }

        private void KeepPausedForCaret(bool hasTypedText)
        {
            if (hasTypedText) _liveCaretUnverified = true;
            PauseGate.OnVerifyDifferentEditorOrSelection(PauseClockMs());
        }

        // Resumes only when the same window, control, editor and caret are confirmed, and nothing
        // happened while that was being checked. The same window and control are not enough: the
        // tabs and panes of a browser or Electron app share both.
        private void TryVerifyAndResumeLiveTyping(IntPtr currentFocus)
        {
            // A UAC prompt or the lock screen has the keyboard, although the target still looks focused.
            if (!DesktopGuard.IsDefaultInputDesktop())
            {
                PauseGate.NoteFocusLeft();
                return;
            }
            if (!IsLiveTargetAlive())
            {
                StopLiveTypingForLostTarget("the original window was closed or restarted.");
                return;
            }

            LivePauseResumeGate gate = PauseGate;
            if (_liveLateRead != null && !_liveLateRead.Answered)
            {
                gate.OnVerifyTimedOutOrUnsupported(); // nothing to ask before the box has answered the last question
                return;
            }
            // Read before any wait below: input during a check must count as new.
            long candidateGen = CurrentForeignGeneration();
            IntPtr focus = currentFocus != IntPtr.Zero ? currentFocus : _liveTarget.FocusHandle;
            bool rebindFocus = _liveTarget.FocusHandle == IntPtr.Zero && currentFocus != IntPtr.Zero;
            LiveTypingTarget checkedTarget = rebindFocus ? LiveTargetWithFocus(currentFocus, null) : _liveTarget;

            string reason;
            LiveSendResult check = CheckLiveTarget(checkedTarget, true, false, out reason);
            if (check == LiveSendResult.PasswordField)
            {
                StopLiveTypingForPassword();
                return;
            }
            if (check == LiveSendResult.ModifierHeld) return;
            // The read of the box below asks that same box whether it takes a password, before it reads any text.
            if (check == LiveSendResult.UiaTimeout) NoteCaretProblem("PasswordCheckTimeout");
            else if (check != LiveSendResult.Sent)
            {
                gate.NoteFocusLeft();
                return;
            }

            if (ImeState.IsComposing(focus))
            {
                _liveTargetTier = LiveTargetTier.TierC_CommittedOnly;
                _liveUseSpeculative = false;
                if (HasLiveTypedText()) _liveTypingDiverged = true;
                else _liveTypingEligible = false;
                ClearLiveTypingQueues();
                NoteLiveTypingStopped("Ime", "IME composition during the take.");
                return;
            }

            if (!CanVerifyLiveCaret)
            {
                NoteCaretProblem("NoIdentity");
                gate.KeepPausedOnMismatch(true); // never resume blind; the final pass delivers the rest
                return;
            }
            string typedText = _liveTypedBuilder.ToString();
            UiaTextTailResult tail;
            int verifiedChars;
            LiveCaretPlace place = LocateLiveCaret(focus, false, out tail, out verifiedChars);
            if (tail.IsPassword)
            {
                StopLiveTypingForPassword();
                return;
            }
            if (place == LiveCaretPlace.Unknown || place == LiveCaretPlace.Elsewhere)
                NoteCaretProblem(CaretProblem(tail, _liveTarget.EditorRuntimeId));
            if (place == LiveCaretPlace.Unknown)
            {
                gate.OnVerifyTimedOutOrUnsupported();
                return;
            }
            if (place == LiveCaretPlace.Elsewhere)
            {
                _liveTextStillHere = UiaPasswordCheck.EditorIdentityMatches(_liveTarget.EditorRuntimeId, tail.ElementRuntimeId)
                    && LiveSeal.SharesText(LiveSeal.PlainChars(LiveSeal.TrimBox(tail.TailText + tail.TextAfter)), KnownLiveText());
                KeepPausedForCaret(typedText.Length > 0);
                ReturnLiveCaret(focus, tail, candidateGen);
                return;
            }

            // Nothing about the take changes until this last look has passed as well.
            LiveTypingTarget candidateTarget = rebindFocus ? LiveTargetWithFocus(currentFocus, tail.ElementRuntimeId) : _liveTarget;
            IntPtr focusNow;
            if (CurrentForeignGeneration() != candidateGen || UnicodeTextInjector.IsModifierHeld()
                || UnicodeTextInjector.IsMouseButtonHeld() || !IsLiveTargetInFront(candidateTarget, out focusNow)) return;

            if (place == LiveCaretPlace.AfterLostWords)
            {
                if (!DropLostWords(tail))
                {
                    gate.OnVerifyDifferentEditorOrSelection(PauseClockMs()); // look again soon
                    return;
                }
                typedText = _liveTypedBuilder.ToString();
                verifiedChars = tail.TailText.Length;
            }
            if (place == LiveCaretPlace.AfterEditedText && !SealLiveTake(tail.TailText, IsOnUnreportedLine(tail)))
            {
                NoteCaretProblem("WordsNotFound");
                KeepPausedForCaret(true);
                return;
            }
            // An empty paragraph is reported behind the caret only until its first letter.
            if (tail.TextAfter != null && !(_liveOnNewLine && _liveTypedBuilder.Length == 0)) _liveTextAfterCaret = IsEmptyBox(tail) ? "" : tail.TextAfter; // a label goes with the first letter
            if (_liveEditKeyAtMs > 0 || _liveCaretMoves > 0)
            {
                _liveWentOnAtMs = PauseClockMs();
                _liveTypedWhenWentOn = _liveCaretMoves > 0 ? -1 : _liveTypedBuilder.Length;
            }
            ForgetInputInTarget();
            _liveWordsSeen |= typedText.Length >= 12;
            NoteLiveTypedRaw();
            _liveTarget = candidateTarget;
            // The caret was never read at take start (the user left at once): this read takes its place.
            if (typedText.Length == 0 && String.IsNullOrEmpty(_takeTextBeforeCaret) && !String.IsNullOrEmpty(tail.TailText))
                _takeTextBeforeCaret = tail.TailText;
            // The caret check covers all input up to candidateGen, also events the hook had to drop.
            // Events still queued are classified as usual: an edit in the target ends live typing.
            _liveLastClassifiedForeignGeneration = Math.Max(_liveLastClassifiedForeignGeneration, candidateGen);
            gate.CompleteResume(candidateGen);
            _liveCaretUnverified = false;
            NoteLiveTypingResumed(place);
            BeginLiveCatchUpFlush(candidateGen, verifiedChars);
        }

        // Now and then a long box takes half a second to answer. While speaking the next check tries again;
        // at the end of the take there is no next check, so it waits (patient).
        private UiaTextTailResult ReadLiveTail(IntPtr focus, int tailChars, bool withTextAfter, bool patient)
        {
            if (!patient) return ReadTailOrLater(focus, tailChars, 60, withTextAfter);
            UiaTextTailResult tail = UiaPasswordCheck.TryReadTailBeforeCaret(_liveTarget.WindowHandle, focus, tailChars, 60, false, withTextAfter);
            return tail.TimedOut
                ? UiaPasswordCheck.TryReadTailBeforeCaret(_liveTarget.WindowHandle, focus, tailChars, PatientReadMs, false, withTextAfter) : tail;
        }

        private const int PatientReadMs = 600;

        private enum LiveCaretPlace { Unknown, Elsewhere, AfterTypedText, AfterEditedText, AfterLostWords }

        private void ForgetInputInTarget()
        {
            _liveTargetEdited = _liveTargetLeft = _liveTargetAway = _liveSentByEnter = _liveEnterLast = _liveEnterPressed = false;
            _liveTargetClicks = _liveCaretMoves = _liveCaretExcused = 0;
            _liveShownChars = -1;
            _liveEditKeyAtMs = _liveWordsAtEdit = 0;
            _liveSpokeWhileEditing = false;
        }

        // goesBack: a click or key that leads back into the text or changes it, unlike Enter or Ctrl+C.
        private void NoteInputInTarget(bool goesBack)
        {
            _liveCaretUnverified = true;
            _liveEnterLast = false;
            long gap = PauseClockMs() - _liveTargetInputAtMs;
            _liveEditGapMs = _liveEditGapMs < 0 || gap > LiveEditDisturbedMs ? 0 : Math.Max(_liveEditGapMs, gap);
            _liveTargetInputAtMs = PauseClockMs();
            _liveWordsAtRest = LiveWordCount();
            _liveCaretMoves = _liveCaretExcused = 0;
            // Who was speaking on already when this came, is editing while speaking: that takes a new pause.
            if (LiveWordCount() > _liveWordsAtPause) _livePauseSeen = false;
            if (_liveWordsAtEdit == 0) _liveWordsAtEdit = _liveWordsHeard;
            else if (_liveWordsHeard > _liveWordsAtEdit) _liveSpokeWhileEditing = true;
            if (!goesBack || _liveEditDisturbed || _liveWentOnAtMs == 0 || _liveTargetInputAtMs - _liveWentOnAtMs >= LiveRegretMs
                || _liveTypedBuilder.Length == _liveTypedWhenWentOn) return;
            _liveEditDisturbed = true;
            _log.Info("Live typing waits longer after edits for the rest of this take and leaves the caret alone (reason=InputAfterResume).");
        }

        private const int SpeechPauseMs = 1200, LiveRegretMs = 3000;

        // Notices that the user has stopped speaking: the recognizer looked at 1.2 s of audio after the last
        // new word and found no other one. Measured in audio and not in time, as a slow or busy PC brings no
        // words for a while either. heardMs: how much audio it has looked at.
        private void NoteLiveWords(long heardMs)
        {
            int words = LiveWordCount();
            if (heardMs <= 0) heardMs = LiveAudioMs();
            if (!PauseGate.IsPaused || !LiveTargetAtRest()) _liveWordsAtRest = words;
            if (words > _liveWordsHeard)
            {
                _liveWordsHeard = words;
                _liveLastWordHeardMs = heardMs;
            }
            // While paused, words said since an earlier pause still count.
            else if (heardMs - _liveLastWordHeardMs >= SpeechPauseMs && !(PauseGate.IsPaused && _livePauseSeen && words > _liveWordsAtPause))
            {
                _livePauseSeen = true;
                _livePauseHeardMs = heardMs;
                _liveWordsAtPause = _liveWordsHeard; // not words: a last word may drop out in the silence and come back
            }
        }

        private long LiveAudioMs()
        {
            int samples = _takeAudio == null ? 0 : _takeAudio.SampleCount;
            return samples > 0 ? samples * 1000L / TranscribeRequest.SampleRate : PauseClockMs();
        }

        // After a pause, two new words or a settled one that were spoken after the last key or click.
        private bool LiveUserSpeaksAgain()
        {
            int before = _liveWordsAtPause;
            return _livePauseSeen && (LiveWordCount() >= before + 2 || LiveSeal.Words(_liveLastRawCommitted ?? "").Length > before);
        }

        // Who speaks while editing may need two seconds for the next letter, and a pause in that speech says
        // nothing about the edit: longer quiet is needed then before anything is typed behind it.
        private bool LiveEditGoesOn()
        {
            int wait = _liveEditDisturbed ? LiveEditDisturbedMs : _liveSpokeWhileEditing || !_livePauseSeen ? LiveEditWhileSpeakingMs : 0;
            return _liveEditKeyAtMs > 0 && PauseClockMs() - _liveEditKeyAtMs < LiveEditWaitMs(wait);
        }

        // The next letter of a slow typist may take as long as the slowest one so far, and half as long again.
        private long LiveEditWaitMs(int atLeast)
        {
            return Math.Min(LiveEditDisturbedMs, Math.Max(atLeast, _liveEditGapMs * 3 / 2));
        }

        private const int LiveEditWhileSpeakingMs = 2500, LiveEditDisturbedMs = 4000;

        private bool LiveTargetAtRest()
        {
            return PauseClockMs() - _liveTargetInputAtMs >= LivePauseResumeGate.EditSettleMs;
        }

        private int LiveWordCount()
        {
            return LiveSeal.Words(LiveSpeculativePatcher.JoinParts(_liveLastRawCommitted, _liveLastRawTentative)).Length;
        }

        private const int MaxCaretMoves = 2, MaxCaretExcused = 4;
        // Longer than the pause between the letters of a slow typist. It costs little, as the two words it needs
        // take about as long to be spoken and recognized.
        private const int LiveCaretReturnRestMs = 1200, LiveCaretReturnAtEndRestMs = 1500;

        // The caret stands elsewhere in the same box and the user speaks again: back to the end of the
        // dictation with it, also after a click without an edit. Edits always win, so never while speech just
        // goes on. Nothing is typed here: the next checks resume when they find the caret in its place.
        private void ReturnLiveCaret(IntPtr focus, UiaTextTailResult tail, long generation)
        {
            if (_stopping || _liveCaretMoves > MaxCaretMoves || _liveEditDisturbed || !_liveHasLatestUpdate || !LiveUserSpeaksAgain()
                || !MayReturnLiveCaret(tail, LiveEditWaitMs(_liveSpokeWhileEditing ? LiveEditWhileSpeakingMs : LiveCaretReturnRestMs))) return;
            if (++_liveCaretMoves > MaxCaretMoves)
            {
                _log.Info("Live typing stays paused: the caret did not go back (tries=" + MaxCaretMoves + ").");
                return;
            }
            _liveCaretMoving = true;
            int takeId = _takeId;
            Func<CaretMove> move = PrepareCaretMove(focus, generation);
            ThreadPool.QueueUserWorkItem(delegate
            {
                CaretMove result = move();
                Post(delegate
                {
                    if (takeId != _takeId) return;
                    _liveCaretMoving = false;
                    if (_liveTarget != null && !_stopping && PauseGate.IsPaused && IsLiveTypingUsable()) FinishCaretMove(result, generation);
                });
            });
        }

        // Stopping the take says that the user is finished (the 15 minute limit does not), so the caret goes back once for the words still
        // missing, unless the user had gone on editing after an earlier return. Any doubt leaves it, and the
        // words are offered for pasting.
        private LiveCaretPlace ReturnLiveCaretAtEnd(string raw, ref UiaTextTailResult tail)
        {
            long generation = CurrentForeignGeneration();
            if (_liveTypingDiverged || _liveEditDisturbed || _queuedByCap || generation > Math.Max(_liveLastClassifiedForeignGeneration, _liveTakeStartForeignGeneration)
                || !MayReturnLiveCaret(tail, LiveCaretReturnAtEndRestMs) || !HasUntypedWords(raw)) return LiveCaretPlace.Elsewhere;
            // The stop shortcut may still be held.
            for (int i = 0; i < 40 && UnicodeTextInjector.IsModifierHeld(); i++) Thread.Sleep(25);
            _liveCaretMoves = 1;
            if (!FinishCaretMove(PrepareCaretMove(_liveTarget.FocusHandle, generation)(), generation)) return LiveCaretPlace.Elsewhere;
            LiveCaretPlace place = LiveCaretPlace.Elsewhere;
            for (int i = 0; i < 4 && place == LiveCaretPlace.Elsewhere; i++)
            {
                int ignored;
                if (i > 0) Thread.Sleep(30); // the editor shows the move a moment later
                place = LocateLiveCaret(_liveTarget.FocusHandle, true, out tail, out ignored);
            }
            if (CurrentForeignGeneration() == generation) return place;
            _liveTargetEdited = true; // a key or click came meanwhile, and it may have been an edit
            return LiveCaretPlace.Elsewhere;
        }

        private bool HasUntypedWords(string raw)
        {
            string typed = _liveTypedBuilder.ToString().Trim(), sealedRaw = _liveSealedRaw ?? "";
            if (String.IsNullOrWhiteSpace(raw)) return false;
            if (typed.Length > 0) sealedRaw = ExtendSealed(raw, typed);
            int end = sealedRaw == null ? -1 : typed.Length > 0 ? sealedRaw.Length : LiveSeal.FindEnd(sealedRaw, raw);
            for (int i = end; i >= 0 && i < raw.Length; i++)
                if (Char.IsLetterOrDigit(raw[i])) return true;
            return false;
        }

        // The same box with nothing selected, a caret that is not in its place, and no key or click for a while.
        private bool MayReturnLiveCaret(UiaTextTailResult tail, long restMs)
        {
            return CanResumeAfterEdit && PauseClockMs() - _liveTargetInputAtMs >= restMs && tail.Supported && !tail.HasSelection && tail.TextAfter != null && !FollowsSameText(tail)
                && UiaPasswordCheck.EditorIdentityMatches(_liveTarget.EditorRuntimeId, tail.ElementRuntimeId);
        }

        // The move itself, to be run on any thread.
        private Func<CaretMove> PrepareCaretMove(IntPtr focus, long generation)
        {
            int takeId = _takeId;
            bool stopping = _stopping;
            IntPtr window = _liveTarget.WindowHandle;
            string editor = _liveTarget.EditorRuntimeId, after = _liveTextAfterCaret, expected = LiveSeal.PlainChars(LiveSeal.TrimBoxEnd(after));
            string known = KnownLiveText();
            int least = _liveWordsSeen ? 1 : 12;
            return delegate
            {
                try
                {
                    return UiaPasswordCheck.TryMoveCaret(window, focus, editor, after,
                        delegate(string textBefore, string textAfter)
                        {
                            string before = LiveSeal.PlainChars(LiveSeal.TrimBox(textBefore));
                            return before.Length >= least && LiveSeal.SharesText(before, known)
                                && textAfter != null && String.Equals(LiveSeal.PlainChars(LiveSeal.TrimBoxEnd(textAfter)), expected, StringComparison.Ordinal);
                        },
                        delegate { return takeId == _takeId && stopping == _stopping && MayMoveLiveCaret(window, generation); });
                }
                catch (Exception) { return CaretMove.Unreadable; }
            };
        }

        // Asked right before the caret moves, also on the reader's thread.
        private bool MayMoveLiveCaret(IntPtr window, long generation)
        {
            return !_disposed && CurrentForeignGeneration() == generation && QueryLiveForeground() == window
                && !UnicodeTextInjector.IsModifierHeld() && !UnicodeTextInjector.IsMouseButtonHeld();
        }

        private bool FinishCaretMove(CaretMove result, long generation)
        {
            if (result == CaretMove.AtBoxEnd)
            {
                string reason;
                bool mayMove = CheckLiveTarget(_liveTarget, true, false, out reason) == LiveSendResult.Sent && MayMoveLiveCaret(_liveTarget.WindowHandle, generation);
                result = !mayMove ? CaretMove.Interrupted : AutoPaste.SendCtrlEnd(out reason) ? CaretMove.CtrlEnd : CaretMove.Unreadable;
            }
            _log.Info("Live typing caret return (result=" + result + ", try=" + _liveCaretMoves + (_stopping ? ", at the end" : "") + ").");
            // A slow box or a held key was no try, but a hung app is not asked for ever.
            if ((result == CaretMove.Timeout || result == CaretMove.Interrupted) && _liveCaretMoves > 0 && ++_liveCaretExcused <= MaxCaretExcused) _liveCaretMoves--;
            if (result != CaretMove.Selected && result != CaretMove.CtrlEnd) return false;
            _liveWentOnAtMs = PauseClockMs();
            _liveTypedWhenWentOn = -1;
            return true;
        }

        // Words sent in the moment before Alt+Tab may never reach the box. Then exactly the last part of the
        // typed text is missing: how many characters are there, or -1. Never after a key, or after more than
        // the one click that brought the target back, as the user may have deleted them; and never when the
        // shown text could be more than one place in the typed text.
        private int ShownTypedChars(UiaTextTailResult tail)
        {
            if (!tail.Supported || tail.HasSelection || _liveTargetEdited || _liveTypingDiverged || _liveTargetClicks > (_liveTargetAway ? 1 : 0)
                || _liveTextAfterCaret == null || !FollowsSameText(tail)) return -1;
            return LiveSeal.ShownChars(_takeTextBeforeCaret ?? "", _liveTypedBuilder.ToString(), tail.TailText);
        }

        // The record becomes what is really there, and the usual catch-up types the rest. False while the words
        // may still be on their way: two reads some time apart must show the same.
        private bool DropLostWords(UiaTextTailResult tail, bool waited = false)
        {
            // Input that is not classified yet may be an edit.
            int shown = CurrentForeignGeneration() > Math.Max(_liveLastClassifiedForeignGeneration, _liveTakeStartForeignGeneration) ? -1 : ShownTypedChars(tail);
            long now = PauseClockMs();
            bool settled = shown == _liveShownChars && (waited || now - _liveShownAtMs >= LostWordsMs);
            if (shown != _liveShownChars) _liveShownAtMs = now;
            _liveShownChars = shown;
            if (shown < 0 || !settled) return false;
            string typed = _liveTypedBuilder.ToString(), lost = typed.Substring(shown);
            _log.Info("Live typing: the last " + lost.Length + " of " + typed.Length + " characters never arrived.");
            _liveTypedBuilder.Length = shown;
            _liveShownChars = -1;
            if (_livePatcher != null) _livePatcher.Truncate(shown);
            if (!_liveUseSpeculative)
            {
                // The queue goes on inside the word where the box ends.
                if (_liveTypeWord != null) lost += _liveTypeWord.Substring(_liveTypeOffset);
                string[] waiting = _liveTypeQueue.ToArray();
                _liveTypeQueue.Clear();
                _liveTypeQueue.Enqueue(lost);
                for (int i = _liveTypeWord != null ? 1 : 0; i < waiting.Length; i++) _liveTypeQueue.Enqueue(waiting[i]);
                _liveTypeWord = lost;
                _liveTypeOffset = 0;
            }
            return true;
        }

        private const int LostWordsMs = 300;

        // One read of the box: is the caret where live typing left it, or at the end of a dictation that
        // the user has edited? Changes nothing. Another pane, tab or a selection is Elsewhere: the user
        // may still come back to the text.
        private LiveCaretPlace LocateLiveCaret(IntPtr focus, bool patient, out UiaTextTailResult tail, out int verifiedChars)
        {
            verifiedChars = -1;
            string typedText = _liveTypedBuilder.ToString();
            bool wide = LiveCaretMayHaveMoved || _liveTargetLeft;
            int tailChars = wide ? UiaPasswordCheck.MaxTailChars : typedText.Length > 0 ? TailProbeChars(typedText) : 64;
            tail = ReadLiveTail(focus, tailChars, wide || typedText.Length == 0, patient);
            if (tail.IsPassword || tail.TimedOut || !tail.Supported || !tail.IdentityVerified
                || (!String.IsNullOrEmpty(_liveTarget.EditorRuntimeId) && String.IsNullOrEmpty(tail.ElementRuntimeId)))
                return LiveCaretPlace.Unknown;
            if (!UiaPasswordCheck.EditorIdentityMatches(_liveTarget.EditorRuntimeId, tail.ElementRuntimeId) || tail.HasSelection)
                return LiveCaretPlace.Elsewhere;
            LiveCaretPlace otherwise = IsCaretAfterEditedText(tail) ? LiveCaretPlace.AfterEditedText : LiveCaretPlace.Elsewhere;
            if (LiveCaretMayHaveMoved && !FollowsSameText(tail)) return otherwise;
            if (typedText.Length > 0 && ShownTypedChars(tail) > 0) return LiveCaretPlace.AfterLostWords;
            if (typedText.Length == 0)
                return !_liveTargetEdited && !MayBeOtherConversation() && CaretStillAtTakeStart(tail.TailText) ? LiveCaretPlace.AfterTypedText : otherwise;
            bool tailVerified;
            bool tailDiverged;
            VerifyLiveTail(typedText, tail, _liveTarget.EditorRuntimeId, out tailVerified, out tailDiverged, out verifiedChars);
            // After keys, a word or two could just as well stand elsewhere in the text.
            if (tailVerified && (!_liveTargetEdited || typedText.Length >= 16 || otherwise == LiveCaretPlace.AfterEditedText))
                return IsOnUnreportedLine(tail) ? LiveCaretPlace.AfterEditedText : LiveCaretPlace.AfterTypedText;
            verifiedChars = -1;
            return otherwise;
        }

        // An empty paragraph (ProseMirror) reads as if the caret were still at the end of the line above. Only the
        // line break that Enter has put behind it shows that it is not.
        private bool IsOnUnreportedLine(UiaTextTailResult tail)
        {
            string after = tail.TextAfter, known = _liveTextAfterCaret;
            if (!_liveEnterLast || after == null || known == null || after == known) return false;
            int lineBreak = after.StartsWith("\r\n", StringComparison.Ordinal) ? 2 : after.StartsWith("\n", StringComparison.Ordinal) ? 1 : 0;
            return lineBreak > 0 && known.StartsWith(after.Substring(lineBreak), StringComparison.Ordinal);
        }

        // A key or a click in the target since the caret was last confirmed.
        private bool LiveCaretMayHaveMoved { get { return _liveTargetEdited || _liveCaretUnverified; } }

        // The same words can stand in a box twice, so once the user was in it the text after the caret
        // must be the same as well. True for a box that never told it.
        private bool FollowsSameText(UiaTextTailResult tail)
        {
            if (_liveTextAfterCaret == null) return true;
            if (tail.TextAfter == null) return false;
            string after = LiveSeal.PlainChars(LiveSeal.TrimBoxEnd(tail.TextAfter)), expected = LiveSeal.PlainChars(LiveSeal.TrimBoxEnd(_liveTextAfterCaret));
            if (String.Equals(after, expected, StringComparison.Ordinal)) return true;
            // Some editors report their placeholder as text, and it is gone after the first word: then
            // nothing of it may be left in the whole document. Once a read has shown the typed words, what it
            // showed after them is real text, and the caret at the end of the box may be behind a rest of it.
            string shown = LiveSeal.PlainChars(tail.TailText);
            if (!_liveWordsSeen && after.Length == 0 && shown.Length < UiaPasswordCheck.MaxTailChars
                && shown.IndexOf(expected.Trim(), StringComparison.Ordinal) < 0) return true;
            // In the middle of a word the user's own letters have completed the typed text by chance.
            return !(after.Length > 0 && Char.IsLetterOrDigit(after[0]) && shown.Length > 0 && Char.IsLetterOrDigit(shown[shown.Length - 1]))
                && StandsRightAfterTypedText(shown);
        }

        // Everything up to the caret is as live typing left it, so the user has changed what follows and gone
        // back. The whole beginning of the box must be the same, as the same words can stand there twice.
        private bool StandsRightAfterTypedText(string shown)
        {
            string typed = _liveTypedBuilder.Length > 0 ? LiveSeal.PlainChars((_takeTextBeforeCaret ?? "") + _liveTypedBuilder) : _liveBoxUpToTyped;
            return !String.IsNullOrEmpty(typed) && (shown.Length < UiaPasswordCheck.MaxTailChars ? shown == typed : typed.EndsWith(shown, StringComparison.Ordinal));
        }

        // The end of the dictation is recognized by the text after it, which an edit inside the
        // dictation leaves alone, and the rest must still show that it is the same text. A click counts
        // like a key: cutting, deleting and dragging need no key.
        private bool IsCaretAfterEditedText(UiaTextTailResult tail)
        {
            if (!LiveCaretMayHaveMoved || tail.TextAfter == null || _liveTextAfterCaret == null) return false;
            string before = LiveSeal.PlainChars(LiveSeal.TrimBox(tail.TailText));
            // No read has shown the typed words yet, so this one has to.
            if (!_liveWordsSeen && (before.Length < 12 || !LiveSeal.SharesText(before, LiveSeal.PlainChars(_liveTypedBuilder.ToString())))) return false;
            // An emptied box (a message was sent) looks like any other empty box, so it counts only when
            // the user did nothing but type in it, or Enter had emptied it before they went elsewhere and came back.
            string known = KnownLiveText();
            bool sameBox = !_liveTargetLeft || ((_liveSentByEnter || (LiveTakeSealed && known.Length == 0)) && AllSaidBeforeIsTyped());
            if (IsEmptyBox(tail)) return sameBox;
            if (!FollowsSameText(tail)) return false;
            return before.Length == 0 || known.Length == 0 ? sameBox : LiveSeal.SharesText(before, known);
        }

        // The user left the empty box and came back, perhaps to another conversation, and the end of the message that
        // was sent before may still be missing.
        private bool MayBeOtherConversation()
        {
            return LiveTakeSealed && _liveTargetLeft && KnownLiveText().Length == 0 && !AllSaidBeforeIsTyped();
        }

        // The recognizer has listened beyond the last edit or Enter and found silence there, and every word until then
        // is on screen: what it brings now was said later.
        private bool AllSaidBeforeIsTyped()
        {
            string typed = _liveTypedBuilder.ToString().Trim();
            string raw = typed.Length > 0 ? ExtendSealed(_liveTypedRaw ?? "", typed) : _liveSealedRaw ?? "";
            return _livePauseSeen && _livePauseHeardMs >= _liveEditAudioMs && raw != null && LiveSeal.Words(raw).Length >= _liveWordsAtPause;
        }

        private string KnownLiveText()
        {
            return LiveSeal.PlainChars(LiveSeal.TrimBox((_takeTextBeforeCaret ?? "") + _liveTypedBuilder));
        }

        // Nothing before the caret, and after it at most one character (the label's first letter), or
        // what the box showed there when it was empty at take start.
        private bool IsEmptyBox(UiaTextTailResult tail)
        {
            return LiveSeal.TrimBox(tail.TailText).Length == 0 && tail.TextAfter != null && (LiveSeal.TrimBox(tail.TextAfter).Length <= 1
                || (_liveEmptyTextAfter != null && String.Equals(tail.TextAfter, _liveEmptyTextAfter, StringComparison.Ordinal)));
        }

        private bool LiveTakeSealed { get { return !String.IsNullOrEmpty(_liveSealedRaw); } }

        private void NoteLiveTypedRaw()
        {
            _liveTypedRaw = LiveSpeculativePatcher.JoinParts(_liveLastRawCommitted, _liveLastRawTentative);
        }

        private bool CutSealedText(ref string committed, ref string tentative)
        {
            if (!LiveTakeSealed) return true;
            string raw = LiveSpeculativePatcher.JoinParts(committed, tentative);
            int end = LiveSeal.FindEnd(_liveSealedRaw, raw);
            if (end < 0) return false;
            NoteLiveCut(raw, end);
            if (end < committed.Length) committed = committed.Substring(end).TrimStart();
            else
            {
                committed = "";
                tentative = raw.Substring(end).TrimStart();
            }
            return true;
        }

        private void NoteLiveCut(string raw, int end)
        {
            int start = Math.Max(0, end - 300); // more than the clean-up looks back
            _liveBeforeCut = raw.Substring(start, end - start);
        }

        private bool LiveCutInSentence { get { return LiveTakeSealed && LiveSeal.IsInSentence(_liveBeforeCut, _liveBeforeCut.Length); } }

        // The stop that was held back when the user edited. It is typed before the first word after the edit, when the
        // box still ends with the dictated sentence and the clean-up keeps the stop there. In doubt there is none.
        private string HeldStop(string before, string text)
        {
            if (!LiveTakeSealed || _liveStopBelongsTo == null || LiveCutInSentence) return "";
            string bare = before.TrimEnd('"', '\'', '\u201D', '\u2019', ')', ']', '}'), first = text.TrimStart('"', '\'', '\u201C', '\u2018', '(', '$', '\u00A3', '\u20AC');
            if (bare.Length == 0 || !Char.IsLetterOrDigit(bare[bare.Length - 1]) || first.Length == 0 || !Char.IsLetterOrDigit(first[0])
                || !LiveSeal.EndsAlike(before, _liveStopBelongsTo)) return "";
            string word = text.Split((char[])null, 2)[0].TrimEnd(StopChars), said = _liveBeforeCut.TrimEnd(' ', '"', '\u201D');
            string box = before.Substring(Math.Max(0, before.Length - 300)) + said.Substring(said.TrimEnd(StopChars).Length);
            string clean = ApplyLiveSafeText(box + " " + word);
            if (!clean.EndsWith(word, StringComparison.OrdinalIgnoreCase)) return "";
            clean = clean.Substring(0, clean.Length - word.Length).TrimEnd();
            string kept = clean.TrimEnd(StopChars);
            // A word said again after the pause is gone, and the stop before it is another one.
            return LiveSeal.EndsAlike(kept, before) ? clean.Substring(kept.Length) : "";
        }

        // Enter has only broken the text up further above, so it was not sent: every word is as the last look and
        // live typing left it, but not the blanks. The same text unchanged may be about to go.
        private bool HasOnlyNewLineBreaks(string box)
        {
            string known = LiveSeal.PlainChars((_takeTextBeforeCaret ?? "") + _liveTypedBuilder), shown = LiveSeal.PlainChars(box);
            if (Char.IsWhiteSpace(shown[shown.Length - 1]) || known.EndsWith(shown, StringComparison.Ordinal)) return false;
            known = String.Concat(LiveSeal.Words(known));
            string words = String.Concat(LiveSeal.Words(shown));
            return shown.Length < UiaPasswordCheck.MaxTailChars ? words == known : known.EndsWith(words, StringComparison.Ordinal);
        }

        private static readonly char[] StopChars = { '.', ',', '!', '?', ';', ':', '\u2026' };

        // ". Then" begins with a lone stop, ".NET" does not.
        private static string LeadingStop(string text)
        {
            int end = 0;
            while (end < text.Length && Array.IndexOf(StopChars, text[end]) >= 0) end++;
            return end < text.Length && text[end] == ' ' ? text.Substring(0, end) : "";
        }

        private static string WithoutLeadingStop(string text)
        {
            return text == null ? null : text.Substring(LeadingStop(text).Length);
        }

        // What was said after an edit is copied without the stop before it: that belongs behind the user's own text.
        private string ForClipboard(string text)
        {
            string bare = WithoutLeadingStop(text);
            return bare == _editedTakeRest ? bare : text;
        }

        private string ExtendSealed(string raw, string typed)
        {
            return LiveSeal.Extend(_liveSealedRaw ?? "", raw, WithoutLeadingStop(typed).TrimStart(),
                delegate(string text) { return ApplyLiveSafeText(_textPipeline != null ? _textPipeline.ApplyCorrections(text) : text); });
        }

        // What was said and typed so far belongs to the user now. What comes next is typed like a new
        // take at the caret, so no later patch can reach into the user's edit. False, with nothing
        // changed, when the typed words cannot be found in the transcript.
        private bool SealLiveTake(string textBeforeCaret, bool onNewLine)
        {
            if (_liveTypedBuilder.Length > 0)
            {
                string end = ExtendSealed(_liveTypedRaw ?? "", _liveTypedBuilder.ToString().Trim());
                if (end == null) return false;
                _liveSealedRaw = end;
                _liveBoxUpToTyped = LiveSeal.PlainChars((_takeTextBeforeCaret ?? "") + _liveTypedBuilder);
                _liveStopBelongsTo = _liveBoxUpToTyped;
            }
            if (LiveSeal.TrimBox(textBeforeCaret).Length == 0 || (_liveEnterPressed && (onNewLine || !HasOnlyNewLineBreaks(textBeforeCaret)))) _liveStopBelongsTo = null;
            ClearLiveTypingQueues();
            _liveTypedBuilder.Length = 0;
            _liveQueuedCommittedText = "";
            if (_livePatcher != null) _livePatcher = new LiveSpeculativePatcher();
            _takeTextBeforeCaret = LiveSeal.TrimBox(textBeforeCaret).Length == 0 ? "" : textBeforeCaret;
            _liveOnNewLine = onNewLine;
            bool ignored;
            UpdateLiveSnapshot(true, out ignored);
            return true;
        }

        // At the end of a take the user edited: rest is what was said after the edit, or null when that
        // cannot be told. False when there was no edit, and the normal delivery goes on unchanged.
        private bool TryCutEditedTake(int id, string raw, out string rest)
        {
            rest = raw;
            _liveFinalRaw = raw;
            if (id != _livePreviewTakeId || !(LiveTakeSealed || (LiveCaretMayHaveMoved && HasLiveTypedText()))) return false;
            _liveCaretProblem = "NotChecked";
            if (LiveCaretMayHaveMoved)
            {
                string reason;
                UiaTextTailResult tail = new UiaTextTailResult();
                int ignored;
                LiveSendResult check = _liveMenuOpen ? LiveSendResult.FocusLost : CheckLiveTarget(_liveTarget, false, false, out reason);
                LiveCaretPlace place = check != LiveSendResult.Sent ? LiveCaretPlace.Elsewhere
                    : LocateLiveCaret(_liveTarget.FocusHandle, true, out tail, out ignored);
                if (place == LiveCaretPlace.Elsewhere && check == LiveSendResult.Sent) place = ReturnLiveCaretAtEnd(raw, ref tail);
                _liveCaretProblem = check != LiveSendResult.Sent ? check.ToString()
                    : place == LiveCaretPlace.Unknown || place == LiveCaretPlace.Elsewhere ? CaretProblem(tail, _liveTarget.EditorRuntimeId) : null;
                if (place == LiveCaretPlace.AfterTypedText && !LiveTakeSealed) return false;
                bool atEnd = place == LiveCaretPlace.AfterEditedText;
                if (!_liveTargetEdited && !atEnd && !LiveTakeSealed) return false; // only clicked
                // With nothing typed since the edit there is no text to find the place by later.
                bool noPlace = _liveTargetEdited || _liveMenuOpen || (_liveTypedBuilder.Length == 0 && (check == LiveSendResult.Sent ? place == LiveCaretPlace.Elsewhere : MayBeOtherConversation()));
                if (atEnd || (noPlace && place != LiveCaretPlace.AfterTypedText))
                {
                    bool found = SealLiveTake(atEnd ? tail.TailText : null, atEnd && IsOnUnreportedLine(tail));
                    _liveTypingDiverged = !atEnd; // the new words are only offered
                    if (!found)
                    {
                        rest = null;
                        return true;
                    }
                }
            }
            if (String.IsNullOrWhiteSpace(raw)) rest = "";
            else
            {
                int end = LiveSeal.FindEnd(_liveSealedRaw, raw);
                if (end > 0 && LiveSeal.HasHole(_liveSealedRaw, raw, end)) end = -1;
                rest = end < 0 ? null : raw.Substring(end).Trim();
                if (end >= 0) NoteLiveCut(raw, end);
            }
            return true;
        }

        private LiveTypingTarget LiveTargetWithFocus(IntPtr focus, string editorRuntimeId)
        {
            return new LiveTypingTarget(_liveTarget.WindowHandle, focus, _liveTarget.Decision, _liveTarget.ProcessName, _liveTarget.ClassName,
                !String.IsNullOrEmpty(_liveTarget.EditorRuntimeId) ? _liveTarget.EditorRuntimeId : editorRuntimeId);
        }

        // Enough text before the caret to recognize what was typed live.
        private static int TailProbeChars(string typedText)
        {
            return Math.Min(Math.Max(typedText.Length + 16, 32), 160);
        }

        // Nothing typed yet: the caret must still follow the text it followed when the take began.
        private bool CaretStillAtTakeStart(string tailText)
        {
            string before = _takeTextBeforeCaret;
            if (String.IsNullOrEmpty(before)) return !LiveTakeSealed || LiveSeal.TrimBox(tailText).Length == 0;
            int compare = Math.Min(before.Length, 16);
            return (tailText ?? "").EndsWith(before.Substring(before.Length - compare), StringComparison.Ordinal);
        }

        // Types everything that was recognized while the target was away, in large runs.
        private void BeginLiveCatchUpFlush(long pinnedGeneration, int verifiedChars)
        {
            StopLiveCatchUpTimer();
            _liveCatchUpPinnedGeneration = pinnedGeneration;
            _liveCatchUpVerifiedChars = verifiedChars;
            if (_liveUseSpeculative && _livePatcher != null)
            {
                if (!_liveHasLatestUpdate) return;
                _liveCatchUpFlushing = true;
                RunLiveCatchUpStep();
                return;
            }

            _liveCatchUpFlushing = true;
            int typedBefore = _liveTypedBuilder.Length;
            if (_liveHasLatestUpdate && !String.IsNullOrWhiteSpace(_liveLastStableCommitted)) QueueStableCommitted();
            if (PauseGate.IsPaused || !IsLiveTypingActive() || _liveTypeQueue.Count == 0)
            {
                StopLiveCatchUpTimer();
                return;
            }
            EnsureLiveTypeTimer();
            if (_liveTypedBuilder.Length == typedBefore) SendNextLiveTypeRun(GetLiveSender());
        }

        // Words that piled up go out as a few long runs instead of one per timer tick.
        private void CoalesceLiveTypeQueue()
        {
            if (_liveTypeQueue.Count < 2) return;
            string[] words = _liveTypeQueue.ToArray();
            _liveTypeQueue.Clear();
            StringBuilder run = new StringBuilder();
            for (int i = 0; i < words.Length; i++)
            {
                bool space = run.Length > 0 && !UnicodeTextInjector.AttachesLeftForTyping(words[i][0]);
                // One char is reserved for the space the sender puts before the run.
                if (run.Length > 0 && run.Length + (space ? 1 : 0) + words[i].Length >= LiveTypingPace.CatchUpRunChars)
                {
                    _liveTypeQueue.Enqueue(run.ToString());
                    run.Length = 0;
                    space = false;
                }
                if (space) run.Append(' ');
                run.Append(words[i]);
            }
            _liveTypeQueue.Enqueue(run.ToString());
        }

        private void ScheduleLiveCatchUpStep(int delayMs)
        {
            if (_liveCatchUpTimer == null)
            {
                _liveCatchUpTimer = new System.Windows.Forms.Timer();
                _liveCatchUpTimer.Tick += OnLiveCatchUpTick;
            }
            if (_liveCatchUpTimer.Interval != delayMs) _liveCatchUpTimer.Interval = delayMs;
            if (!_liveCatchUpTimer.Enabled) _liveCatchUpTimer.Start();
        }

        private void OnLiveCatchUpTick(object sender, EventArgs e)
        {
            RunLiveCatchUpStep();
        }

        private static string FlattenForTyping(string text)
        {
            return (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        }

        // One chunk of a speculative catch-up, planned against the newest hypothesis.
        private void RunLiveCatchUpStep()
        {
            if (_disposed || _takeId == 0 || !_takeLocal || _stopping || _livePreviewTakeId != _takeId
                || _liveTarget == null || !_liveCatchUpFlushing || !IsLiveTypingActive())
            {
                StopLiveCatchUpTimer();
                return;
            }
            if (CurrentForeignGeneration() != _liveCatchUpPinnedGeneration)
            {
                StopLiveCatchUpTimer();
                PauseIfLiveTargetLeft(); // still in front: the queued classifier decides
                return;
            }

            string plannedCommitted = FlattenForTyping(_liveLastCleanCommitted);
            string plannedTentative = FlattenForTyping(_liveLastCleanTentative);
            HoldBackEnd(_liveCommandGuard, ref plannedCommitted, ref plannedTentative);
            plannedCommitted = plannedCommitted.TrimEnd();
            plannedTentative = plannedTentative.TrimStart();
            FormatLivePartsForCaret(ref plannedCommitted, ref plannedTentative);

            bool patchDiverged;
            bool hasMore;
            LivePatchPlan patch = _livePatcher.PlanUpdate(plannedCommitted, plannedTentative, _liveTargetTier, true,
                out patchDiverged, _liveCatchUpVerifiedChars, LiveTypingPace.CatchUpRunChars, out hasMore);
            if (patchDiverged)
            {
                // Too much was reworded to fix here. As in normal live typing the document is left
                // as it is: a later hypothesis may fit again, and the final pass aligns the words.
                // Marking divergence would strand the whole take on the clipboard instead.
                StopLiveCatchUpTimer();
                NoteLivePatchDeferred(patch.StopReason);
                return;
            }
            if (patch.IsNoOp)
            {
                StopLiveCatchUpTimer();
                return;
            }
            // A newer hypothesis reworded text typed a moment ago: verify the caret again before
            // removing anything. The editor may need a moment to show the last chunk.
            if (patch.Backspaces > 0 && _liveCatchUpVerifiedChars < 0
                && ReadVerifiedLiveTailChars() < patch.Backspaces)
            {
                if (++_liveCatchUpTailRetries > MaxCatchUpTailRetries) StopLiveCatchUpTimer();
                else ScheduleLiveCatchUpStep(CatchUpTailRetryMs);
                return;
            }

            bool partialInsert;
            string error;
            Stopwatch sendWatch = Stopwatch.StartNew();
            LiveSendResult result = SendLiveGuardedPinned(_liveTarget, patch.Backspaces, patch.InsertText, true,
                _liveCatchUpPinnedGeneration, out partialInsert, out error);
            _liveMaxSendMs = Math.Max(_liveMaxSendMs, sendWatch.Elapsed.TotalMilliseconds);
            if (result == LiveSendResult.Sent)
            {
                _liveEditGapMs = -1; // what the user changes from now on is another edit
                _liveModifierWaitWatch = null;
                _liveAnswerWaitSinceMs = 0;
                _livePatcher.RecordApplied(patch.Backspaces, patch.InsertText);
                _liveTypedBuilder.Length = 0;
                _liveTypedBuilder.Append(_livePatcher.TypedText);
                _liveCaretContextLocked = true;
                _liveCatchUpVerifiedChars = -1; // the verified tail has moved on
                _liveCatchUpTailRetries = 0;
                if (hasMore) ScheduleLiveCatchUpStep(LiveTypingPace.RunDelayMs);
                else StopLiveCatchUpTimer();
                return;
            }

            StopLiveCatchUpTimer();
            if (result == LiveSendResult.PasswordField) StopLiveTypingForPassword();
            else if (result == LiveSendResult.Aborted) PauseIfLiveTargetLeft(); // else the queued classifier decides
            else if (result == LiveSendResult.InputFailed)
            {
                if (!HandleLiveSendInterrupted(result, partialInsert)) StopLiveTypingAfterSend(result, partialInsert, patch.Backspaces, patch.InsertText, error);
            }
            else EnterLiveTypingPauseAway(); // focus, modifier key or a slow check: resume from here
        }

        // Chars before the caret that UIA confirms as text typed live, or -1.
        private int ReadVerifiedLiveTailChars()
        {
            string typedText = _liveTypedBuilder.ToString();
            UiaTextTailResult tail = ReadTailOrLater(_liveTarget.FocusHandle, TailProbeChars(typedText), 40, false);
            bool verified;
            bool diverged;
            int verifiedChars;
            VerifyLiveTail(typedText, tail, _liveTarget.EditorRuntimeId, out verified, out diverged, out verifiedChars);
            return verified ? verifiedChars : -1;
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

        // Where the final text may go, from what is known about the target, the caret and the user's
        // input. Reads only; nothing is sent here.
        private ReconcilePlan PlanLiveReconciliation(string typedText, string final)
        {
            // Paused away: input belongs to other windows, so it is no divergence. Only a target UIA
            // can read may still be reconciled in place, when the user is back already.
            bool pausedAway = PauseGate.IsPaused;
            bool focusLost = _liveTypingFocusLost || (pausedAway && !CanVerifyLiveCaret);
            bool targetValid = false, passwordCheckSlow = false;
            bool targetPassword = _liveTypingPasswordDetected;
            bool inputDiverged = _liveTypingDiverged || _liveMenuOpen;
            if (!LiveTakeSealed || typedText.Length > 0) _liveCaretProblem = "NotChecked";
            if (!targetPassword && !focusLost && _liveTarget != null)
            {
                string reason;
                LiveSendResult liveCheck = CheckLiveTarget(_liveTarget, false, false, out reason);
                passwordCheckSlow = liveCheck == LiveSendResult.UiaTimeout;
                // Then the read below decides: it asks the same box, and waits longer.
                if (liveCheck == LiveSendResult.Sent || (passwordCheckSlow && typedText.Length > 0)) targetValid = true;
                else if (liveCheck == LiveSendResult.PasswordField) targetPassword = true;
                else if (liveCheck == LiveSendResult.FocusLost || liveCheck == LiveSendResult.TargetChanged) focusLost = true;
                if (liveCheck != LiveSendResult.Sent) _liveCaretProblem = liveCheck.ToString();
            }

            if (!pausedAway && !focusLost && HasForeignInputNow()) inputDiverged = true;

            bool tailVerifiedByUia = false;
            int verifiedChars = -1;
            // Also after a stop or a late key: where the caret is now counts, not what happened before.
            if (targetValid && !_liveMenuOpen && !targetPassword && !focusLost && typedText.Length > 0 && _liveTarget != null)
            {
                bool mayHaveMoved = LiveCaretMayHaveMoved || inputDiverged;
                bool wide = mayHaveMoved || _liveTargetLeft;
                UiaTextTailResult tail = ReadLiveTail(_liveTarget.FocusHandle, wide ? UiaPasswordCheck.MaxTailChars
                    : Math.Min(Math.Max(typedText.Length, 32), 160), wide, true);
                bool tailVerified;
                bool tailDiverged;
                int tailVerifiedChars;
                VerifyLiveTail(typedText, tail, _liveTarget.EditorRuntimeId, out tailVerified, out tailDiverged, out tailVerifiedChars);
                if (!tailVerified && tail.IdentityVerified && UiaPasswordCheck.EditorIdentityMatches(_liveTarget.EditorRuntimeId, tail.ElementRuntimeId)
                    && ShownTypedChars(tail) > 0)
                {
                    // Stopped right after coming back: a slow box may show the last words only now, and typed
                    // again they would stand there twice.
                    bool lost = DropLostWords(tail);
                    for (int looks = 3; looks > 0 && !lost && _liveShownChars > 0; looks--)
                    {
                        Thread.Sleep(LostWordsMs);
                        tail = ReadLiveTail(_liveTarget.FocusHandle, UiaPasswordCheck.MaxTailChars, true, true);
                        if (looks > 1) _liveShownChars = ShownTypedChars(tail);
                    }
                    if (lost || DropLostWords(tail, true)) return PlanLiveReconciliation(_liveTypedBuilder.ToString(), final);
                    VerifyLiveTail(typedText, tail, _liveTarget.EditorRuntimeId, out tailVerified, out tailDiverged, out tailVerifiedChars);
                }
                if (tail.IsPassword) targetPassword = true;
                // Also a control that turned read-only or a button that has the focus now.
                bool editable = LiveTypingGuard.EvaluateEditable(tail, _liveTarget.ProcessName, _liveTarget.ClassName) != LiveTargetEditableState.NotEditable;
                // After a stop a word or two could also stand elsewhere, unless they are all there is in the box.
                bool enough = !inputDiverged || (!ImeState.IsComposing(_liveTarget.FocusHandle)
                    && (typedText.Length >= 16 || LiveSeal.TrimBox(tail.TailText) == typedText.Trim() || StandsRightAfterTypedText(LiveSeal.PlainChars(tail.TailText))));
                bool samePlace = !mayHaveMoved || FollowsSameText(tail);
                if (tailVerified && editable && enough && samePlace)
                {
                    _liveCaretProblem = null;
                    tailVerifiedByUia = true;
                    verifiedChars = tailVerifiedChars;
                    inputDiverged = false;
                }
                else
                {
                    _liveCaretProblem = !editable ? "NotEditable" : tailVerified ? (samePlace ? "TooShort" : "OtherPlace") : CaretProblem(tail, _liveTarget.EditorRuntimeId);
                    if (tailDiverged || !editable || !samePlace) inputDiverged = true;
                }
            }
            if (!tailVerifiedByUia)
            {
                if (passwordCheckSlow) targetValid = false;
                // The rest must not be pasted at a caret the user moved inside the target.
                if (_liveCaretUnverified && typedText.Length > 0) inputDiverged = true;
                if (pausedAway)
                {
                    // Back in front but unconfirmed: the same window may show another tab or a
                    // selection now, and Deliver would paste there at once.
                    if (typedText.Length > 0 && _liveTarget != null
                        && (targetValid || QueryLiveForeground() == _liveTarget.WindowHandle)) inputDiverged = true;
                    focusLost = true; // still away: Deliver checks the caret after switching back
                }
            }

            // verifiedChars caps destructive backspaces to the chars UIA actually verified.
            ReconcilePlan plan = LiveTypingReconciler.Plan(typedText, final, focusLost, targetValid, targetPassword, inputDiverged, tailVerifiedByUia, verifiedChars);
            // Backspaces are only ever sent after a confirmed read. Without one the rest is added behind what is there.
            if (plan.Action == ReconcileAction.TailPatch && plan.Backspaces > 0 && final.Length > 0 && !tailVerifiedByUia && _liveTarget != null)
                plan = LiveTypingReconciler.PlanAppend(typedText, final);
            if (LiveTypingReconciler.LeavesHole(plan, typedText, final) && LiveSpeechHasHole())
            {
                _log.Info("Live typing passed over words in the middle of the take.");
                LiveTypingReconciler.OfferWholeText(plan, final);
            }
            return plan;
        }

        // The same in what was heard: a snippet or rule that only the final pass applied also makes the text longer.
        private bool LiveSpeechHasHole()
        {
            if (String.IsNullOrEmpty(_liveTypedRaw) || String.IsNullOrEmpty(_liveFinalRaw)) return true;
            int end = LiveSeal.FindEnd(_liveTypedRaw, _liveFinalRaw, true);
            return end < 0 || LiveSeal.HasHole(_liveTypedRaw, _liveFinalRaw, end);
        }

        // Returns true if live typing handled final delivery (exact match, tail patch, paste/deliver
        // remainder, empty-take erase/notice, or clipboard fallback). Returns false when nothing was
        // typed live so Deliver() runs normally.
        private bool TryDeliverLiveTypedTake(int id, string finalText, TakeTarget origin, bool rescued, bool pressEnter, bool hasLineBreakCommand)
        {
            if (id != _livePreviewTakeId) return false;
            // Final delivery owns the caret now: no queued run may interleave with reconciliation.
            StopLiveCatchUpTimer();
            StopLiveTypeTimer();
            if (_liveTypedBuilder.Length == 0 && !_liveTypingDiverged) return false;

            // Captured before any check below: every foreign key or click from here on changes the
            // generation, and this one value guards the whole way to the final tail patch.
            long expectedGen = CurrentForeignGeneration();

            string typedText = _liveTypedBuilder.ToString();
            string final = finalText ?? "";
            ReconcilePlan plan = PlanLiveReconciliation(typedText, final);
            typedText = _liveTypedBuilder.ToString(); // lost words are no longer in it
            if (plan.Action == ReconcileAction.DeliverNormally)
                return false;
            // What stands before the caret after an edit is not known here, so the new words bring their space.
            if (LiveTakeSealed && typedText.Length == 0) plan.ClipboardText = LiveTypingReconciler.WithLeadingSpace(plan.ClipboardText);
            // In a box that cannot be read nobody knows what stands there after a click.
            if (plan.ClipboardText != null && !CanResumeAfterEdit) plan.ClipboardText = WithoutLeadingStop(plan.ClipboardText);
            string ending = _liveTypingDiverged ? "Stopped" : PauseGate.IsPaused ? "Paused" : HasForeignInputNow() ? "LateInput" : "NotConfirmed";

            string note = rescued ? " · transcribed locally" : "";
            string pendingNote = _resultNote;
            if (!String.IsNullOrEmpty(pendingNote))
            {
                string suffix = pendingNote;
                if (rescued && suffix.StartsWith(" · transcribed locally", StringComparison.Ordinal))
                    suffix = suffix.Substring(" · transcribed locally".Length);
                note += suffix;
            }
            LiveTypingTarget target = _liveTarget;
            string finalCaption = HasLiveCaptionForTake(id) ? final : null;
            // Foreign-input detection must not have a gap: the delivery watch goes on BEFORE
            // EndTakeUi turns the hook's take-active state off, and stays on into the tail patch.
            bool tailPatch = plan.Action == ReconcileAction.TailPatch;
            if (tailPatch && _input != null) _input.SetDeliveryWatch(true);
            EndTakeUi(false, tailPatch);
            if (rescued && final.Length > 0) NoteRescue();
            string transcript = _takeWholeText ?? final;
            if (!_settings.KeepHistory && transcript.Length > 0) _lastTranscript = transcript;

            try
            {
                if (plan.Action == ReconcileAction.RefusePassword)
                {
                    _log.Info("Live typing reconciliation refused: password field.");
                    NoteRefusedByPassword(typedText, final);
                    CompleteTakeBackupDelivery(id, false);
                }
                else if (plan.Action == ReconcileAction.EmptyLeftInPlace)
                {
                    _log.Info("Live typing final text is empty; typed text left in place.");
                    _lastResultNotice = plan.OverlayMessage;
                    _overlay.ShowResult(false, plan.OverlayMessage);
                    CompleteTakeBackupDelivery(id, true);
                }
                else if (plan.Action == ReconcileAction.ExactMatch)
                {
                    _log.Info(plan.PreservedEarlierWording
                        ? "Live typing complete (typed=" + typedText.Length + ", final=" + final.Length + ", nothing missing, caret=" + (_liveCaretProblem ?? "Confirmed") + ")."
                        : "Live typing exact match (" + final.Length + " chars).");
                    if (pressEnter) _log.Info("Enter after live typing skipped: live typing never sends Enter automatically.");
                    _lastResultNotice = null;
                    _overlay.ShowResult(true, plan.OverlayMessage + note, finalCaption);
                    CompleteTakeBackupDelivery(id, true);
                    // Learn only against what is in the document.
                    TrackLiveCorrectionDelivery(target, typedText);
                }
                else if (plan.Action == ReconcileAction.TailPatch)
                {
                    BeginLiveTailPatch(id, target, plan, typedText, final, origin, note, pressEnter, hasLineBreakCommand, finalCaption, expectedGen);
                }
                else if (plan.Action == ReconcileAction.FocusLostDeliverRemainder)
                {
                    // Focus moved mid-take: hand the untyped remainder to the normal Deliver(origin) path
                    // so TargetRestore.Choose decides whether to switch back, paste where the user is, or copy only.
                    _log.Info("Live typing stopped on focus change; delivering remainder (" + plan.PasteText.Length + " chars) via Deliver.");
                    _resultNote = note.Length > 0 ? note : null;
                    _voiceEnter = pressEnter;
                    _unplacedText = plan.PasteText;
                    try
                    {
                        Deliver(plan.PasteText, origin, "take " + id + " remainder", false, hasLineBreakCommand, finalCaption, id,
                            target != null ? target.EditorRuntimeId : null, typedText);
                    }
                    finally { _voiceEnter = false; }
                }
                else if (plan.Action == ReconcileAction.PasteRemainder)
                {
                    _log.Info("Live typing pasting remainder (" + plan.PasteText.Length + " chars).");
                    _resultNote = note.Length > 0 ? note : null;
                    _voiceEnter = pressEnter;
                    _unplacedText = plan.PasteText;
                    try { Deliver(plan.PasteText, origin, "take " + id + " remainder", true, hasLineBreakCommand, finalCaption, id, target != null ? target.EditorRuntimeId : null); }
                    finally { _voiceEnter = false; }
                }
                else
                {
                    // DivergedClipboardOnly
                    LeaveTextToUser(id, plan.ClipboardText, plan.WholeText, ending, typedText.Length, note);
                    // The user pastes the missing part themselves. The box then holds the typed wording, not the final one.
                    if (!plan.WholeText && target != null && !String.IsNullOrEmpty(target.EditorRuntimeId))
                        TrackLiveCorrectionDelivery(target, typedText + plan.ClipboardText);
                }
            }
            finally
            {
                if (_settings.KeepHistory && transcript.Length > 0) EnsureHistory().Add(transcript);
                _takeAudio.Discard();
                _rescueExpiresUtc = null;
            }
            UnloadIfOnDemand();
            ScheduleIdleCheck();
            return true;
        }

        // What the document holds after a tail patch: an unchanged earlier wording stays in it,
        // so correction learning must not compare against the final transcript.
        internal static string TextAfterTailPatch(string typedText, ReconcilePlan plan)
        {
            string typed = typedText ?? "";
            return typed.Substring(0, Math.Max(0, typed.Length - plan.Backspaces)) + (plan.TypeText ?? "");
        }

        private void TrackLiveCorrectionDelivery(LiveTypingTarget target, string documentText)
        {
            if (target == null || (target.Decision != null && target.Decision.IsTerminal)) return;
            TrackCorrectionDelivery(target.WindowHandle, target.FocusHandle, documentText, target.EditorRuntimeId);
        }

        // Whether a failed final append may go through the normal paste instead. Never when some
        // characters may already be in the document, when the user typed or clicked, or when the
        // editor changed: pasting then duplicates text or puts it in the wrong place.
        internal static bool MayRetryFailedAppend(int backspaces, bool partialInsert, LiveSendResult result)
        {
            return backspaces == 0 && !partialInsert
                && result != LiveSendResult.Aborted && result != LiveSendResult.TargetChanged;
        }

        // expectedGen: the foreign-input generation from before the take UI ended. The delivery
        // watch is already on and is never toggled here, so nothing typed in between is missed.
        private void BeginLiveTailPatch(int id, LiveTypingTarget target, ReconcilePlan plan, string typedText, string finalText,
            TakeTarget origin, string note, bool pressEnter, bool hasLineBreakCommand, string finalCaption, long expectedGen)
        {
            CancelPendingLivePatchCore(true);
            _pendingDeliveryTakeId = id;
            string editorRuntimeId = target != null ? target.EditorRuntimeId : null;
            PendingLivePatchState pending = new PendingLivePatchState();
            pending.TakeId = id;
            pending.Plan = plan;
            pending.TypedText = typedText;
            pending.FinalText = finalText;
            pending.Origin = origin;
            pending.Note = note;
            pending.PressEnter = pressEnter;
            pending.HasLineBreakCommand = hasLineBreakCommand;
            pending.EditorRuntimeId = editorRuntimeId;
            _pendingLivePatch = pending;
            ShortcutHook inputAtPatch = _input;
            Func<bool> shouldAbort = delegate { return inputAtPatch != null && inputAtPatch.ForeignInputGeneration != expectedGen; };
            System.Windows.Forms.Timer patchTimer = new System.Windows.Forms.Timer();
            _livePatchTimer = patchTimer;
            patchTimer.Interval = 25;
            Stopwatch elapsed = Stopwatch.StartNew();
            TailPatchDelivery delivery = new TailPatchDelivery();
            bool asked = false, askedAgain = false, slowPasswordCheck = false;
            UiaTextTailResult? read = null;

            EventHandler attempt = delegate
            {
                if (_disposed || _livePatchTimer != patchTimer) return;
                if (_takeId != 0) { CancelPendingLivePatch(); return; }
                // EndTakeUi already reset the take's pause gate, so only expectedGen counts here.
                // Re-verify right before any destructive backspace with a strict UIA tail match;
                // append-only patches (Backspaces == 0) remain non-destructive.
                string abortError = null;
                if (shouldAbort()) abortError = "Foreign input during final tail patch.";
                else if (plan.Backspaces > 0 && target != null)
                {
                    // One question, however long the answer takes; any input since then has changed the generation.
                    if (!asked)
                    {
                        asked = true;
                        bool answersLater;
                        UiaTextTailResult now = UiaPasswordCheck.TryReadTailBeforeCaret(target.WindowHandle, target.FocusHandle,
                            Math.Min(Math.Max(plan.Backspaces + 16, 32), 160), 40, false, false, LateReadMs,
                            delegate(UiaTextTailResult answer) { Post(delegate { read = answer; if (!askedAgain) elapsed.Restart(); }); }, out answersLater);
                        if (!answersLater) read = now;
                    }
                    if (read == null) return; // the next tick looks again
                    UiaTextTailResult tail = read.Value;
                    bool tailVerified;
                    bool tailDiverged;
                    int tailVerifiedChars;
                    VerifyLiveTail(typedText, tail, editorRuntimeId, out tailVerified, out tailDiverged, out tailVerifiedChars);
                    if (tailDiverged) abortError = "UIA tail mismatch during final tail patch.";
                    else if (!tailVerified) abortError = "UIA tail unverified during final tail patch.";
                    else if (tailVerifiedChars < plan.Backspaces) abortError = "UIA tail too short during final tail patch.";
                }
                if (abortError != null)
                {
                    _log.Info("Live typing tail patch aborted: " + abortError);
                    _pendingDeliveryTakeId = 0;
                    _pendingLivePatch = null; // settled here
                    CancelPendingLivePatch();
                    HandleTailPatchFailure(id, plan, typedText, finalText, origin, note, pressEnter, hasLineBreakCommand,
                        LiveSendResult.Aborted, abortError, false, editorRuntimeId);
                    return;
                }
                LiveSendResult sendResult;
                string patchError;
                bool partialInsert = false;
                TailPatchProgress progress = delivery.Attempt(elapsed.ElapsedMilliseconds,
                    delegate(out string message)
                    {
                        // An answer that came too late for the last try is kept, and counts now.
                        LiveSendResult sent = UnicodeTextInjector.SendPatch(target, plan.Backspaces, plan.TypeText, slowPasswordCheck,
                            out partialInsert, out message, shouldAbort);
                        slowPasswordCheck = sent == LiveSendResult.UiaTimeout;
                        return sent;
                    },
                    out sendResult, out patchError);
                string onScreen = partialInsert
                    ? UnicodeTextInjector.AfterPartialSend(typedText, plan.Backspaces, plan.TypeText, UnicodeTextInjector.LastSentInputs) : typedText;
                if (progress == TailPatchProgress.WaitingForKeys)
                {
                    // Without the hook nobody tells what was typed until the next try: the box is read again.
                    if (inputAtPatch == null)
                    {
                        askedAgain = true;
                        asked = false;
                        read = null;
                    }
                    return;
                }
                _pendingDeliveryTakeId = 0;
                _pendingLivePatch = null; // settled here
                CancelPendingLivePatch();
                if (progress == TailPatchProgress.Sent)
                {
                    CompleteTakeBackupDelivery(id, true);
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
                        TrackLiveCorrectionDelivery(target, TextAfterTailPatch(typedText, plan));
                    }
                }
                else
                {
                    HandleTailPatchFailure(id, plan, onScreen, finalText, origin, note, pressEnter, hasLineBreakCommand, sendResult, patchError,
                        partialInsert, editorRuntimeId);
                }
            };
            patchTimer.Tick += attempt;
            attempt(null, EventArgs.Empty);
            if (_livePatchTimer == patchTimer) patchTimer.Start();
        }

        private void HandleTailPatchFailure(int id, ReconcilePlan plan, string typedText, string finalText, TakeTarget origin,
            string note, bool pressEnter, bool hasLineBreakCommand, LiveSendResult sendResult, string patchError,
            bool partialInsert, string editorRuntimeId)
        {
            if (sendResult == LiveSendResult.PasswordField)
            {
                _log.Info("Live typing tail patch refused: password field.");
                NoteRefusedByPassword(typedText, finalText);
                CompleteTakeBackupDelivery(id, false);
                return;
            }
            if (String.IsNullOrEmpty(finalText))
            {
                _log.Info("Live typing erase fell back to notice (" + sendResult + "): " + patchError);
                _lastResultNotice = LiveTypingMessages.LeftInPlace;
                _overlay.ShowResult(false, _lastResultNotice);
                CompleteTakeBackupDelivery(id, true);
                return;
            }
            if (MayRetryFailedAppend(plan.Backspaces, partialInsert, sendResult))
            {
                _log.Info("Live typing final append fell back to Deliver (" + sendResult + "): " + patchError);
                _resultNote = note.Length > 0 ? note : null;
                _voiceEnter = pressEnter;
                // The user left before the append: the caret must be confirmed after switching back.
                bool left = sendResult == LiveSendResult.FocusLost;
                _unplacedText = plan.TypeText;
                try
                {
                    Deliver(plan.TypeText, origin, "take " + id + " remainder", false, hasLineBreakCommand, null, id, editorRuntimeId,
                        left ? typedText : null);
                }
                finally { _voiceEnter = false; }
                return;
            }

            _log.Info("Live typing tail patch failed (" + sendResult + (partialInsert ? ", partial" : "") + "): " + patchError);
            string missing = LiveTypingReconciler.MissingPart(typedText, finalText);
            LeaveTextToUser(id, missing ?? finalText, missing == null, "FinalPatch" + sendResult, typedText.Length, note);
        }

        // Never copied either, as the field may be a password box in front of other people.
        private void NoteRefusedByPassword(string typedText, string finalText)
        {
            string missing = LiveTypingReconciler.MissingPart(typedText, finalText) ?? finalText;
            _unplacedText = LiveTypingReconciler.HasWords(missing) ? missing : null;
            _lastResultNotice = LiveTypingMessages.PasswordField;
            _overlay.ShowResult(false, _lastResultNotice);
        }

        // The one end for every take whose last words the document does not hold: they go on the clipboard
        // for the user to place, and "Paste last" gives the same. What was typed stays. Nothing is copied
        // when only punctuation is missing.
        private void LeaveTextToUser(int takeId, string text, bool whole, string reason, int typedChars, string note = "")
        {
            text = ForClipboard(text);
            bool nothing = !whole && !LiveTypingReconciler.HasWords(text);
            _log.Info("Live typing fallback (reason=" + reason + ", caret=" + (_liveCaretProblem ?? "Confirmed") + ", cut=" + (whole ? "NotFound" : "Found")
                + ", typed=" + typedChars + ", missing=" + (text ?? "").Length + ").");
            CompleteTakeBackupDelivery(takeId, nothing);
            if (nothing)
            {
                _lastResultNotice = null;
                _unplacedText = null;
                _overlay.ShowResult(true, LiveTypingMessages.Done + note);
                return;
            }
            _unplacedText = text;
            CopyFallbackAware(text, (whole ? LiveTypingMessages.WholeTextCopied : LiveTypingMessages.MissingPartCopied) + note);
        }

        internal enum LiveRemainderCheck { Verified, Unknown, Mismatch }

        // Whether the caret of the window in front still follows the text typed live, read fresh. Empty
        // text: the user emptied the box (sent the message), and it must still be empty.
        // Unknown: the editor could not be read (it may still be getting the focus).
        internal static LiveRemainderCheck VerifyLiveRemainderTarget(IntPtr window, IntPtr focus, string expectedTypedTail, string editorRuntimeId)
        {
            UiaTextTailResult ignored;
            return CheckLiveRemainderTarget(window, focus, expectedTypedTail, editorRuntimeId, out ignored);
        }

        private static LiveRemainderCheck CheckLiveRemainderTarget(IntPtr window, IntPtr focus, string expectedTypedTail, string editorRuntimeId,
            out UiaTextTailResult tail)
        {
            tail = new UiaTextTailResult();
            if (window == IntPtr.Zero || expectedTypedTail == null) return LiveRemainderCheck.Unknown;
            tail = UiaPasswordCheck.TryReadTailBeforeCaret(window, focus, TailProbeChars(expectedTypedTail), 100, false, expectedTypedTail.Length == 0);
            if (tail.IsPassword) return LiveRemainderCheck.Mismatch;
            if (expectedTypedTail.Length == 0)
            {
                if (tail.TimedOut || !tail.Supported || !tail.IdentityVerified || String.IsNullOrEmpty(tail.ElementRuntimeId)) return LiveRemainderCheck.Unknown;
                return UiaPasswordCheck.EditorIdentityMatches(editorRuntimeId, tail.ElementRuntimeId) && !tail.HasSelection
                    && LiveSeal.TrimBox(tail.TailText).Length == 0 ? LiveRemainderCheck.Verified : LiveRemainderCheck.Mismatch;
            }
            bool verified;
            bool diverged;
            int verifiedChars;
            VerifyLiveTail(expectedTypedTail, tail, editorRuntimeId, out verified, out diverged, out verifiedChars);
            if (diverged) return LiveRemainderCheck.Mismatch;
            return verified && !tail.HasSelection ? LiveRemainderCheck.Verified : LiveRemainderCheck.Unknown;
        }

        // The last words typed before the user left may never have arrived: then they are missing as well.
        private static string WithLostWords(string remainder, string typedText, string editorRuntimeId, UiaTextTailResult tail)
        {
            int shown = tail.Supported && !tail.HasSelection && tail.IdentityVerified && UiaPasswordCheck.EditorIdentityMatches(editorRuntimeId, tail.ElementRuntimeId)
                ? LiveSeal.ShownChars("", typedText, tail.TailText) : -1;
            return shown > 0 ? typedText.Substring(shown) + remainder : remainder;
        }

        // The remainder is on the clipboard already but must not be pasted: it stays there for the user.
        private void RefuseUnverifiedRemainder(int takeId, string remainder, TakeTarget previous, IntPtr window, LiveRemainderCheck caret, int typedChars)
        {
            _liveCaretProblem = caret.ToString();
            _log.Info("Auto-paste skipped: the caret is not confirmed after the text typed live.");
            // A remainder that holds no words is not worth the clipboard: put the user's own text back.
            _clipboardRestore.FinishPaste(LiveTypingReconciler.HasWords(remainder) ? PasteProgress.Skipped : PasteProgress.Sent, _log);
            _pendingDeliveryTakeId = 0; // settled below
            CancelPendingPaste();
            ScheduleReturn(previous, window);
            LeaveTextToUser(takeId, remainder, false, "CaretAtPaste", typedChars);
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
                _lastResultNotice = LiveTypingMessages.CopyFailed;
                _overlay.ShowResult(false, _lastResultNotice);
            }
        }

        private bool HasLiveCaptionForTake(int id)
        {
            return id == _livePreviewTakeId && _liveShownCaption;
        }

        private void StopLocalLivePreviewTimers()
        {
            if (_livePreviewTimer != null) _livePreviewTimer.Stop();
            StopLiveCatchUpTimer();
            StopLiveTypeTimer();
        }

        // Keeps the queue and the place inside the current word, so typing resumes at the exact
        // character where it stopped.
        private void PauseLiveTypeTimer()
        {
            if (_liveTypeTimer != null) _liveTypeTimer.Stop();
        }

        private void StopLiveTypeTimer()
        {
            PauseLiveTypeTimer();
            _liveTypeWord = null;
            _liveTypeOffset = 0;
        }

        // The only way to end a catch-up: the return poll stays off while the flag is set.
        private void StopLiveCatchUpTimer()
        {
            if (_liveCatchUpTimer != null) _liveCatchUpTimer.Stop();
            _liveCatchUpFlushing = false;
            _liveCatchUpVerifiedChars = -1;
            _liveCatchUpTailRetries = 0;
        }

        private void CancelPendingLivePatch()
        {
            CancelPendingLivePatchCore(false);
        }

        private void CancelPendingLivePatchCore(bool keepDeliveryWatch)
        {
            System.Windows.Forms.Timer timer = _livePatchTimer;
            _livePatchTimer = null;
            if (timer != null) { timer.Stop(); timer.Dispose(); }
            PendingLivePatchState unsettled = _disposed ? null : _pendingLivePatch;
            _pendingLivePatch = null;
            if (unsettled != null) _pendingDeliveryTakeId = 0; // settled below
            ResolveCancelledDelivery();
            // The delivery watch only lives for a pending tail patch; cancelling (or
            // finishing) the patch turns it back off, unless the patch is about to begin.
            if (_input != null && !keepDeliveryWatch) _input.SetDeliveryWatch(false);
            // Something else took over before the patch was sent: the final text must not get lost.
            if (unsettled != null)
                HandleTailPatchFailure(unsettled.TakeId, unsettled.Plan, unsettled.TypedText, unsettled.FinalText, unsettled.Origin,
                    unsettled.Note, unsettled.PressEnter, unsettled.HasLineBreakCommand, LiveSendResult.Aborted, "Superseded by new take.",
                    false, unsettled.EditorRuntimeId);
            TryStartQueuedTake();
        }

        private void ClearLiveTakeState()
        {
            AbortLocalLivePreview();
            StopLiveCatchUpTimer();
            _liveCatchUpPinnedGeneration = 0;
            PauseGate.Reset(0);
            _liveLastCleanCommitted = "";
            _liveLastCleanTentative = "";
            _liveLastStableCommitted = "";
            _liveHasLatestUpdate = false;
            _liveLastRawCommitted = _liveLastRawTentative = _liveTypedRaw = _liveSealedRaw = _liveBeforeCut = "";
            _liveFinalRaw = null;
            _liveTextAfterCaret = _liveEmptyTextAfter = _liveBoxUpToTyped = _liveStopBelongsTo = null;
            _liveTextAfterReadsLeft = 0;
            _liveTextAfterReadAtMs = 0;
            ForgetInputInTarget();
            _liveTargetInputAtMs = 0;
            _liveEditGapMs = -1;
            _liveWordsAtRest = 0;
            _liveMenuOpen = _liveCaretMoving = _liveEditDisturbed = _livePauseSeen = _liveWordsSeen = _liveTargetAsleep = _liveTargetUnchecked = _liveOnNewLine = false;
            _liveWentOnAtMs = _liveLastWordHeardMs = 0;
            _liveWordsHeard = _liveWordsAtPause = 0;
            _livePauseHeardMs = _liveEditAudioMs = 0;
            ShowLiveTypingPaused(false);
            _livePausedAwayLogged = _liveStopShown = false;
            _liveTakeStartForeignGeneration = 0;
            _liveLastClassifiedForeignGeneration = 0;
            _liveCaretUnverified = false;
            _liveCheckTargetOverride = null;
            _livePauseClockOverride = null;
            _liveClickInspectorOverride = null;
            _liveScheduler = null;
            _liveCommitter = null;
            _liveCommandGuard = null;
            _liveTarget = null;
            _livePauseDetected = false;
            _liveSpeculativePause = false;
            _lastActivityPauseEpoch = 0;
            _lastSpeechFrames = 0;
            _liveVadUsed = false;
            _liveVadHasSpeech = false;
            _liveVadTrailingSilenceMs = 0;
            _liveVadSilenceUpToSamples = 0;
            _liveLastDecodeMs = 0;
            _livePatcher = null;
            _liveTargetTier = LiveTargetTier.TierC_CommittedOnly;
            _liveUseSpeculative = false;
            _liveQueuedCommittedText = "";
            _liveCaretContextLocked = false;
            _liveCaretLeadingSpacePending = false;
            _liveStopReasonsLogged = 0;
            _liveTailUnverifiedLogged = false;
            _liveLateRead = null;
            _liveTailWrongSinceMs = _liveAnswerWaitSinceMs = 0;
            _liveSenderOverride = null;
            _liveLastReloadKickTick = unchecked(Environment.TickCount - ReloadKickIntervalMs); // the first kick always runs
            _liveCrashes = 0;
            _liveStreamingWanted = false;
            _liveStreamingBegun = false;
            _liveStreamingFailed = false;
            _liveStreamingSealed = false;
            _liveStreamSampleCursor = 0;
            _liveStreamCommittedText = "";
            _liveStreamTentativeText = "";
            _liveStreamLastCommittedText = "";
            _liveStreamRunMsTotal = 0;
            LiveStreamTakeState streamState = _liveStreamState;
            _liveStreamState = null;
            if (streamState != null) streamState.Abandoned = true;
            ManualResetEventSlim streamDone = _liveStreamDone;
            _liveStreamDone = null;
            if (streamDone != null)
            {
                try { streamDone.Dispose(); }
                catch (Exception) { }
            }
            ResetCachedChunkState();
            SpeculativeFinalRun speculativeRun;
            lock (SpeculativeLock())
            {
                speculativeRun = _speculativeFinal;
                _speculativeFinal = _lastPauseDecode = null;
                _speculativePauseEpoch = 0;
                _speculativeAttemptedEpoch = -1;
            }
            if (speculativeRun != null)
            {
                speculativeRun.Cancelled = true;
                if (!speculativeRun.Completed && _local != null)
                {
                    try { _local.Cancel(); }
                    catch (Exception) { }
                }
            }
            _liveTypeQueue.Clear();
            _liveTypedBuilder.Length = 0;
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

        // ---- Background chunk cache (long rolling takes) ----

        private object CachedChunkLock()
        {
            object existing = _cachedChunkLock;
            if (existing != null) return existing;
            _cachedChunkLock = new object();
            return _cachedChunkLock;
        }

        private List<CachedChunkEntry> CachedChunksList()
        {
            List<CachedChunkEntry> list = _cachedChunks;
            if (list == null)
            {
                list = new List<CachedChunkEntry>();
                // Reflection-free field may be null on uninitialized test doubles; the
                // readonly field cannot be reseated, so fall back to a transient list
                // (callers snapshot under lock and sealing is best-effort there).
            }
            return list;
        }

        private void ResetCachedChunkState()
        {
            lock (CachedChunkLock())
            {
                CachedChunksList().Clear();
                _cachedChunkNextCoreStart = 0;
                _cachedChunkRunToken++;
                _cachedChunkDecodeInFlight = false;
                _cachedChunkFailed = false;
                _cachedChunkFailedAtTick = 0;
                _cachedChunkFailCount = 0;
            }
        }

        private List<CachedChunkEntry> SnapshotCachedChunks(int takeId)
        {
            List<CachedChunkEntry> snapshot = new List<CachedChunkEntry>();
            lock (CachedChunkLock())
            {
                foreach (CachedChunkEntry entry in CachedChunksList())
                    if (entry != null && entry.TakeId == takeId) snapshot.Add(entry);
            }
            return snapshot;
        }

        // Astra Q9 validation: entries must match the take/style, be neither suspect nor
        // truncated, and tile contiguously from 0 with zero gaps. Returns the last core
        // end, or -1 when the cache cannot be used.
        private static int ValidatedCachedChunkEnd(List<CachedChunkEntry> entries, int takeId, AsrStyle style)
        {
            return ValidatedCachedChunkEnd(entries, takeId, style, null, null);
        }

        // Effective-config fingerprint: every entry must also match the current
        // planned/active model and backend (or, when the plan is unavailable, the
        // first entry), so a model/backend switch mid-take rejects the cache and
        // the caller runs the authoritative full decode instead.
        private static int ValidatedCachedChunkEnd(List<CachedChunkEntry> entries, int takeId, AsrStyle style, string currentModelId, string currentBackend)
        {
            if (entries == null || entries.Count == 0) return -1;
            string expectedModelId = !String.IsNullOrEmpty(currentModelId)
                ? currentModelId : (entries[0] == null ? null : entries[0].ModelId);
            string expectedBackend = !String.IsNullOrEmpty(currentBackend)
                ? currentBackend : (entries[0] == null ? null : entries[0].Backend);
            int expectedStart = 0;
            int lastEnd = -1;
            foreach (CachedChunkEntry entry in entries)
            {
                if (entry == null || entry.TakeId != takeId || entry.Style != style) return -1;
                if (expectedModelId != null && !String.Equals(entry.ModelId ?? "", expectedModelId, StringComparison.OrdinalIgnoreCase)) return -1;
                if (expectedBackend != null && !String.Equals(entry.Backend ?? "", expectedBackend, StringComparison.OrdinalIgnoreCase)) return -1;
                if (entry.Suspect || entry.Truncated) return -1;
                if (entry.CoreStartSample != expectedStart) return -1;
                if (entry.CoreEndSample <= entry.CoreStartSample) return -1;
                expectedStart = entry.CoreEndSample;
                lastEnd = entry.CoreEndSample;
            }
            return lastEnd;
        }

        // Current planned model/backend for cache fingerprinting; both stay null
        // when the engine was never configured (first-entry fallback then applies).
        private static void GetPlannedModelBackend(LocalTranscriber local, out string modelId, out string backend)
        {
            modelId = null;
            backend = null;
            if (local == null) return;
            LocalModelTier tier;
            AsrBackend plannedBackend;
            long freeVramMiB;
            string plannedModelId;
            if (local.TryGetPlanInfo(out tier, out plannedBackend, out freeVramMiB, out plannedModelId))
            {
                modelId = plannedModelId;
                backend = plannedBackend.ToString();
            }
        }

        private static string JoinCachedChunkTexts(List<CachedChunkEntry> entries)
        {
            string text = "";
            int seamSilenceMs = -1;
            if (entries != null)
                foreach (CachedChunkEntry entry in entries)
                {
                    text = TextJoin.Join(text, entry == null ? "" : entry.Text, seamSilenceMs);
                    seamSilenceMs = SeamSilenceAfter(entry);
                }
            return text;
        }

        // The measured silence after a chunk only says something about a sentence break when that
        // chunk produced text (the worker's own chunked decode uses the same rule).
        private static int SeamSilenceAfter(CachedChunkEntry entry)
        {
            return entry == null || String.IsNullOrWhiteSpace(entry.Text) ? -1 : entry.SeamSilenceMs;
        }

        private static long LocalMaxAudioMs(LocalTranscriber local)
        {
            return local == null ? 0 : local.MaxAudioMs;
        }

        private static double ChunkSecondsForLocal(LocalTranscriber local)
        {
            long maxAudioMs = LocalMaxAudioMs(local);
            if (maxAudioMs >= 34000) return 34.0;
            // Before load (or when the runtime reports no cap) MaxAudioMs is 0: a Cohere
            // plan still chunks at 34 s, matching AsrWorker.TranscribeCore, so sealed
            // background chunks stay aligned with the key-up final decode.
            if (local != null && maxAudioMs == 0 && IsCoherePlan(local)) return 34.0;
            return 30.0;
        }

        private static bool IsCoherePlan(LocalTranscriber local)
        {
            LocalModelTier tier;
            AsrBackend backend;
            long freeVramMiB;
            string modelId;
            if (!local.TryGetPlanInfo(out tier, out backend, out freeVramMiB, out modelId)) return false;
            if (tier == LocalModelTier.Cohere2B || tier == LocalModelTier.CohereNano) return true;
            return modelId != null && modelId.IndexOf("cohere", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static int ChunkMaxSamplesForLocal(LocalTranscriber local)
        {
            return (int)(ChunkSecondsForLocal(local) * TranscribeRequest.SampleRate);
        }

        private static int ChunkPadSamples()
        {
            return (int)(AudioChunker.DefaultPaddingSeconds * TranscribeRequest.SampleRate);
        }

        // A chunk decode keeps the worker busy, so it waits up to 3 s for a natural pause instead
        // of interrupting live typing in the middle of a sentence.
        internal static bool ShouldStartChunkDecode(int totalSamples, int chunkReadyAtSample, bool pauseDetected)
        {
            if (totalSamples < chunkReadyAtSample) return false;
            return pauseDetected || totalSamples - chunkReadyAtSample >= ChunkPauseGraceSamples;
        }

        // Starts at most one background chunk decode. Returns true when a decode is running
        // (started now or already in flight) so the preview tick never contends with it.

        private bool MaybeStartBackgroundChunkDecode(int takeId, int totalSamples, LocalTranscriber local)
        {
            if (totalSamples < ChunkCacheThresholdSamples) return false;
            if (_stopping || _disposed || local == null) return false;
            if (_liveStreamingWanted || _liveStreamingBegun) return false;
            int nextCoreStart;
            double chunkSeconds;
            int maxChunkSamples;
            int runId;
            lock (CachedChunkLock())
            {
                if (_cachedChunkDecodeInFlight) return true;
                // A failure is often a passing memory problem: try again after a while, a few times.
                if (_cachedChunkFailed && (_cachedChunkFailCount >= MaxChunkFailures
                    || unchecked(Environment.TickCount - _cachedChunkFailedAtTick) < ChunkRetryDelayMs)) return false;
                nextCoreStart = _cachedChunkNextCoreStart;
                chunkSeconds = ChunkSecondsForLocal(local);
                maxChunkSamples = ChunkMaxSamplesForLocal(local);
                int padSamples = ChunkPadSamples();
                int maxCoreSamples = Math.Max(1, maxChunkSamples - 2 * padSamples);
                // Only seal a chunk whose full right padding is already captured.
                int readyAt = nextCoreStart + maxCoreSamples + padSamples;
                if (!ShouldStartChunkDecode(totalSamples, readyAt, _livePauseDetected)) return false;
                // No live word comes while a chunk is decoded: on a PC that is slow just now it waits for better times first.
                if (totalSamples - readyAt < SlowChunkWaitSamples && _liveScheduler != null
                    && _liveScheduler.ExpectedRunMs(maxChunkSamples * 1000L / TranscribeRequest.SampleRate) > SlowChunkMs) return false;
                // Never contend with a speculative pause decode on the same worker gate.
                SpeculativeFinalRun speculative = _speculativeFinal;
                if (speculative != null && !speculative.Completed && !speculative.Cancelled) return false;
                runId = BeginCachedChunkRunLocked();
            }
            string[] vocabulary = TakeVocabularyTerms();
            AsrStyle style = StreamStyleForTake();
            int triggerTotalSamples = totalSamples;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    RunBackgroundChunkDecode(takeId, triggerTotalSamples, nextCoreStart, chunkSeconds, vocabulary, style, local, runId);
                }
                finally { EndCachedChunkRun(runId); }
            });
            return true;
        }

        private int BeginCachedChunkRunLocked()
        {
            _cachedChunkDecodeInFlight = true;
            _cachedChunkFailed = false;
            return ++_cachedChunkRunToken;
        }

        private void EndCachedChunkRun(int runId)
        {
            lock (CachedChunkLock())
                if (runId == _cachedChunkRunToken) _cachedChunkDecodeInFlight = false;
        }

        private void FailCachedChunkRun(int runId)
        {
            lock (CachedChunkLock())
            {
                if (runId != _cachedChunkRunToken) return;
                _cachedChunkFailed = true;
                _cachedChunkFailedAtTick = Environment.TickCount;
                _cachedChunkFailCount++;
            }
        }

        private void SealCachedChunk(int runId, CachedChunkEntry entry)
        {
            lock (CachedChunkLock())
            {
                if (runId != _cachedChunkRunToken || _cachedChunkNextCoreStart != entry.CoreStartSample) return;
                CachedChunksList().Add(entry);
                _cachedChunkNextCoreStart = entry.CoreEndSample;
            }
        }

        private void RunBackgroundChunkDecode(int takeId, int totalSamplesAtTrigger, int nextCoreStart,
            double chunkSeconds, string[] vocabulary, AsrStyle style, LocalTranscriber local, int runId)
        {
            if (_stopping || _disposed || takeId != _livePreviewTakeId || Volatile.Read(ref _takeId) != takeId) return;
            if (_takeAudio == null || totalSamplesAtTrigger <= 0 || nextCoreStart < 0 || nextCoreStart > totalSamplesAtTrigger) return;
            // Plan exactly like AudioChunker.PlanCompletedChunk, but only the 5 s quiet-split
            // search window is materialized as float32 (80,000 samples); the full chunk then
            // streams to the worker as Int16 segments with no whole-take copy.
            int total = totalSamplesAtTrigger;
            int sampleRate = TranscribeRequest.SampleRate;
            int pad = ChunkPadSamples();
            int maxCore = Math.Max(1, (int)(chunkSeconds * sampleRate) - 2 * pad);
            int end;
            int seamSilenceMs = -1;
            if (total - nextCoreStart <= maxCore) end = total;
            else
            {
                int searchBack = Math.Min(5 * sampleRate, maxCore / 2);
                int window = Math.Max(1, sampleRate / 10);
                int searchStart = nextCoreStart + maxCore - searchBack;
                int searchEnd = nextCoreStart + maxCore - window;
                if (searchEnd >= searchStart)
                {
                    float[] searchPcm = _takeAudio.SnapshotFloat32(searchStart, (searchEnd + window) - searchStart);
                    if (searchPcm == null || searchPcm.Length == 0) return;
                    int hi = Math.Min(searchPcm.Length - window, searchEnd - searchStart);
                    if (hi < 0) hi = 0;
                    end = searchStart + AudioChunker.FindQuietSplitWithSilence(searchPcm, 0, hi, sampleRate, out seamSilenceMs);
                }
                else end = Math.Min(total, nextCoreStart + maxCore);
                if (end <= nextCoreStart) end = Math.Min(total, nextCoreStart + maxCore);
            }
            AudioChunk planned = new AudioChunk();
            planned.CoreStart = nextCoreStart;
            planned.CoreEnd = end;
            planned.Start = Math.Max(0, nextCoreStart - pad);
            planned.Length = Math.Min(total, end + pad) - planned.Start;
            // Seal only once the full padded chunk is captured; a tail plan (core reaching
            // the trigger end) is not a completed chunk.
            if (planned.CoreEnd <= planned.CoreStart) return;
            if (planned.CoreEnd >= total) return;
            if (totalSamplesAtTrigger < planned.Start + planned.Length) return;
            if (_stopping || _disposed || takeId != _livePreviewTakeId || Volatile.Read(ref _takeId) != takeId) return;
            int plannedStart = planned.Start;
            int plannedLength = planned.Length;
            AsrStyle plannedStyle = style;
            Int16SegmentWriter writer = TakeAudioSegmentWriter(takeId, plannedStart, plannedLength);
            LocalOutcome outcome = TranscribeSafeInt16Segments(local, writer, plannedLength, vocabulary, plannedStyle);
            // Cancelled immediately at key-up: discard anything that raced the stop.
            if (_stopping || _disposed || takeId != _livePreviewTakeId || Volatile.Read(ref _takeId) != takeId) return;
            if (outcome == null || !outcome.Ok)
            {
                FailCachedChunkRun(runId);
                return;
            }
            SealCachedChunk(runId, new CachedChunkEntry(takeId, planned.CoreStart, planned.CoreEnd,
                outcome.Text ?? "", outcome.ModelId, outcome.Backend, style, outcome.Suspect, outcome.Truncated, seamSilenceMs));
        }

        // Cached final: decode only [lastCoreEnd - pad .. end] and join with the identical
        // TextJoin seam join the worker uses. Returns null on any gap/failure/suspect tail
        // so the caller falls back seamlessly to a full Transcribe.
        private LocalOutcome TryTranscribeWithCachedChunks(int takeId, float[] pcm, List<CachedChunkEntry> entries,
            LocalTranscriber local, string[] vocabulary, AsrStyle style)
        {
            return TryTranscribeWithCachedChunksCore(takeId, pcm, null, entries, local, vocabulary, style);
        }

        private LocalOutcome TryTranscribeWithCachedChunksInt16(int takeId, short[] pcm16, List<CachedChunkEntry> entries,
            LocalTranscriber local, string[] vocabulary, AsrStyle style)
        {
            return TryTranscribeWithCachedChunksCore(takeId, null, pcm16, entries, local, vocabulary, style);
        }

        private LocalOutcome TryTranscribeWithCachedChunksCore(int takeId, float[] pcm, short[] pcm16, List<CachedChunkEntry> entries,
            LocalTranscriber local, string[] vocabulary, AsrStyle style)
        {
            int totalSamples = pcm16 != null ? pcm16.Length : (pcm == null ? 0 : pcm.Length);
            string plannedModelId;
            string plannedBackend;
            GetPlannedModelBackend(local, out plannedModelId, out plannedBackend);
            int lastCoreEnd = ValidatedCachedChunkEnd(entries, takeId, style, plannedModelId, plannedBackend);
            if (lastCoreEnd < 0 || totalSamples <= lastCoreEnd) return null;
            int padSamples = ChunkPadSamples();
            int tailStart = Math.Max(0, lastCoreEnd - padSamples);
            int tailCount = totalSamples - tailStart;
            LocalOutcome tailOutcome;
            if (pcm16 != null) tailOutcome = TranscribeSafeInt16(local, pcm16, tailStart, tailCount, vocabulary);
            else
            {
                float[] tail = new float[tailCount];
                Array.Copy(pcm, tailStart, tail, 0, tail.Length);
                tailOutcome = TranscribeSafe(local, tail, vocabulary);
            }
            if (tailOutcome == null || !tailOutcome.Ok || tailOutcome.Suspect || tailOutcome.Truncated) return null;
            string text = TextJoin.Join(JoinCachedChunkTexts(entries), tailOutcome.Text ?? "", SeamSilenceAfter(entries[entries.Count - 1]));
            LocalOutcome outcome = new LocalOutcome();
            outcome.Ok = true;
            outcome.Error = AsrError.Ok;
            outcome.Text = text;
            outcome.ModelId = tailOutcome.ModelId ?? (entries.Count > 0 ? entries[0].ModelId : "");
            outcome.Backend = tailOutcome.Backend ?? (entries.Count > 0 ? entries[0].Backend : "");
            outcome.RunMs = tailOutcome.RunMs;
            outcome.AudioSeconds = totalSamples / (double)TranscribeRequest.SampleRate;
            outcome.Suspect = false;
            outcome.Truncated = false;
            outcome.Words = new AsrWord[0];
            return outcome;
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
            if (_liveCatchUpTimer != null) { _liveCatchUpTimer.Dispose(); _liveCatchUpTimer = null; }
            ClearLiveTakeState();
        }
    }
}
