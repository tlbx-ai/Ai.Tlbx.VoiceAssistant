using System;
using System.Collections.Generic;

namespace Ai.Tlbx.VoiceAssistant.Provider.Google.Models
{
    /// <summary>
    /// Transcription output mode for Google Gemini Transcribe models.
    /// </summary>
    public enum GoogleTranscriptionMode
    {
        /// <summary>Exact word-for-word transcription (default).</summary>
        Verbatim,

        /// <summary>Removes disfluencies/filler words, applies light cleanup and structural formatting, and supports optional source text editing.</summary>
        Smart
    }

    /// <summary>
    /// Extension methods for <see cref="GoogleTranscriptionMode"/>.
    /// </summary>
    public static class GoogleTranscriptionModeExtensions
    {
        public static string ToApiString(this GoogleTranscriptionMode mode) => mode switch
        {
            GoogleTranscriptionMode.Verbatim => "VERBATIM",
            GoogleTranscriptionMode.Smart => "SMART",
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported transcription mode.")
        };
    }

    /// <summary>
    /// Configuration for audio transcription in Google Gemini Live API.
    /// </summary>
    public class AudioTranscriptionConfig
    {
        /// <summary>
        /// Maximum number of custom vocabulary terms supported by Gemini Transcribe models.
        /// </summary>
        public const int MaxCustomVocabularyTerms = 1000;

        /// <summary>
        /// Whether to enable transcription of input audio (user speech).
        /// </summary>
        public bool EnableInputTranscription { get; set; } = true;

        /// <summary>
        /// Whether to enable transcription of output audio (model speech).
        /// </summary>
        public bool EnableOutputTranscription { get; set; } = true;

        /// <summary>
        /// Optional BCP-47 language codes for streaming transcription models such as <see cref="GoogleModel.GeminiTranscribeLive1"/> and <see cref="GoogleModel.Gemini35TranscribeLive"/>.
        /// Omit or leave empty for automatic language detection.
        /// </summary>
        public List<string>? LanguageCodes { get; set; }

        /// <summary>
        /// Optional domain vocabulary terms (up to 1,000) for biasing streaming transcription models such as <see cref="GoogleModel.GeminiTranscribeLive1"/> and <see cref="GoogleModel.Gemini35TranscribeLive"/>.
        /// </summary>
        public List<string>? CustomVocabulary { get; set; }

        /// <summary>
        /// Optional transcription mode (<see cref="GoogleTranscriptionMode.Verbatim"/> or <see cref="GoogleTranscriptionMode.Smart"/>).
        /// </summary>
        public GoogleTranscriptionMode? Mode { get; set; }

        /// <summary>
        /// Optional source text (up to 64 KB) for voice editing/reformatting when <see cref="Mode"/> is <see cref="GoogleTranscriptionMode.Smart"/>.
        /// </summary>
        public string? SourceText { get; set; }

        /// <summary>
        /// Optional flag to request word-level timestamps when supported by the selected model.
        /// </summary>
        public bool? WordTimestamps { get; set; }

        /// <summary>
        /// Optional flag to request speaker diarization when supported by the selected model.
        /// </summary>
        public bool? Diarization { get; set; }
    }
}
