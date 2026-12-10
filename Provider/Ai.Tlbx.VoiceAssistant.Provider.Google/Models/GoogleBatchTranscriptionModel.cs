using System;

namespace Ai.Tlbx.VoiceAssistant.Provider.Google.Models
{
    /// <summary>
    /// Supported Google Gemini batch/prerecorded audio transcription models (<c>generateContent</c>).
    /// </summary>
    public enum GoogleBatchTranscriptionModel
    {
        /// <summary>
        /// Production Gemini Transcribe 1 batch speech-to-text model
        /// (up to 8 hours per request, 93 languages, word-level timestamps, speaker diarization, custom vocabulary up to 1,000 terms, VERBATIM/SMART modes).
        /// </summary>
        GeminiTranscribe1 = 0,

        /// <summary>
        /// Previous Gemini 3.5 Transcribe batch speech-to-text model (prefer <see cref="GeminiTranscribe1"/>).
        /// </summary>
        Gemini35Transcribe = 1
    }

    /// <summary>
    /// Extension methods for <see cref="GoogleBatchTranscriptionModel"/>.
    /// </summary>
    public static class GoogleBatchTranscriptionModelExtensions
    {
        public static string ToApiString(this GoogleBatchTranscriptionModel model) => model switch
        {
            GoogleBatchTranscriptionModel.GeminiTranscribe1 => "models/gemini-transcribe-1",
            GoogleBatchTranscriptionModel.Gemini35Transcribe => "models/gemini-3.5-transcribe",
            _ => throw new ArgumentOutOfRangeException(nameof(model), model, "Unsupported batch transcription model.")
        };
    }
}
