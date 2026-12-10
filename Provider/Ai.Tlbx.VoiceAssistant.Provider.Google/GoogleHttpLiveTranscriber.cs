using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ai.Tlbx.VoiceAssistant.Interfaces;
using Ai.Tlbx.VoiceAssistant.Models;
using Ai.Tlbx.VoiceAssistant.Provider.Google.Internal;
using Ai.Tlbx.VoiceAssistant.Provider.Google.Models;

namespace Ai.Tlbx.VoiceAssistant.Provider.Google
{
    /// <summary>
    /// Long-running (2–3+ hour) live microphone transcriber backed by Google Gemini Transcribe 1
    /// (<c>models/gemini-transcribe-1</c>). Automatically rolls over bounded audio sections below
    /// Google's 15-minute diarization limit, stitches confirmed segments with monotonic session
    /// timestamps, preserves native provider speaker labels (<c>spk:0</c>, <c>spk:1</c>, …), and
    /// attaches independent cross-rollover <see cref="TranscriptSegment.SessionSpeakerId"/> annotations.
    /// </summary>
    public sealed class GoogleHttpLiveTranscriber : IAsyncDisposable, IStructuredTranscriptionProvider, IStructuredTranscriptionProgressProvider
    {
        private const int SampleRate = 16000;
        private const int BytesPerSecond = SampleRate * 2; // mono PCM16

        private readonly IAudioHardwareAccess _hardwareAccess;
        private readonly GoogleTranscriptionClient _client;
        private readonly bool _ownsClient;
        private readonly Action<LogLevel, string> _logAction;
        private readonly object _sync = new();

        private readonly List<TranscriptSegment> _confirmedSegments = new();
        private readonly StringBuilder _confirmedText = new();
        private MemoryStream _activeBuffer = new();
        private GoogleSessionSpeakerTracker? _speakerTracker;
        private string _sessionScopeId = string.Empty;
        private long _committedBytes;
        private long _snapshotRevision;
        private string? _primaryLanguage;
        private StructuredTranscript? _latestStructuredTranscript;

        private CancellationTokenSource? _runCts;
        private Task? _runTask;
        private bool _isRunning;
        private bool _isDisposed;
        private readonly SemaphoreSlim _audioSignal = new(0, 1);

        public GoogleHttpLiveTranscriptionOptions Options { get; }

        /// <summary>Invoked after each committed section with provider-reported usage.</summary>
        public Action<UsageReport>? OnUsageReceived { get; set; }

        /// <summary>Invoked with cumulative confirmed transcripts on each section rollover and on session stop.</summary>
        public Action<StructuredTranscript>? OnStructuredTranscriptionReceived { get; set; }

        /// <summary>Invoked with non-final progress snapshots while the current section is still accumulating.</summary>
        public Action<StructuredTranscript>? OnStructuredTranscriptionProgress { get; set; }

        /// <summary>The most recent authoritative confirmed transcript for the current or last session.</summary>
        public StructuredTranscript? LatestStructuredTranscript
        {
            get
            {
                lock (_sync)
                {
                    return _latestStructuredTranscript;
                }
            }
        }

        public GoogleHttpLiveTranscriber(
            IAudioHardwareAccess hardwareAccess,
            GoogleHttpLiveTranscriptionOptions? options = null,
            string? apiKey = null,
            Action<LogLevel, string>? logAction = null,
            HttpClient? httpClient = null)
        {
            _hardwareAccess = hardwareAccess ?? throw new ArgumentNullException(nameof(hardwareAccess));
            Options = options ?? new GoogleHttpLiveTranscriptionOptions();
            _logAction = logAction ?? ((_, _) => { });
            _client = new GoogleTranscriptionClient(apiKey, httpClient, _logAction);
            _ownsClient = true;
        }

