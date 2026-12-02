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
        /// <summary>Routing and authentication, read on each request or reconnect.</summary>
        public ProviderEndpointOptions Connection { get; set; } = new("wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent") { AuthenticationHeaderName = null, ApiKeyQueryParameter = "key" };

        /// <summary>Exact gateway model/deployment ID. Null uses the built-in model; the enum still selects protocol capabilities.</summary>
        public string? ModelId { get; set; }
        public string GetModelId() => string.IsNullOrWhiteSpace(ModelId) ? Model.ToApiString() : ModelId;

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
