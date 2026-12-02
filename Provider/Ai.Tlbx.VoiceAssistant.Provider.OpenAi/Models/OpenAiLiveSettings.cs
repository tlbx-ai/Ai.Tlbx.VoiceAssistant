using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Ai.Tlbx.VoiceAssistant.Interfaces;
using Ai.Tlbx.VoiceAssistant.Models;

namespace Ai.Tlbx.VoiceAssistant.Provider.OpenAi.Models;

/// <summary>GPT-Live configuration. This uses /v1/live/sessions, not the Realtime API.</summary>
public sealed class OpenAiLiveSettings : IVoiceSettings
{
    public string ModelId { get; set; } = "gpt-live-1.1";
    public string Instructions { get; set; } = "Be concise and helpful. Delegate tasks that need tools or reasoning to the backend.";
    /// <summary>Built-in voice. Use GetAvailableVoices() for the selected model; validation runs before a connection is created.</summary>
    public OpenAiVoice Voice { get; set; } = OpenAiVoice.Marin;
    /// <summary>Canonical Live model for an unknown gateway alias; never overrides a known model.</summary>
    public string? VoiceModelId { get; set; }
    public string GetVoiceModelId() => OpenAiVoiceCatalog.ResolveModel(ModelId, VoiceModelId, OpenAiVoiceApi.Live);
    public IReadOnlyList<OpenAiVoiceInfo> GetAvailableVoices() => OpenAiVoiceCatalog.GetVoices(GetVoiceModelId());
    public void ValidateVoice() => OpenAiVoiceCatalog.Validate(GetVoiceModelId(), Voice);
    public bool Store { get; set; }
    /// <summary>Completed stored source session to fork. Requires the source project's storage policy.
    /// Model, voice, instructions and history are inherited; only Store and Responses settings override the source.
    /// Configure the same delegation mode and local tools as the source. Never replay unfinished actions.</summary>
    public string? ForkFromSessionId { get; set; }
    public ProviderEndpointOptions Connection { get; set; } = new("wss://api.openai.com/v1/live/sessions");
    /// <summary>Null selects client delegation. Otherwise this is the Live-supported Responses configuration
    /// (model, instructions, tools, reasoning, text, tool_choice, parallel_tool_calls, max_output_tokens, service_tier).</summary>
    public JsonObject? Responses { get; set; }
    /// <summary>Optional library-owned client backend for large tool results. Requires Responses=null.
    /// Null preserves the existing managed Responses or application-owned client mode.</summary>
    public OpenAiLiveClientBackendOptions? ClientBackend { get; set; }
    /// <summary>In library-owned client mode, append registered tool names and descriptions to the
    /// Live instructions so speech can route natural requests to the backend. No schemas or results
    /// are included. Disable when supplying your own complete capability/delegation instructions.</summary>
    public bool AppendClientBackendToolInstructions { get; set; } = true;
    /// <summary>Prior text messages included in session.start, at most 128 messages / 8192 tokens.</summary>
    public List<ChatMessage> InitialHistory { get; set; } = new();
    /// <summary>Local functions for Responses delegation. They execute only when explicitly registered.</summary>
    public List<IVoiceTool> Tools { get; set; } = new();
    public TimeSpan ConnectionTimeout { get; set; } = TimeSpan.FromSeconds(20);
    public TimeSpan CloseTimeout { get; set; } = TimeSpan.FromSeconds(15);
    // These inherited controls do not exist in the Live speech protocol; non-default speech controls are rejected.
    public double TalkingSpeed { get; set; } = 1;
    public NoiseReductionMode NoiseReduction { get; set; }
    public SessionReasoningEffort? ReasoningEffort { get; set; }
    public ToolCallPreambleMode ToolCallPreambleMode { get; set; }
    public SessionThinkingConfig Thinking { get; set; } = new();
}

/// <summary>An original transcript fragment; its interval is not an authoritative speech turn.</summary>
public sealed record OpenAiLiveTranscriptDelta(string Role, string Delta, double StartMs, double EndMs);

/// <summary>Delegation metadata. Task text must be assembled from transcripts and application state.</summary>
public sealed record OpenAiLiveDelegation(string Id, string Target, double OffsetMs, string? ResponseId);

/// <summary>Public WebRTC handshake result. Contains no API key or server configuration.</summary>
public sealed record OpenAiLiveWebRtcSession(string SessionId, string Sdp);
