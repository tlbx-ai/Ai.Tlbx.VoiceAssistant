using Ai.Tlbx.VoiceAssistant.Interfaces;
using Ai.Tlbx.VoiceAssistant.Models;

namespace Ai.Tlbx.VoiceAssistant.Provider.Mistral;

/// <summary>
/// Settings for Mistral's WebSocket realtime transcription API
/// (<c>wss://api.mistral.ai/v1/audio/transcriptions/realtime</c>).
/// </summary>
public sealed class MistralRealtimeTranscriptionSettings : IVoiceSettings
{
    public const string DefaultModelId = "voxtral-mini-transcribe-realtime-3-0";

    /// <summary>Routing and authentication, read on each request or reconnect.</summary>
    public ProviderEndpointOptions Connection { get; set; } = new("wss://api.mistral.ai/v1/audio/transcriptions/realtime");

    /// <summary>Realtime transcription model ID sent as the <c>model</c> query parameter.</summary>
    public string ModelId { get; set; } = DefaultModelId;

    /// <summary>Optional ISO-639-1 language hint (e.g. "de", "en").</summary>
    public string? Language { get; set; }

    /// <summary>Optional streaming delay target in milliseconds.</summary>
    public int? TargetStreamingDelayMs { get; set; }

    // IVoiceSettings compatibility: realtime STT does not generate speech or invoke tools.
    public string Instructions { get; set; } = string.Empty;
    public List<IVoiceTool> Tools { get; set; } = new();
    public double TalkingSpeed { get; set; } = 1.0;
    public NoiseReductionMode NoiseReduction { get; set; }
    public SessionReasoningEffort? ReasoningEffort { get; set; }
    public ToolCallPreambleMode ToolCallPreambleMode { get; set; }
    public SessionThinkingConfig Thinking { get; set; } = new();
}
