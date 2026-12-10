using System;

namespace Ai.Tlbx.VoiceAssistant.Provider.Google.Models
{
    /// <summary>
    /// Options for long-running (2–3+ hour) live microphone transcription over Google's
    /// <see cref="GoogleBatchTranscriptionModel.GeminiTranscribe1"/> HTTP API with automatic
    /// section rollovers below Google's 15-minute diarization limit.
    /// </summary>
    public sealed class GoogleHttpLiveTranscriptionOptions
    {
        /// <summary>
        /// Underlying batch transcription settings (model, connection/Vertex AI, language hints, custom vocabulary, diarization, mode).
        /// Defaults to <see cref="GoogleBatchTranscriptionModel.GeminiTranscribe1"/> with <c>Diarization = true</c> and <c>WordTimestamps = true</c>.
        /// </summary>
        public GoogleTranscriptionSettings Settings { get; set; } = new()
        {
            Model = GoogleBatchTranscriptionModel.GeminiTranscribe1,
            Diarization = true,
            WordTimestamps = true
        };

        /// <summary>
        /// Maximum audio duration per committed section before automatic rollover (must be &lt;= 15 minutes when diarization is enabled).
        /// Defaults to 14 minutes to stay safely below Google's 15-minute diarization limit during multi-hour sessions.
        /// Set shorter values (e.g. 20–60 seconds) for more frequent finalized diarized commits.
        /// </summary>
        public TimeSpan MaxSectionDuration { get; set; } = TimeSpan.FromMinutes(14);

        /// <summary>
        /// Optional periodic progress snapshot interval while a section is actively recording.
        /// Set to <see cref="TimeSpan.Zero"/> to disable intermediate progress uploads and only upload on section rollovers and stop.
        /// Defaults to 8 seconds.
        /// </summary>
        public TimeSpan SnapshotInterval { get; set; } = TimeSpan.FromSeconds(8);

        /// <summary>
        /// Minimum new audio duration required before triggering an intermediate progress upload.
        /// Defaults to 1.5 seconds.
        /// </summary>
        public TimeSpan MinimumUploadDuration { get; set; } = TimeSpan.FromMilliseconds(1500);
    }
}
