using System;
using System.Collections.Generic;
using Ai.Tlbx.VoiceAssistant.Interfaces;
using Ai.Tlbx.VoiceAssistant.Models;

namespace Ai.Tlbx.VoiceAssistant.Provider.Google.Models
{
    /// <summary>
    /// Google Gemini-specific voice assistant settings that control model behavior and configuration.
    /// </summary>
    public class GoogleVoiceSettings : IVoiceSettings
    {
        /// <summary>Default Gemini Developer API (AI Studio) WebSocket endpoint.</summary>
        public const string AiStudioEndpoint = "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";

        /// <summary>Routing and authentication, read on each request or reconnect.</summary>
        public ProviderEndpointOptions Connection { get; set; } = new(AiStudioEndpoint) { AuthenticationHeaderName = null, ApiKeyQueryParameter = "key" };

        /// <summary>Exact gateway model/deployment ID. Null uses the built-in model; the enum still selects protocol capabilities.</summary>
        public string? ModelId { get; set; }
        public string GetModelId() => string.IsNullOrWhiteSpace(ModelId) ? Model.ToApiString() : ModelId;

        /// <summary>Builds the Vertex AI BidiGenerateContent WebSocket endpoint for the specified location (default: "global").</summary>
        public static string GetVertexAiEndpoint(string location = "global")
        {
            if (string.IsNullOrWhiteSpace(location))
                throw new ArgumentException("Vertex AI location must be provided.", nameof(location));

            var normalized = location.Trim();
            return string.Equals(normalized, "global", StringComparison.OrdinalIgnoreCase)
                ? "wss://aiplatform.googleapis.com/ws/google.cloud.aiplatform.v1beta1.LlmBidiService/BidiGenerateContent"
                : $"wss://{normalized}-aiplatform.googleapis.com/ws/google.cloud.aiplatform.v1beta1.LlmBidiService/BidiGenerateContent";
        }

        /// <summary>Builds the fully qualified Vertex AI publisher model resource path for the specified project, model, and location.</summary>
        public static string GetVertexAiModelId(string projectId, GoogleModel model, string location = "global") =>
            GetVertexAiModelId(projectId, model.ToApiString(), location);