        /// <summary>
        /// Starts continuous microphone recording and diarized transcription until <see cref="StopAsync"/>
        /// is called or <paramref name="cancellationToken"/> is cancelled.
        /// </summary>
        public Task TranscribeLive(Action<string> onTranscriptUpdated, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            ArgumentNullException.ThrowIfNull(onTranscriptUpdated);
            ValidateOptions(Options);

            lock (_sync)
            {
                if (_isRunning)
                    throw new InvalidOperationException("GoogleHttpLiveTranscriber is already running.");

                _isRunning = true;
                _confirmedSegments.Clear();
                _confirmedText.Clear();
                _activeBuffer.Dispose();
                _activeBuffer = new MemoryStream();
                _committedBytes = 0;
                _snapshotRevision = 0;
                _primaryLanguage = null;
                _latestStructuredTranscript = null;

                _speakerTracker = Options.Settings.Diarization && Options.Settings.EnableSessionSpeakerAnnotations
                    ? new GoogleSessionSpeakerTracker()
                    : null;
                _sessionScopeId = _speakerTracker?.SessionScopeId ?? ("google-live-" + Guid.NewGuid().ToString("N")[..12]);
                _runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _runTask = RunLoopAsync(onTranscriptUpdated, _runCts.Token);
                return _runTask;
            }
        }

        /// <summary>
        /// Stops microphone capture and flushes any remaining buffered audio as the final committed section.
        /// </summary>
        public async Task StopAsync()
        {
            CancellationTokenSource? cts;
            Task? runTask;
            lock (_sync)
            {
                cts = _runCts;
                runTask = _runTask;
            }

            if (cts != null)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
                SignalAudioReady();
            }

