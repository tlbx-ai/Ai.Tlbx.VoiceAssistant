using System.Collections.Generic;

namespace Ai.Tlbx.VoiceAssistant.Provider.Google.Models
{
    /// <summary>
    /// Configuration for audio transcription in Google Gemini Live API.
    /// </summary>
    public class AudioTranscriptionConfig
    {
        /// <summary>
        /// Whether to enable transcription of input audio (user speech).
        /// </summary>
        public bool EnableInputTranscription { get; set; } = true;

        /// <summary>
        /// Whether to enable transcription of output audio (model speech).
        /// </summary>
        public bool EnableOutputTranscription { get; set; } = true;

        /// <summary>
        /// Optional BCP-47 language codes for streaming transcription models such as <see cref="GoogleModel.Gemini35TranscribeLive"/>.
        /// </summary>
        public List<string>? LanguageCodes { get; set; }

        /// <summary>
        /// Optional domain vocabulary terms (up to 1,000) for biasing streaming transcription models such as <see cref="GoogleModel.Gemini35TranscribeLive"/>.
        /// </summary>
        public List<string>? CustomVocabulary { get; set; }
    }
}
