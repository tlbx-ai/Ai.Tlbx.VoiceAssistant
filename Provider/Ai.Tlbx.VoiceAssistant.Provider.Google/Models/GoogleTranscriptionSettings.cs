using System;
using System.Collections.Generic;
using Ai.Tlbx.VoiceAssistant.Models;

namespace Ai.Tlbx.VoiceAssistant.Provider.Google.Models
{
    /// <summary>
    /// Settings for batch/prerecorded audio transcription using Google Gemini Transcribe models
    /// such as <see cref="GoogleBatchTranscriptionModel.GeminiTranscribe1"/>.
    /// </summary>
    public sealed class GoogleTranscriptionSettings
    {
        /// <summary>Default Google AI Studio (Gemini Developer API) REST base endpoint.</summary>
        public const string AiStudioBaseEndpoint = "https://generativelanguage.googleapis.com/v1beta";

        /// <summary>Default Google AI Studio resumable Files API upload endpoint.</summary>
        public const string AiStudioUploadEndpoint = "https://generativelanguage.googleapis.com/upload/v1beta/files";

        /// <summary>Routing and authentication, read on each request.</summary>
        public ProviderEndpointOptions Connection { get; set; } = new(AiStudioBaseEndpoint)
        {
            AuthenticationHeaderName = "x-goog-api-key",
            AuthenticationScheme = null,
            ApiKeyQueryParameter = null
        };

        /// <summary>Batch transcription model to use. Defaults to <see cref="GoogleBatchTranscriptionModel.GeminiTranscribe1"/>.</summary>
        public GoogleBatchTranscriptionModel Model { get; set; } = GoogleBatchTranscriptionModel.GeminiTranscribe1;

        /// <summary>Exact model or Vertex AI publisher resource ID. Null uses <see cref="Model"/>.</summary>
        public string? ModelId { get; set; }

        public string GetModelId() => string.IsNullOrWhiteSpace(ModelId) ? Model.ToApiString() : ModelId;

        /// <summary>Builds the Vertex AI REST base endpoint for the specified location (default: "global").</summary>
        public static string GetVertexAiBaseEndpoint(string location = "global")
        {
            if (string.IsNullOrWhiteSpace(location))
                throw new ArgumentException("Vertex AI location must be provided.", nameof(location));

            var normalized = location.Trim();
            return string.Equals(normalized, "global", StringComparison.OrdinalIgnoreCase)
                ? "https://aiplatform.googleapis.com/v1beta1"
                : $"https://{normalized}-aiplatform.googleapis.com/v1beta1";
        }

        /// <summary>Configures this settings instance for Google AI Studio (Gemini Developer API) with API key authentication.</summary>
        public GoogleTranscriptionSettings UseAiStudio(string? apiKey = null)
        {
            Connection = new ProviderEndpointOptions(AiStudioBaseEndpoint)
            {
                ApiKey = apiKey,
                AuthenticationHeaderName = "x-goog-api-key",
                AuthenticationScheme = null,
                ApiKeyQueryParameter = null
            };
            if (!string.IsNullOrWhiteSpace(ModelId) &&
                ModelId.StartsWith("projects/", StringComparison.OrdinalIgnoreCase))
            {
                ModelId = null;
            }
            return this;
        }

        /// <summary>Configures this settings instance for Google Vertex AI with OAuth2 Bearer authentication.</summary>
        public GoogleTranscriptionSettings UseVertexAi(
            string projectId,
            string location = "global",
            string? accessToken = null,
            string? modelName = null)
        {
            Connection = new ProviderEndpointOptions(GetVertexAiBaseEndpoint(location))
            {
                ApiKey = accessToken,
                AuthenticationHeaderName = "Authorization",
                AuthenticationScheme = "Bearer",
                ApiKeyQueryParameter = null
            };
            ModelId = GoogleVoiceSettings.GetVertexAiModelId(projectId, modelName ?? Model.ToApiString(), location);
            return this;
        }