            if (runTask != null)
            {
                try
                {
                    await runTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }

        private async Task RunLoopAsync(Action<string> onTranscriptUpdated, CancellationToken cancellationToken)
        {
            var maxSectionBytes = Math.Max(2, (int)Math.Round(Options.MaxSectionDuration.TotalSeconds * BytesPerSecond));
            maxSectionBytes -= maxSectionBytes % 2;
            var minUploadBytes = Math.Max(2, (int)Math.Round(Options.MinimumUploadDuration.TotalSeconds * BytesPerSecond));
            var snapshotInterval = Options.SnapshotInterval;
            var lastProgressUtc = DateTime.UtcNow;
            long lastProgressLength = 0;

            try
            {
                await _hardwareAccess.InitAudioAsync().ConfigureAwait(false);
                var started = await _hardwareAccess.StartRecordingAudio(OnAudioReceived, AudioSampleRate.Rate16000).ConfigureAwait(false);
                if (!started)
                {
                    throw new InvalidOperationException("Failed to start microphone recording for GoogleHttpLiveTranscriber.");
                }

                while (!cancellationToken.IsCancellationRequested)
                {
                    var waitMs = snapshotInterval > TimeSpan.Zero
                        ? Math.Clamp((int)snapshotInterval.TotalMilliseconds / 2, 100, 1000)
                        : 250;

                    try
                    {
                        await _audioSignal.WaitAsync(waitMs, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    byte[]? commitBytes = null;
                    byte[]? progressBytes = null;
                    long sectionStartBytes;

                    lock (_sync)
                    {
                        sectionStartBytes = _committedBytes;
                        var buffered = _activeBuffer.Length;
                        if (buffered >= maxSectionBytes)
                        {
                            var all = _activeBuffer.ToArray();
                            commitBytes = new byte[maxSectionBytes];
                            Buffer.BlockCopy(all, 0, commitBytes, 0, maxSectionBytes);

                            var remaining = all.Length - maxSectionBytes;
                            _activeBuffer.Dispose();
                            _activeBuffer = new MemoryStream();
                            if (remaining > 0)
                            {
                                _activeBuffer.Write(all, maxSectionBytes, remaining);
                            }

                            _committedBytes += maxSectionBytes;
                            lastProgressLength = 0;
                            lastProgressUtc = DateTime.UtcNow;
                        }
                        else if (snapshotInterval > TimeSpan.Zero &&
                            buffered >= minUploadBytes &&
                            buffered - lastProgressLength >= minUploadBytes &&
                            DateTime.UtcNow - lastProgressUtc >= snapshotInterval)
                        {
                            progressBytes = _activeBuffer.ToArray();
                            lastProgressLength = progressBytes.Length;
                            lastProgressUtc = DateTime.UtcNow;
                        }
                    }

                    if (commitBytes != null)
                    {
                        await ProcessSectionAsync(
                            commitBytes,
                            sectionStartBytes,
                            isCommit: true,
                            isSessionFinal: false,
                            onTranscriptUpdated,
                            cancellationToken).ConfigureAwait(false);
                    }
                    else if (progressBytes != null)
                    {
                        await ProcessSectionAsync(
                            progressBytes,
                            sectionStartBytes,
                            isCommit: false,
                            isSessionFinal: false,
                            onTranscriptUpdated,
                            cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                try
                {
                    await _hardwareAccess.StopRecordingAudio().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logAction(LogLevel.Warn, $"Error stopping microphone in GoogleHttpLiveTranscriber: {ex.Message}");
                }

                // Flush remaining unconfirmed audio as the final section using CancellationToken.None so stop never drops tail speech.
                byte[] remainingBytes;
                long finalStartBytes;
                lock (_sync)
                {
                    finalStartBytes = _committedBytes;
                    remainingBytes = _activeBuffer.ToArray();
                    _activeBuffer.Dispose();
                    _activeBuffer = new MemoryStream();
                    _committedBytes += remainingBytes.Length;
                }

                if (remainingBytes.Length >= 2)
                {
                    try
                    {
                        await ProcessSectionAsync(
                            remainingBytes,
                            finalStartBytes,
                            isCommit: true,
                            isSessionFinal: true,
                            onTranscriptUpdated,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logAction(LogLevel.Error, $"Failed to finalize tail audio in GoogleHttpLiveTranscriber: {ex.Message}");
                        EmitFinalSnapshot(finalStartBytes + remainingBytes.Length);
                    }
                }
                else
                {
                    EmitFinalSnapshot(finalStartBytes);
                }

                lock (_sync)
                {
                    _isRunning = false;
                    _runCts?.Dispose();
                    _runCts = null;
                    _runTask = null;
                }
            }
        }

        private async Task ProcessSectionAsync(
            byte[] pcmBytes,
            long sectionStartBytes,
            bool isCommit,
            bool isSessionFinal,
            Action<string> onTranscriptUpdated,
            CancellationToken cancellationToken)
        {
            var wav = GoogleWavUtilities.EncodePcm16ToWav(pcmBytes, SampleRate, channels: 1);
            var sectionOffset = TimeSpan.FromSeconds((double)sectionStartBytes / BytesPerSecond);
            var sectionDuration = TimeSpan.FromSeconds((double)pcmBytes.Length / BytesPerSecond);

            var result = await _client.TranscribeAsync(wav, "audio/wav", Options.Settings, cancellationToken).ConfigureAwait(false);

            if (result.Usage is { HasUsage: true })
            {
                SafeInvoke(() => OnUsageReceived?.Invoke(result.Usage));
            }

            if (!isCommit)
            {
                var progressScopeId = $"{_sessionScopeId}/progress-{Interlocked.Read(ref _snapshotRevision) + 1}";
                var progressSegments = GoogleTranscriptionClient.ShiftAndAnnotateSegments(
                    result.Transcript.Segments,
                    sectionOffset,
                    progressScopeId,
                    sessionScopeId: null,
                    speakerMap: null);

                var progressTranscript = new StructuredTranscript
                {
                    ProviderId = "google",
                    ModelId = result.ModelVersion ?? Options.Settings.GetModelId(),
                    Text = result.Text,
                    Language = result.Language ?? _primaryLanguage,
                    Duration = sectionDuration,
                    IsFinal = false,
                    IsSpeechFinal = false,
                    SnapshotRevision = Interlocked.Read(ref _snapshotRevision) + 1,
                    IsSnapshotComplete = false,
                    IsSessionFinal = false,
                    AudioStart = sectionOffset,
                    AudioEnd = sectionOffset + sectionDuration,
                    Segments = progressSegments
                };

                SafeInvoke(() => OnStructuredTranscriptionProgress?.Invoke(progressTranscript));
                if (!string.IsNullOrWhiteSpace(result.Text))
                {
                    SafeInvoke(() => onTranscriptUpdated(result.Text));
                }
                return;
            }

            var revision = Interlocked.Increment(ref _snapshotRevision);
            Dictionary<string, string>? speakerMap = null;
            if (_speakerTracker != null && result.Transcript.Segments.Count > 0)
            {
                var mono = GoogleWavUtilities.ExtractMonoPcm16Samples(pcmBytes, channels: 1);
                speakerMap = _speakerTracker.ResolveChunkSpeakers(mono, SampleRate, result.Transcript.Segments);
            }

            var requestScopeId = $"{_sessionScopeId}/{revision}";
            var shiftedSegments = GoogleTranscriptionClient.ShiftAndAnnotateSegments(
                result.Transcript.Segments,
                sectionOffset,
                requestScopeId,
                _speakerTracker?.SessionScopeId,
                speakerMap);

            StructuredTranscript cumulative;
            lock (_sync)
            {
                if (_primaryLanguage == null && !string.IsNullOrWhiteSpace(result.Language))
                    _primaryLanguage = result.Language;

                _confirmedSegments.AddRange(shiftedSegments);
                if (!string.IsNullOrWhiteSpace(result.Text))
                {
                    if (_confirmedText.Length > 0)
                        _confirmedText.Append(' ');
                    _confirmedText.Append(result.Text);
                }

                var totalDuration = sectionOffset + sectionDuration;
                cumulative = new StructuredTranscript
                {
                    ProviderId = "google",
                    ModelId = result.ModelVersion ?? Options.Settings.GetModelId(),
                    Text = _confirmedText.ToString(),
                    Language = result.Language ?? _primaryLanguage,
                    Duration = totalDuration,
                    IsFinal = true,
                    IsSpeechFinal = true,
                    SnapshotRevision = revision,
                    IsSnapshotComplete = true,
                    IsSessionFinal = isSessionFinal,
                    AudioStart = TimeSpan.Zero,
                    AudioEnd = totalDuration,
                    Segments = _confirmedSegments.ToArray()
                };
                _latestStructuredTranscript = cumulative;
            }

            SafeInvoke(() => OnStructuredTranscriptionReceived?.Invoke(cumulative));
            SafeInvoke(() => onTranscriptUpdated(cumulative.ToSpeakerLabeledText()));
        }

        private void EmitFinalSnapshot(long totalBytes)
        {
            StructuredTranscript finalTranscript;
            lock (_sync)
            {
                var totalDuration = TimeSpan.FromSeconds((double)totalBytes / BytesPerSecond);
                finalTranscript = new StructuredTranscript
                {
                    ProviderId = "google",
                    ModelId = Options.Settings.GetModelId(),
                    Text = _confirmedText.ToString(),
                    Language = _primaryLanguage,
                    Duration = totalDuration,
                    IsFinal = true,
                    IsSpeechFinal = true,
                    SnapshotRevision = Interlocked.Read(ref _snapshotRevision),
                    IsSnapshotComplete = true,
                    IsSessionFinal = true,
                    AudioStart = TimeSpan.Zero,
                    AudioEnd = totalDuration,
                    Segments = _confirmedSegments.ToArray()
                };
                _latestStructuredTranscript = finalTranscript;
            }

            SafeInvoke(() => OnStructuredTranscriptionReceived?.Invoke(finalTranscript));
        }

        private void OnAudioReceived(object sender, MicrophoneAudioReceivedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.Base64EncodedPcm16Audio))
                return;

            try
            {
                var bytes = Convert.FromBase64String(e.Base64EncodedPcm16Audio);
                if (bytes.Length == 0)
                    return;

                lock (_sync)
                {
                    if (!_isRunning)
                        return;
                    _activeBuffer.Write(bytes, 0, bytes.Length);
                }

                SignalAudioReady();
            }
            catch (Exception ex)
            {
                _logAction(LogLevel.Warn, $"Dropped invalid audio chunk in GoogleHttpLiveTranscriber: {ex.Message}");
            }
        }

        private void SignalAudioReady()
        {
            try
            {
                if (_audioSignal.CurrentCount == 0)
                    _audioSignal.Release();
            }
            catch (SemaphoreFullException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private static void ValidateOptions(GoogleHttpLiveTranscriptionOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(options.Settings);

            if (options.MaxSectionDuration <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(options), "MaxSectionDuration must be positive.");

            if (options.Settings.Diarization && options.MaxSectionDuration > TimeSpan.FromMinutes(15))
                throw new ArgumentOutOfRangeException(nameof(options), "MaxSectionDuration must not exceed 15 minutes when Diarization is enabled.");
        }

        private void SafeInvoke(Action action)
        {
            try { action(); }
            catch (Exception ex) { _logAction(LogLevel.Warn, $"Callback error in GoogleHttpLiveTranscriber: {ex.Message}"); }
        }

        public async ValueTask DisposeAsync()
        {
            if (_isDisposed)
                return;

            await StopAsync().ConfigureAwait(false);
            lock (_sync)
            {
                _activeBuffer.Dispose();
            }
            _audioSignal.Dispose();
            if (_ownsClient)
            {
                _client.Dispose();
            }
            _isDisposed = true;
        }
    }
}
