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

## Gemini Transcribe 1 & Gemini Transcribe Live 1

### Real-Time Streaming Transcription (`GeminiTranscribeLive1`)

```csharp
await using var provider = new GoogleVoiceProvider(apiKey);
provider.OnInterimTranscriptionReceived = interim => Console.Write($"\r{interim}");
provider.OnStructuredTranscriptionReceived = transcript =>
    Console.WriteLine($"\n[{transcript.Language}] {transcript.Text}");

var settings = new GoogleVoiceSettings
{
    Model = GoogleModel.GeminiTranscribeLive1,
    InputSampleRate = AudioSampleRate.Rate16000, // or Rate8000 for 8 kHz telephony
    TranscriptionConfig = new AudioTranscriptionConfig
    {
        Mode = GoogleTranscriptionMode.Verbatim, // or Smart
        CustomVocabulary = ["TLBX", "Gemini Transcribe Live 1"]
    }
};

await provider.ConnectAsync(settings);
```

### Batch / Prerecorded Audio Transcription (`GeminiTranscribe1`)

```csharp
using var client = new GoogleTranscriptionClient(apiKey);
var result = await client.TranscribeFileAsync(
    "meeting.wav",
    settings: new GoogleTranscriptionSettings
    {
        Model = GoogleBatchTranscriptionModel.GeminiTranscribe1,
        WordTimestamps = true,
        Diarization = true,
        Mode = GoogleTranscriptionMode.Verbatim,
        CustomVocabulary = ["TLBX", "Gemini Transcribe 1"]
    });

Console.WriteLine(result.Transcript.ToSpeakerLabeledText());
```

Large files (> 15 MB, up to 8 hours) are automatically uploaded via the Gemini Files API when targeting AI Studio; for Vertex AI, pass a `gs://` URI to `TranscribeFileUriAsync`.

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
