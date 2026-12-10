using Ai.Tlbx.VoiceAssistant.Models;

namespace Ai.Tlbx.VoiceAssistant.Provider.Google.Models
{
    /// <summary>
    /// Result of a batch audio transcription request against Google Gemini Transcribe models.
    /// Wraps the provider-neutral <see cref="StructuredTranscript"/> along with metering and response metadata.
    /// </summary>
    public sealed class GoogleTranscriptionResult
    {
        /// <summary>Structured transcript with native speaker labels, word-level timestamps, and detected language.</summary>
        public StructuredTranscript Transcript { get; init; } = new();

        /// <summary>Provider-reported token usage mapped to the toolkit's <see cref="UsageReport"/> contract.</summary>
        public UsageReport? Usage { get; init; }

        /// <summary>Model version reported by Google (e.g. <c>gemini-transcribe-1</c>).</summary>
        public string? ModelVersion { get; init; }

        /// <summary>Provider response identifier.</summary>
        public string? ResponseId { get; init; }

        /// <summary>Candidate finish reason (e.g. <c>STOP</c>).</summary>
        public string? FinishReason { get; init; }

        /// <summary>Complete raw JSON response returned by Google for forward-compatible inspection.</summary>
        public string? RawResponseJson { get; init; }

        /// <summary>Full transcribed text.</summary>
        public string Text => Transcript.Text;

        /// <summary>Detected primary language code when reported by Google.</summary>
        public string? Language => Transcript.Language;
    }

    /// <summary>
    /// Reference to an audio file uploaded to the Google Gemini Files API.
    /// </summary>
    public sealed record GoogleUploadedFile(string Name, string Uri, string MimeType);
}
