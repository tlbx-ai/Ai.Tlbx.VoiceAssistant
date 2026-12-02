# Ai.Tlbx.VoiceAssistant.Provider.Google

Google Gemini Live API provider for the AI Voice Assistant Toolkit.

[![NuGet](https://img.shields.io/nuget/v/Ai.Tlbx.VoiceAssistant.Provider.Google.svg)](https://www.nuget.org/packages/Ai.Tlbx.VoiceAssistant.Provider.Google/)

## Installation

```bash
dotnet add package Ai.Tlbx.VoiceAssistant.Provider.Google
```

## Usage

### Google AI Studio (API Key)

```csharp
var provider = new GoogleVoiceProvider(apiKey); // or GOOGLE_API_KEY / GEMINI_API_KEY
var settings = new GoogleVoiceSettings
{
    Voice = GoogleVoice.Puck,
    Model = GoogleModel.Gemini4Live,
    Instructions = "You are a helpful assistant.",
    AutomaticContextCompression = true,
    EnableSessionResumption = true
};

var assistant = new VoiceAssistant(provider, audioHardware);
await assistant.StartAsync(settings);
```

### Google Vertex AI (OAuth2 Bearer Token)

```csharp
var provider = new GoogleVoiceProvider(); // no AI Studio API key required
var settings = new GoogleVoiceSettings
{
    Voice = GoogleVoice.Puck,
    Model = GoogleModel.Gemini4Live,
    Instructions = "You are a helpful assistant."
}.UseVertexAi(projectId: "my-gcp-project", location: "global", accessToken: oauth2AccessToken);

var assistant = new VoiceAssistant(provider, audioHardware);
await assistant.StartAsync(settings);
```

You can also override `VoiceActivityDetection.TurnCoverage` explicitly (`TURN_INCLUDES_ALL_INPUT`, `TURN_INCLUDES_ONLY_ACTIVITY`, `TURN_INCLUDES_AUDIO_ACTIVITY_AND_ALL_VIDEO`, or `TURN_COVERAGE_UNSPECIFIED` to omit it). By default, AI Studio uses `TURN_INCLUDES_AUDIO_ACTIVITY_AND_ALL_VIDEO` for Gemini 3.8/4 Live models while Vertex AI uses `TURN_INCLUDES_ALL_INPUT`.

## Full Documentation

See the main package for complete documentation:

**[Ai.Tlbx.VoiceAssistant on NuGet](https://www.nuget.org/packages/Ai.Tlbx.VoiceAssistant#readme-body-tab)**

## Google Live Models

- `GoogleModel.Gemini38Live` is the stable low-latency default. `Gemini38LiveExtendedThinking` adds background reasoning with low/medium/high thinking levels. The regular 3.8 model rejects explicit thinking controls.
- Both 3.8 models use non-blocking tools. Speech reception continues while local tools run. `OnInteractionStatusChanged` forwards server activity; `turnComplete` alone does not mean the agent is idle. `OnEventReceived` preserves complete original messages for grounding metadata and API additions.
- `GoogleModel.Gemini31FlashLivePreview` and `Gemini25FlashNativeAudioLatest` remain explicitly selectable alternatives.
- See the [3.8 migration contract](https://ai.google.dev/gemini-api/docs/models/gemini-3.8-live) and [Extended Thinking protocol](https://ai.google.dev/gemini-api/docs/models/gemini-3.8-live-extended-thinking).
- `GoogleModel.Gemini25FlashNativeAudioLatest` targets Google's rolling native-audio Live API alias.
- Google TTS-only models such as `gemini-3.1-flash-tts-preview` use `generateContent`, not realtime `bidiGenerateContent`, and are intentionally not exposed through this realtime voice provider.
- `GoogleVoice` exposes all 30 native-audio voices. Context compression and session resumption are enabled by default for long-running sessions.