        /// <summary>Builds the fully qualified Vertex AI publisher model resource path for the specified project, model name, and location.</summary>
        public static string GetVertexAiModelId(string projectId, string modelName, string location = "global")
        {
            if (string.IsNullOrWhiteSpace(projectId))
                throw new ArgumentException("Vertex AI project ID must be provided.", nameof(projectId));
            if (string.IsNullOrWhiteSpace(location))
                throw new ArgumentException("Vertex AI location must be provided.", nameof(location));
            if (string.IsNullOrWhiteSpace(modelName))
                throw new ArgumentException("Vertex AI model name must be provided.", nameof(modelName));

            var trimmedModel = modelName.Trim();
            if (trimmedModel.StartsWith("projects/", StringComparison.OrdinalIgnoreCase))
                return trimmedModel;

            if (trimmedModel.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                trimmedModel = trimmedModel["models/".Length..];

            return $"projects/{projectId.Trim()}/locations/{location.Trim()}/publishers/google/models/{trimmedModel}";
        }

        /// <summary>
        /// Configures this settings instance for Google AI Studio (Gemini Developer API) with API key authentication.
        /// </summary>
        public GoogleVoiceSettings UseAiStudio(string? apiKey = null)
        {
            Connection = new ProviderEndpointOptions(AiStudioEndpoint)
            {
                ApiKey = apiKey,
                AuthenticationHeaderName = null,
                ApiKeyQueryParameter = "key"
            };
            if (!string.IsNullOrWhiteSpace(ModelId) &&
                ModelId.StartsWith("projects/", StringComparison.OrdinalIgnoreCase))
            {
                ModelId = null;
            }
            return this;
        }

        /// <summary>
        /// Configures this settings instance for Vertex AI with OAuth2 Bearer authentication and the Vertex AI model resource path.
        /// </summary>
        public GoogleVoiceSettings UseVertexAi(
            string projectId,
            string location = "global",
            string? accessToken = null,
            string? modelName = null)
        {
            Connection = new ProviderEndpointOptions(GetVertexAiEndpoint(location))
            {
                ApiKey = accessToken,
                AuthenticationHeaderName = "Authorization",
                AuthenticationScheme = "Bearer",
                ApiKeyQueryParameter = null
            };
            ModelId = GetVertexAiModelId(projectId, modelName ?? Model.ToApiString(), location);
            return this;
        }

        /// <summary>
        /// Returns true when the configured endpoint or model ID targets Google Vertex AI rather than AI Studio.
        /// </summary>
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

                if (uri.AbsolutePath.Contains("google.cloud.aiplatform.", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            var modelId = GetModelId();
            return modelId.StartsWith("projects/", StringComparison.OrdinalIgnoreCase) &&
                modelId.Contains("/locations/", StringComparison.OrdinalIgnoreCase) &&
                modelId.Contains("/publishers/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Instructions for the AI assistant's behavior and personality.
        /// </summary>
        public string Instructions { get; set; } = "You are a helpful assistant.";

        /// <summary>
        /// List of tools available to the AI assistant.
        /// </summary>
        public List<IVoiceTool> Tools { get; set; } = new();

        /// <summary>
        /// The speed of the AI model's spoken response.
        /// WARNING: Google's Live API does not support speech rate control.
        /// This property exists only for IVoiceSettings interface compatibility.
        /// To influence speech pace, include instructions like "speak slowly" in your prompt.
        /// </summary>
        public double TalkingSpeed { get; set; } = 1.0;

        /// <summary>
        /// The Google Gemini model to use for the conversation.
        /// </summary>
        public GoogleModel Model { get; set; } = GoogleModel.Gemini4Live;

        /// <summary>
        /// Shared thinking configuration.
        /// Gemini 4 Live supports minimal (fast default), low, medium, and high levels; Gemini 2.5 Live uses token budgets.
        /// Unsupported providers can ignore this object safely.
        /// </summary>
        public SessionThinkingConfig Thinking { get; set; } = new();

        /// <summary>
        /// The voice to use for AI responses.
        /// </summary>
        public GoogleVoice Voice { get; set; } = GoogleVoice.Aoede;

        /// <summary>
        /// Optional raw voice identifier for Gemini 4 Live / Live Translate extended preset voices (2,000+ voices),
        /// replicated <c>voice_...</c> IDs, or stateless <c>voicekey_...</c> values.
        /// When set, sent via <c>speechConfig.voiceConfig.voice</c> instead of <see cref="Voice"/>.
        /// </summary>
        public string? VoiceId { get; set; }

        /// <summary>
        /// Enables proactive audio so the model can decide when to speak or remain silent.
        /// </summary>
        public bool ProactiveAudio { get; set; }

        /// <summary>
        /// Enables Proactive Video on <see cref="GoogleModel.Gemini4Live"/> so the model can speak unprompted when a camera or screen feed changes.
        /// </summary>
        public bool ProactiveVideo { get; set; }

        /// <summary>
        /// The language code for speech input and output (BCP-47 format).
        /// Examples: "en-US" (English), "de-DE" (German), "fr-FR" (French), "ja-JP" (Japanese)
        /// If not set, Google will attempt automatic language detection.
        /// </summary>
        public string? LanguageCode { get; set; } = null;

        /// <summary>
        /// Voice Activity Detection settings for turn detection and interruption handling.
        /// </summary>
        public VoiceActivityDetection VoiceActivityDetection { get; set; } = new();

        /// <summary>
        /// Input PCM sample rate sent to Google Live API.
        /// Defaults to 16 kHz (<see cref="AudioSampleRate.Rate16000"/>).
        /// <see cref="GoogleModel.GeminiTranscribeLive1"/> also supports 8 kHz telephony audio (<see cref="AudioSampleRate.Rate8000"/>).
        /// </summary>
        public AudioSampleRate InputSampleRate { get; set; } = AudioSampleRate.Rate16000;

        /// <summary>
        /// Audio transcription configuration for input and output audio.
        /// </summary>
        public AudioTranscriptionConfig TranscriptionConfig { get; set; } = new();

        /// <summary>
        /// Live speech-to-speech translation configuration for <see cref="GoogleModel.Gemini4LiveTranslate"/> and <see cref="GoogleModel.Gemini35LiveTranslatePreview"/>.
        /// </summary>
        public GoogleTranslationConfig? TranslationConfig { get; set; }

        /// <summary>
        /// The response modality to use.
        /// Note: Google requires setting AUDIO or TEXT explicitly - cannot have both simultaneously.
        /// </summary>
        public string ResponseModality { get; set; } = "AUDIO";

        /// <summary>
        /// Maximum number of tokens for the response.
        /// If null, uses model's default limit.
        /// </summary>
        public int? MaxTokens { get; set; }

        /// <summary>
        /// Controls automatic context window compression when token limit is approached.
        /// If true, uses sliding window strategy to manage context.
        /// </summary>
        public bool AutomaticContextCompression { get; set; } = true;

        /// <summary>
        /// Optional token count that triggers context compression. Null uses Google's recommended
        /// default of 80 percent of the model context window.
        /// </summary>
        public long? ContextCompressionTriggerTokens { get; set; }

        /// <summary>
        /// Enables session resumption across Google's periodic WebSocket resets.
        /// </summary>
        public bool EnableSessionResumption { get; set; } = true;

        /// <summary>
        /// Latest resumable session handle. It is updated by the provider and reused by ConnectAsync.
        /// Handles remain valid for up to two hours after session termination.
        /// </summary>
        public string? SessionResumptionHandle { get; set; }

        /// <summary>
        /// Temperature for generation (0.0 to 2.0).
        /// Higher values make output more random, lower values more deterministic.
        /// </summary>
        public double Temperature { get; set; } = 1.0;

        /// <summary>
        /// Top-P (nucleus sampling) parameter (0.0 to 1.0).
        /// Controls diversity via nucleus sampling.
        /// </summary>
        public double TopP { get; set; } = 0.95;

        /// <summary>
        /// Top-K parameter for token sampling.
        /// If set, limits sampling to top K tokens.
        /// </summary>
        public int? TopK { get; set; }

        public NoiseReductionMode NoiseReduction { get; set; } = NoiseReductionMode.FarField;

        /// <summary>
        /// Google Live models currently ignore provider-neutral reasoning effort.
        /// Use <see cref="Thinking"/> for Google-specific thinking controls.
        /// </summary>
        public SessionReasoningEffort? ReasoningEffort { get; set; }

        /// <summary>
        /// Google Live models currently ignore provider-neutral tool-call preamble policy.
        /// </summary>
        public ToolCallPreambleMode ToolCallPreambleMode { get; set; } = ToolCallPreambleMode.ProviderDefault;
    }

    /// <summary>
    /// Translation settings for <see cref="GoogleModel.Gemini4LiveTranslate"/> and <see cref="GoogleModel.Gemini35LiveTranslatePreview"/>.
    /// </summary>
    public sealed class GoogleTranslationConfig
    {
        /// <summary>Target language code (e.g., "en", "de", "es").</summary>
        public string TargetLanguageCode { get; set; } = string.Empty;

        /// <summary>Optional flag controlling whether speech already in the target language is echoed.</summary>
        public bool? EchoTargetLanguage { get; set; }

        /// <summary>
        /// On <see cref="GoogleModel.Gemini4LiveTranslate"/>, omits <c>speechConfig</c> when true (and no <see cref="GoogleVoiceSettings.VoiceId"/> is set)
        /// so Google's instant voice replication mirrors each speaker's tone and pitch.
        /// Set to false to force the fixed preset <see cref="GoogleVoiceSettings.Voice"/>.
        /// </summary>
        public bool UseInstantVoiceReplication { get; set; } = true;

        /// <summary>Optional translation-guidance system instruction for <see cref="GoogleModel.Gemini4LiveTranslate"/>.</summary>
        public string? Instructions { get; set; }
    }
}
