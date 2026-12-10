using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Ai.Tlbx.VoiceAssistant.Managers;
using Ai.Tlbx.VoiceAssistant.Models;
using Ai.Tlbx.VoiceAssistant.Provider.Google;
using Ai.Tlbx.VoiceAssistant.Provider.Google.Models;
using Ai.Tlbx.VoiceAssistant.Provider.Google.Protocol;

internal static class GoogleTranscribeTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    public static async Task RunAsync()
    {
        VerifyModelIdsAndPricing();
        VerifyValidationRules();
        await VerifyLiveTranscribeMessageHandlingAsync();
        await VerifyBatchTranscribeHttpContractAsync();
        Console.WriteLine("Google Transcribe 1 & Live 1 contracts passed.");
    }

    private static void VerifyModelIdsAndPricing()
    {
        Check(GoogleModel.GeminiTranscribeLive1.ToApiString() == "models/gemini-transcribe-live-1", "Gemini Transcribe Live 1 model ID");
        Check(GoogleBatchTranscriptionModel.GeminiTranscribe1.ToApiString() == "models/gemini-transcribe-1", "Gemini Transcribe 1 model ID");
        Check(GoogleBatchTranscriptionModel.Gemini35Transcribe.ToApiString() == "models/gemini-3.5-transcribe", "Gemini 3.5 Transcribe model ID");
        Check((int)AudioSampleRate.Rate8000 == 8000, "8 kHz telephony sample rate enum");
        Check(SpeechSensitivity.MEDIUM.ToApiString(true) == "START_SENSITIVITY_UNSPECIFIED", "MEDIUM start sensitivity maps to valid Google UNSPECIFIED enum");
        Check(SpeechSensitivity.MEDIUM.ToApiString(false) == "END_SENSITIVITY_UNSPECIFIED", "MEDIUM end sensitivity maps to valid Google UNSPECIFIED enum");

        var batchRates = VoiceCostCalculator.GetRates(new UsageReport { ProviderId = "google", ModelId = "models/gemini-transcribe-1" });
        Check(batchRates is { AudioInput: 1.25m, TextOutput: 7.50m }, "Gemini Transcribe 1 verified rates");

        var liveRates = VoiceCostCalculator.GetRates(new UsageReport { ProviderId = "google", ModelId = "models/gemini-transcribe-live-1" });
        Check(liveRates is { AudioInput: 2.50m, TextOutput: 15.0m }, "Gemini Transcribe Live 1 verified rates");

        var batchUsage = new UsageReport
        {
            ProviderId = "google",
            ModelId = "gemini-transcribe-1",
            ServiceTier = "standard",
            OperationType = UsageOperationType.Transcription,
            ReportedInputTokens = 1000,
            InputAudioTokens = 1000,
            ReportedOutputTokens = 200,
            OutputTokens = 200
        };
        var estimate = VoiceCostCalculator.Estimate(batchUsage, VoiceCostCalculator.GetRates(batchUsage));
        Check(estimate.IsComplete && estimate.KnownCostUsd == 0.00275m, $"Gemini Transcribe 1 cost estimate mismatch: {estimate.KnownCostUsd}");
    }

    private static void VerifyValidationRules()
    {
        var validateGoogle = typeof(GoogleVoiceProvider).GetMethod("ValidateSettings", BindingFlags.Static | BindingFlags.NonPublic)!;

        // 8 kHz telephony is allowed on GeminiTranscribeLive1, rejected on Gemini4Live.
        validateGoogle.Invoke(null, [new GoogleVoiceSettings
        {
            Model = GoogleModel.GeminiTranscribeLive1,
            InputSampleRate = AudioSampleRate.Rate8000,
            TranscriptionConfig = new AudioTranscriptionConfig
            {
                Mode = GoogleTranscriptionMode.Smart,
                SourceText = "Initial draft text.",
                LanguageCodes = ["de-DE", "en-US"],
                CustomVocabulary = ["TLBX", "Gemini Transcribe Live 1"]
            }
        }]);

        try
        {
            validateGoogle.Invoke(null, [new GoogleVoiceSettings
            {
                Model = GoogleModel.Gemini4Live,
                InputSampleRate = AudioSampleRate.Rate8000
            }]);
            throw new Exception("Expected 8 kHz rejection on Gemini 4 Live");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is ArgumentException) { }

        // Custom vocabulary limit (> 1000) rejected on both live and batch settings.
        var tooManyTerms = Enumerable.Range(0, 1001).Select(i => $"term-{i}").ToList();
        try
        {
            validateGoogle.Invoke(null, [new GoogleVoiceSettings
            {
                Model = GoogleModel.GeminiTranscribeLive1,
                TranscriptionConfig = new AudioTranscriptionConfig { CustomVocabulary = tooManyTerms }
            }]);
            throw new Exception("Expected >1000 custom vocabulary rejection on live");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is ArgumentException) { }

        // BidiGenerateContent rejects diarization and word_timestamp; validate fail-fast on live settings.
        try
        {
            validateGoogle.Invoke(null, [new GoogleVoiceSettings
            {
                Model = GoogleModel.GeminiTranscribeLive1,
                TranscriptionConfig = new AudioTranscriptionConfig { Diarization = true }
            }]);
            throw new Exception("Expected diarization rejection on Google Live BidiGenerateContent");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is ArgumentException) { }

        try
        {
            validateGoogle.Invoke(null, [new GoogleVoiceSettings
            {
                Model = GoogleModel.GeminiTranscribeLive1,
                TranscriptionConfig = new AudioTranscriptionConfig { WordTimestamps = true }
            }]);
            throw new Exception("Expected wordTimestamp rejection on Google Live BidiGenerateContent");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is ArgumentException) { }

        // Serialization check for InputAudioTranscriptionConfig with new fields.
        var setupJson = JsonSerializer.Serialize(new SetupMessage
        {
            Setup = new Setup
            {
                Model = GoogleModel.GeminiTranscribeLive1.ToApiString(),
                GenerationConfig = new GenerationConfig { ResponseModalities = ["TEXT"] },
                InputAudioTranscription = new InputAudioTranscriptionConfig
                {
                    Mode = GoogleTranscriptionMode.Smart.ToApiString(),
                    SourceText = "Draft",
                    LanguageCodes = ["de-DE"],
                    CustomVocabulary = ["TLBX"],
                    WordTimestamp = true,
                    Diarization = true
                }
            }
        }, GoogleJsonContext.Default.SetupMessage);

        using var doc = JsonDocument.Parse(setupJson);
        var iat = doc.RootElement.GetProperty("setup").GetProperty("inputAudioTranscription");
        Check(iat.GetProperty("mode").GetString() == "SMART", "inputAudioTranscription.mode serialized");
        Check(iat.GetProperty("sourceText").GetString() == "Draft", "inputAudioTranscription.sourceText serialized");
        Check(iat.GetProperty("wordTimestamp").GetBoolean(), "inputAudioTranscription.wordTimestamp serialized");
        Check(iat.GetProperty("diarization").GetBoolean(), "inputAudioTranscription.diarization serialized");
    }

    private static async Task VerifyLiveTranscribeMessageHandlingAsync()
    {
        await using var provider = new GoogleVoiceProvider("test-key");
        typeof(GoogleVoiceProvider).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(
            provider,
            new GoogleVoiceSettings
            {
                Model = GoogleModel.GeminiTranscribeLive1,
                InputSampleRate = AudioSampleRate.Rate8000
            });

        Check(provider.RequiredInputSampleRate == AudioSampleRate.Rate8000, "Provider exposes configured 8 kHz rate");

        var interims = new List<string>();
        var progressEvents = new List<StructuredTranscript>();
        var deltas = new List<string>();
        var completed = new List<string>();
        var structured = new List<StructuredTranscript>();

        provider.OnInterimTranscriptionReceived = text => interims.Add(text);
        provider.OnStructuredTranscriptionProgress = st => progressEvents.Add(st);
        provider.OnTranscriptionDelta = text => deltas.Add(text);
        provider.OnTranscriptionCompleted = text => completed.Add(text);
        provider.OnStructuredTranscriptionReceived = st => structured.Add(st);

        var process = typeof(GoogleVoiceProvider).GetMethod("ProcessReceivedMessage", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task Receive(string json) => (Task)process.Invoke(provider, [json])!;

        await Receive("""{"serverContent":{},"voiceActivity":{"type":"ACTIVITY_START","audioOffset":"0.280s"}}""");
        await Receive("""{"serverContent":{"interimInputTranscription":{"text":"Hello"}}}""");
        await Receive("""{"serverContent":{"interimInputTranscription":{"text":"Hello world"}}}""");
        await Receive("""{"serverContent":{"inputTranscription":{"text":"Hello world. Testing TLBX.","languageCode":"en"}}}""");
        await Receive("""{"serverContent":{"generationComplete":true}}""");
        await Receive("""{"serverContent":{},"voiceActivity":{"type":"ACTIVITY_END","audioOffset":"3.720s"}}""");

        Check(interims.Count == 2 && interims[0] == "Hello" && interims[1] == "Hello world", "Rolling interim hypotheses delivered separately");
        Check(progressEvents.Count == 2 && !progressEvents[1].IsFinal && progressEvents[1].AudioStart == TimeSpan.FromMilliseconds(280), "Progress structured transcript carries non-final hypothesis and audio offset");
        Check(deltas.Count == 1 && deltas[0] == "Hello world. Testing TLBX.", "Final inputTranscription delivered to delta");
        Check(completed.Count == 1 && completed[0] == "Hello world. Testing TLBX.", "generationComplete flushes final transcript for Transcribe Live 1");
        Check(structured.Count == 1 && structured[0].IsFinal && structured[0].Language == "en" && structured[0].ModelId == "models/gemini-transcribe-live-1", "StructuredTranscript carries finalized text, language, and model ID");
    }

    private static async Task VerifyBatchTranscribeHttpContractAsync()
    {
        string? capturedUrl = null;
        string? capturedAuthHeader = null;
        string? capturedBody = null;

        var sampleResponse = """
        {
          "candidates": [
            {
              "content": {
                "parts": [
                  {
                    "text": "Hello from speaker zero.",
                    "audioTranscription": {
                      "text": "Hello from speaker zero.",
                      "speakerLabel": "spk:0",
                      "languageCode": "en",
                      "words": [
                        { "word": "Hello", "startOffset": "0.100s", "endOffset": "0.400s" },
                        { "word": "from", "startOffset": "0.400s", "endOffset": "0.600s" },
                        { "word": "speaker", "startOffset": "0.600s", "endOffset": "0.950s" },
                        { "word": "zero.", "startOffset": "0.950s", "endOffset": "1.300s" }
                      ]
                    }
                  },
                  {
                    "text": "And hello from speaker one.",
                    "audioTranscription": {
                      "text": "And hello from speaker one.",
                      "speakerLabel": "spk:1",
                      "languageCode": "en",
                      "words": [
                        { "word": "And", "startOffset": "1.500s", "endOffset": "1.650s" },
                        { "word": "hello", "startOffset": "1.650s", "endOffset": "1.950s" },
                        { "word": "from", "startOffset": "1.950s", "endOffset": "2.150s" },
                        { "word": "speaker", "startOffset": "2.150s", "endOffset": "2.500s" },
                        { "word": "one.", "startOffset": "2.500s", "endOffset": "2.850s" }
                      ]
                    }
                  }
                ],
                "role": "model"
              },
              "finishReason": "STOP",
              "index": 0
            }
          ],
          "usageMetadata": {
            "promptTokenCount": 135,
            "candidatesTokenCount": 17,
            "totalTokenCount": 152,
            "promptTokensDetails": [
              { "modality": "AUDIO", "tokenCount": 135 }
            ],
            "serviceTier": "standard"
          },
          "modelVersion": "gemini-transcribe-1",
          "responseId": "resp-test-123"
        }
        """;

        using var handler = new StubHttpHandler(async (req, ct) =>
        {
            capturedUrl = req.RequestUri?.ToString();
            capturedAuthHeader = req.Headers.TryGetValues("x-goog-api-key", out var vals) ? vals.FirstOrDefault() : null;
            capturedBody = req.Content != null ? await req.Content.ReadAsStringAsync(ct) : null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sampleResponse, Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        using var client = new GoogleTranscriptionClient("fake-api-key", http);

        var result = await client.TranscribeAsync(
            new byte[] { 1, 2, 3, 4 },
            "audio/wav",
            new GoogleTranscriptionSettings
            {
                Model = GoogleBatchTranscriptionModel.GeminiTranscribe1,
                WordTimestamps = true,
                Diarization = true,
                Mode = GoogleTranscriptionMode.Verbatim,
                LanguageCodes = ["en-US"],
                CustomVocabulary = ["TLBX", "Gemini Transcribe 1"]
            });

        Check(capturedUrl == "https://generativelanguage.googleapis.com/v1beta/models/gemini-transcribe-1:generateContent", $"Unexpected AI Studio URL: {capturedUrl}");
        Check(capturedAuthHeader == "fake-api-key", "AI Studio x-goog-api-key header sent");
        Check(capturedBody != null && capturedBody.Contains("\"audioTranscriptionConfig\"", StringComparison.Ordinal), "Request includes audioTranscriptionConfig");

        using (var reqDoc = JsonDocument.Parse(capturedBody!))
        {
            var cfg = reqDoc.RootElement.GetProperty("generationConfig").GetProperty("audioTranscriptionConfig");
            Check(cfg.GetProperty("wordTimestamp").GetBoolean(), "Batch wordTimestamp=true");
            Check(cfg.GetProperty("diarization").GetBoolean(), "Batch diarization=true");
            Check(cfg.GetProperty("mode").GetString() == "VERBATIM", "Batch mode=VERBATIM");
            Check(cfg.GetProperty("customVocabulary").GetArrayLength() == 2, "Batch customVocabulary serialized");
        }

        Check(result.Text == "Hello from speaker zero. And hello from speaker one.", $"Unexpected combined text: {result.Text}");
        Check(result.Language == "en", "Detected language preserved");
        Check(result.ModelVersion == "gemini-transcribe-1", "ModelVersion preserved");
        Check(result.ResponseId == "resp-test-123", "ResponseId preserved");
        Check(result.Transcript.Segments.Count == 2, "Two diarized speaker segments preserved");
        Check(result.Transcript.Segments[0].Speaker == "spk:0" && result.Transcript.Segments[0].LocalSpeaker == "spk:0", "Native speaker label spk:0 preserved");
        Check(result.Transcript.Segments[1].Speaker == "spk:1" && result.Transcript.Segments[1].LocalSpeaker == "spk:1", "Native speaker label spk:1 preserved");
        Check(result.Transcript.Segments[0].SpeakerScope == TranscriptSpeakerScope.Request, "SpeakerScope is Request");
        Check(result.Transcript.Segments[0].Words.Count == 4 && result.Transcript.Segments[0].Words[0].Start == TimeSpan.FromMilliseconds(100), "Word timestamps parsed");
        Check(result.Transcript.Duration == TimeSpan.FromMilliseconds(2850), $"Duration mismatch: {result.Transcript.Duration}");
        Check(result.Transcript.ToSpeakerLabeledText().Contains("[spk:0] Hello from speaker zero.", StringComparison.Ordinal), "ToSpeakerLabeledText preserves native speaker labels");
        Check(result.Usage != null && result.Usage.OperationType == UsageOperationType.Transcription && result.Usage.InputAudioTokens == 135 && result.Usage.OutputTokens == 17, "Usage mapped as Transcription");

        var cost = VoiceCostCalculator.Estimate(result.Usage!, VoiceCostCalculator.GetRates(result.Usage!));
        Check(cost.IsComplete && cost.KnownCostUsd > 0, "Batch transcription cost estimate is complete");

        // Verify Vertex AI URI and fileData request path.
        string? vertexUrl = null;
        string? vertexAuth = null;
        string? vertexBody = null;
        using var vertexHandler = new StubHttpHandler(async (req, ct) =>
        {
            vertexUrl = req.RequestUri?.ToString();
            vertexAuth = req.Headers.Authorization?.ToString();
            vertexBody = req.Content != null ? await req.Content.ReadAsStringAsync(ct) : null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"candidates":[{"finishReason":"STOP","index":0}],"modelVersion":"gemini-transcribe-1"}""", Encoding.UTF8, "application/json")
            };
        });
        using var vertexHttp = new HttpClient(vertexHandler);
        using var vertexClient = new GoogleTranscriptionClient(httpClient: vertexHttp);
        var vertexSettings = new GoogleTranscriptionSettings()
            .UseVertexAi("my-project", "us-central1", "oauth-token-xyz");
        var emptyResult = await vertexClient.TranscribeFileUriAsync("gs://my-bucket/call.flac", "audio/flac", vertexSettings);

        Check(vertexUrl == "https://us-central1-aiplatform.googleapis.com/v1beta1/projects/my-project/locations/us-central1/publishers/google/models/gemini-transcribe-1:generateContent", $"Unexpected Vertex URL: {vertexUrl}");
        Check(vertexAuth == "Bearer oauth-token-xyz", $"Unexpected Vertex Auth: {vertexAuth}");
        Check(vertexBody != null && vertexBody.Contains("\"fileUri\":\"gs://my-bucket/call.flac\"", StringComparison.Ordinal), "fileData.fileUri serialized");
        Check(emptyResult.Text == string.Empty && emptyResult.Transcript.Segments.Count == 0 && emptyResult.FinishReason == "STOP", "Silent/empty candidate handled cleanly");
    }

    public static async Task RunLiveAsync()
    {
        var apiKey = Environment.GetEnvironmentVariable("GOOGLE_API_KEY")
            ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY")
            ?? throw new InvalidOperationException("GOOGLE_API_KEY or GEMINI_API_KEY is required for live Google Transcribe verification.");

        var wavPath = Environment.GetEnvironmentVariable("GOOGLE_TRANSCRIBE_WAV")
            ?? throw new InvalidOperationException("GOOGLE_TRANSCRIBE_WAV (16 kHz mono PCM WAV) is required.");

        var wavBytes = await File.ReadAllBytesAsync(wavPath);

        // 1. Live test: Gemini Transcribe 1 (batch generateContent)
        using var batchClient = new GoogleTranscriptionClient(apiKey);
        var batchResult = await batchClient.TranscribeAsync(
            wavBytes,
            "audio/wav",
            new GoogleTranscriptionSettings
            {
                Model = GoogleBatchTranscriptionModel.GeminiTranscribe1,
                WordTimestamps = true,
                Diarization = true,
                Mode = GoogleTranscriptionMode.Verbatim,
                CustomVocabulary = ["TLBX", "Gemini Transcribe 1"]
            });

        Check(!string.IsNullOrWhiteSpace(batchResult.Text), "Live Gemini Transcribe 1 returned empty text");
        Check(batchResult.Transcript.Segments.Count > 0 && batchResult.Transcript.Segments[0].Words.Count > 0, "Live Gemini Transcribe 1 returned word timestamps");
        var batchCost = batchResult.Usage != null
            ? VoiceCostCalculator.Estimate(batchResult.Usage, VoiceCostCalculator.GetRates(batchResult.Usage))
            : new VoiceCostEstimate(0, false, null);
        Console.WriteLine($"LIVE gemini-transcribe-1: lang={batchResult.Language}; speaker={batchResult.Transcript.Segments[0].Speaker}; words={batchResult.Transcript.Segments[0].Words.Count}; text=\"{batchResult.Text}\"; cost_usd={batchCost.KnownCostUsd:F6}");

        // 2. Live test: Gemini Transcribe Live 1 (WebSocket streaming)
        await using var liveProvider = new GoogleVoiceProvider(apiKey);
        var finalizedTcs = new TaskCompletionSource<StructuredTranscript>(TaskCreationOptions.RunContinuationsAsynchronously);
        var interimCount = 0;
        liveProvider.OnInterimTranscriptionReceived = _ => Interlocked.Increment(ref interimCount);
        liveProvider.OnStructuredTranscriptionReceived = st =>
        {
            if (st.IsFinal && !string.IsNullOrWhiteSpace(st.Text))
            {
                finalizedTcs.TrySetResult(st);
            }
        };
        liveProvider.OnError = err => finalizedTcs.TrySetException(new InvalidOperationException(err));

        await liveProvider.ConnectAsync(new GoogleVoiceSettings
        {
            Model = GoogleModel.GeminiTranscribeLive1,
            TranscriptionConfig = new AudioTranscriptionConfig
            {
                CustomVocabulary = ["TLBX", "Gemini Transcribe"]
            }
        });

        // Strip 44-byte WAV header to raw 16kHz PCM16 mono + 2s trailing silence
        var pcmOffset = wavBytes.Length > 44 ? 44 : 0;
        var pcm = wavBytes[pcmOffset..];
        var silence = new byte[32000 * 2];
        var streamBytes = new byte[pcm.Length + silence.Length];
        Buffer.BlockCopy(pcm, 0, streamBytes, 0, pcm.Length);

        const int chunkSize = 3200; // 100ms
        for (var offset = 0; offset < streamBytes.Length; offset += chunkSize)
        {
            var count = Math.Min(chunkSize, streamBytes.Length - offset);
            var chunk = new byte[count];
            Buffer.BlockCopy(streamBytes, offset, chunk, 0, count);
            await liveProvider.ProcessAudioAsync(Convert.ToBase64String(chunk));
        }

        var liveTranscript = await finalizedTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await liveProvider.DisconnectAsync();

        Check(!string.IsNullOrWhiteSpace(liveTranscript.Text), "Live Gemini Transcribe Live 1 returned empty text");
        Console.WriteLine($"LIVE gemini-transcribe-live-1: lang={liveTranscript.Language}; interims={interimCount}; text=\"{liveTranscript.Text}\"");
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