        /// <summary>Returns true when the configured endpoint or model ID targets Google Vertex AI rather than AI Studio.</summary>
        public bool IsVertexAiTarget()
        {
            if (Uri.TryCreate(Connection.Endpoint, UriKind.Absolute, out var uri))
            {
                var host = uri.Host;
                if (host.Equals("aiplatform.googleapis.com", StringComparison.OrdinalIgnoreCase) ||
                    host.EndsWith("-aiplatform.googleapis.com", StringComparison.OrdinalIgnoreCase) ||
                    host.EndsWith(".aiplatform.googleapis.com", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            var modelId = GetModelId();
            return modelId.StartsWith("projects/", StringComparison.OrdinalIgnoreCase) &&
                modelId.Contains("/locations/", StringComparison.OrdinalIgnoreCase) &&
                modelId.Contains("/publishers/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Optional transcription mode (<see cref="GoogleTranscriptionMode.Verbatim"/> or <see cref="GoogleTranscriptionMode.Smart"/>).</summary>
        public GoogleTranscriptionMode? Mode { get; set; }

        /// <summary>Optional source text (up to 64 KB) for voice editing/reformatting when <see cref="Mode"/> is <see cref="GoogleTranscriptionMode.Smart"/>.</summary>
        public string? SourceText { get; set; }

        /// <summary>Optional BCP-47 language codes (e.g. "en-US", "de-DE"). Omit or leave empty for automatic language detection.</summary>
        public List<string>? LanguageCodes { get; set; }

        /// <summary>Optional domain vocabulary terms (up to 1,000) for speech biasing.</summary>
        public List<string>? CustomVocabulary { get; set; }

        private bool? _wordTimestamps;

        /// <summary>
        /// Requests force-aligned word-level timestamps (<c>startOffset</c>/<c>endOffset</c>).
        /// Defaults to true in <see cref="GoogleTranscriptionMode.Verbatim"/> mode and false in <see cref="GoogleTranscriptionMode.Smart"/> mode
        /// (Google's SMART mode is incompatible with word timestamps).
        /// </summary>
        public bool WordTimestamps
        {
            get => _wordTimestamps ?? (Mode != GoogleTranscriptionMode.Smart);
            set => _wordTimestamps = value;
        }

        /// <summary>
        /// Requests speaker diarization (up to 8 speakers; requires <see cref="GoogleTranscriptionMode.Verbatim"/> mode).
        /// Recordings longer than <see cref="DiarizationChunkDuration"/> (default 14 minutes) are transparently split and stitched across Google's 15-minute diarization limit.
        /// Defaults to false.
        /// </summary>
        public bool Diarization { get; set; }

        /// <summary>
        /// Maximum audio window sent per request when <see cref="Diarization"/> is enabled (must be &lt;= 15 minutes).
        /// Defaults to 14 minutes so 2–3+ hour recordings transparently roll over below Google's 15-minute diarization limit.
        /// </summary>
        public TimeSpan DiarizationChunkDuration { get; set; } = TimeSpan.FromMinutes(14);

        /// <summary>
        /// When true (default), computes independent cross-chunk <see cref="TranscriptSegment.SessionSpeakerId"/>
        /// annotations when long diarized recordings are split into multiple chunks.
        /// Native provider speaker labels (<c>spk:0</c>, <c>spk:1</c>, …) are never overwritten.
        /// </summary>
        public bool EnableSessionSpeakerAnnotations { get; set; } = true;

        /// <summary>
        /// Maximum file size in bytes sent inline via base64 before <see cref="GoogleTranscriptionClient.TranscribeFileAsync"/>
        /// switches to the Gemini Files API resumable upload (AI Studio only). Defaults to 15 MB.
        /// </summary>
        public long InlineAudioThresholdBytes { get; set; } = 15L * 1024 * 1024;

        /// <summary>
        /// When true (default), files uploaded automatically by <see cref="GoogleTranscriptionClient.TranscribeFileAsync"/>
        /// are deleted from the Gemini Files API after transcription finishes.
        /// </summary>
        public bool DeleteUploadedFileAfterTranscription { get; set; } = true;
    }
}
