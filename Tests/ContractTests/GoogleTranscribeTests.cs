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
        VerifySmartModeConstraints();
        await VerifyLiveTranscribeMessageHandlingAsync();
        await VerifyBatchTranscribeHttpContractAsync();
        await VerifyMultiChunkDiarizationAndSessionSpeakerAnnotationsAsync();
        await VerifyHttpLiveTranscriberRolloverAsync();
        Console.WriteLine("Google Transcribe 1 & Live 1 contracts passed.");
    }

    private static void VerifySmartModeConstraints()
    {
        var smartDefault = new GoogleTranscriptionSettings { Mode = GoogleTranscriptionMode.Smart };
        Check(!smartDefault.WordTimestamps, "SMART mode defaults WordTimestamps to false to avoid Google HTTP 400");
        Check(!smartDefault.Diarization, "SMART mode defaults Diarization to false");

        var verbatimDefault = new GoogleTranscriptionSettings { Mode = GoogleTranscriptionMode.Verbatim };
        Check(verbatimDefault.WordTimestamps, "VERBATIM mode defaults WordTimestamps to true");

        using var client = new GoogleTranscriptionClient("fake-key");
        var dummyWav = EncodeMonoWav(new short[1600], 16000);

        bool rejectedSmartDiarization = false;
        try { client.TranscribeAsync(dummyWav, "audio/wav", new GoogleTranscriptionSettings { Mode = GoogleTranscriptionMode.Smart, Diarization = true }).GetAwaiter().GetResult(); }
        catch (ArgumentException) { rejectedSmartDiarization = true; }
        Check(rejectedSmartDiarization, "SMART + Diarization fails fast with ArgumentException");

        bool rejectedSmartWords = false;
        try { client.TranscribeAsync(dummyWav, "audio/wav", new GoogleTranscriptionSettings { Mode = GoogleTranscriptionMode.Smart, WordTimestamps = true }).GetAwaiter().GetResult(); }
        catch (ArgumentException) { rejectedSmartWords = true; }
        Check(rejectedSmartWords, "SMART + WordTimestamps fails fast with ArgumentException");

        bool rejectedLongChunk = false;
        try { client.TranscribeAsync(dummyWav, "audio/wav", new GoogleTranscriptionSettings { Diarization = true, DiarizationChunkDuration = TimeSpan.FromMinutes(16) }).GetAwaiter().GetResult(); }
        catch (ArgumentOutOfRangeException) { rejectedLongChunk = true; }
        Check(rejectedLongChunk, "DiarizationChunkDuration > 15 min fails fast with ArgumentOutOfRangeException");
    }

    private static async Task VerifyMultiChunkDiarizationAndSessionSpeakerAnnotationsAsync()
    {
        const int sr = 16000;
        // Build 12.4 seconds of synthetic audio with two acoustically distinct voices:
        // Chunk 1 (0-6s): Low voice (0-3s), High voice (3-6s)
        // Chunk 2 (6-12s): REVERSED order -> High voice (6-9s), Low voice (9-12s)
        // Chunk 3 (12-12.4s): Short 0.4s utterance (too short to enroll -> SessionSpeakerId stays null)
        var samples = new short[(int)(12.4 * sr)];
        FillSyntheticVoice(samples, 0, 3 * sr, sr, fundamentalHz: 115.0);
        FillSyntheticVoice(samples, 3 * sr, 3 * sr, sr, fundamentalHz: 245.0);
        FillSyntheticVoice(samples, 6 * sr, 3 * sr, sr, fundamentalHz: 245.0);
        FillSyntheticVoice(samples, 9 * sr, 3 * sr, sr, fundamentalHz: 115.0);
        FillSyntheticVoice(samples, 12 * sr, (int)(0.4 * sr), sr, fundamentalHz: 115.0);

        var wav = EncodeMonoWav(samples, sr);
        int requestCount = 0;

        using var handler = new StubHttpHandler((_, _) =>
        {
            requestCount++;
            string body = requestCount switch
            {
                1 => BuildDiarizedJson("c1", ("spk:0", 0.0, 3.0, "Low speaker first."), ("spk:1", 3.0, 6.0, "High speaker second.")),
                2 => BuildDiarizedJson("c2", ("spk:0", 0.0, 3.0, "High speaker first in chunk two."), ("spk:1", 3.0, 6.0, "Low speaker second in chunk two.")),
                _ => BuildDiarizedJson("c3", ("spk:0", 0.0, 0.4, "Short tail."))
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        });

        using var http = new HttpClient(handler);
        using var client = new GoogleTranscriptionClient("fake-key", http);

        var result = await client.TranscribeAsync(wav, "audio/wav", new GoogleTranscriptionSettings
        {
            Diarization = true,
            WordTimestamps = true,
            DiarizationChunkDuration = TimeSpan.FromSeconds(6)
        });

        Check(requestCount == 3, $"Expected 3 chunked requests, got {requestCount}");
        Check(result.Transcript.Segments.Count == 5, $"Expected 5 stitched segments, got {result.Transcript.Segments.Count}");

        var s = result.Transcript.Segments;
        // Native provider labels MUST remain untouched!
        Check(s[0].Speaker == "spk:0" && s[1].Speaker == "spk:1" && s[2].Speaker == "spk:0" && s[3].Speaker == "spk:1" && s[4].Speaker == "spk:0",
            "Native provider speaker labels must never be renamed or overwritten");
        Check(s.All(seg => seg.SpeakerScope == TranscriptSpeakerScope.Request && seg.LocalSpeaker == seg.Speaker),
            "Native SpeakerScope remains Request");

        // Monotonic offset-adjusted timestamps across chunks!
        Check(s[0].Start == TimeSpan.Zero && s[2].Start == TimeSpan.FromSeconds(6) && s[3].Start == TimeSpan.FromSeconds(9) && s[4].Start == TimeSpan.FromSeconds(12),
            "Chunk timestamps must be shifted monotonically into session timeline");

        // Independent cross-chunk SessionSpeakerId survives reversed speaking order!
        Check(s[0].SessionSpeakerId != null && s[1].SessionSpeakerId != null && s[0].SessionSpeakerId != s[1].SessionSpeakerId,
            "Two distinct voices receive distinct SessionSpeakerIds");
        Check(s[0].SessionSpeakerId == s[3].SessionSpeakerId && s[1].SessionSpeakerId == s[2].SessionSpeakerId,
            $"SessionSpeakerId must survive reversed speaking order across chunks: [{s[0].SessionSpeakerId},{s[1].SessionSpeakerId}] vs [{s[2].SessionSpeakerId},{s[3].SessionSpeakerId}]");
        Check(s[4].SessionSpeakerId == null && s[4].SessionSpeakerScopeId == null,
            "Unresolved short clip must keep SessionSpeakerId null while preserving native spk:0");

        // Usage summed across all 3 chunks!
        Check(result.Usage != null && result.Usage.InputAudioTokens == 300 && result.Usage.OutputTokens == 30,
            "Usage tokens must be summed across all stitched chunks");
    }

    private static async Task VerifyHttpLiveTranscriberRolloverAsync()
    {
        const int sr = 16000;
        var hardware = new HttpTranscriptionTests.Hardware();
        int requests = 0;

        using var handler = new StubHttpHandler((_, _) =>
        {
            requests++;
            string body = requests == 1
                ? BuildDiarizedJson("live1", ("spk:0", 0.0, 2.0, "First voice."), ("spk:1", 2.0, 4.0, "Second voice."))
                : BuildDiarizedJson("live2", ("spk:0", 0.0, 2.0, "Second voice again."), ("spk:1", 2.0, 4.0, "First voice again."));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        });

        using var http = new HttpClient(handler);
        var options = new GoogleHttpLiveTranscriptionOptions
        {
            MaxSectionDuration = TimeSpan.FromSeconds(4),
            SnapshotInterval = TimeSpan.Zero // deterministic rollover-only for test
        };

        await using var transcriber = new GoogleHttpLiveTranscriber(hardware, options, "fake-key", null, http);
        using var committed = new SemaphoreSlim(0);
        transcriber.OnStructuredTranscriptionReceived = t =>
        {
            if (t.IsSnapshotComplete && !t.IsSessionFinal) committed.Release();
        };

        var run = transcriber.TranscribeLive(_ => { });

        var chunk1 = new short[4 * sr];
        FillSyntheticVoice(chunk1, 0, 2 * sr, sr, 115.0);
        FillSyntheticVoice(chunk1, 2 * sr, 2 * sr, sr, 245.0);
        hardware.Emit(ToBytes(chunk1));
        await committed.WaitAsync(TimeSpan.FromSeconds(5));

        var chunk2 = new short[4 * sr];
        FillSyntheticVoice(chunk2, 0, 2 * sr, sr, 245.0);
        FillSyntheticVoice(chunk2, 2 * sr, 2 * sr, sr, 115.0);
        hardware.Emit(ToBytes(chunk2));
        await committed.WaitAsync(TimeSpan.FromSeconds(5));

        await transcriber.StopAsync();
        await run;

        var final = transcriber.LatestStructuredTranscript!;
        Check(final.IsSessionFinal && final.Segments.Count == 4, $"Expected 4 rolled-over segments, got {final.Segments.Count}");
        Check(final.Segments[0].SessionSpeakerId == final.Segments[3].SessionSpeakerId &&
              final.Segments[1].SessionSpeakerId == final.Segments[2].SessionSpeakerId &&
              final.Segments[0].SessionSpeakerId != final.Segments[1].SessionSpeakerId,
            "GoogleHttpLiveTranscriber preserves cross-rollover SessionSpeakerId across reversed order");
        Check(final.Segments[2].Start == TimeSpan.FromSeconds(4), "Rollover shifts second section timestamps by 4s");
    }

    private static void FillSyntheticVoice(short[] buffer, int startSample, int count, int sampleRate, double fundamentalHz)
    {
        for (int i = 0; i < count; i++)
        {
            double t = (double)i / sampleRate;
            // Rich harmonic waveform simulating distinct vocal tract formant emphasis.
            double v = 0.50 * Math.Sin(2 * Math.PI * fundamentalHz * t)
                     + 0.30 * Math.Sin(2 * Math.PI * fundamentalHz * 2.0 * t)
                     + 0.15 * Math.Sin(2 * Math.PI * fundamentalHz * 3.0 * t)
                     + 0.05 * Math.Sin(2 * Math.PI * fundamentalHz * 5.0 * t);
            buffer[startSample + i] = (short)(v * 12000.0);
        }
    }

    private static byte[] EncodeMonoWav(short[] samples, int sampleRate)
    {
        var pcmBytes = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, pcmBytes, 0, pcmBytes.Length);
        var wav = new byte[44 + pcmBytes.Length];
        using var ms = new MemoryStream(wav);
        using var w = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        w.Write("RIFF"u8); w.Write(36 + pcmBytes.Length); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(sampleRate); w.Write(sampleRate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(pcmBytes.Length); w.Write(pcmBytes);
        return wav;
    }

    private static string BuildDiarizedJson(string responseId, params (string Speaker, double Start, double End, string Text)[] parts)
    {
        var partsJson = string.Join(",", parts.Select(p =>
        {
            var start = p.Start.ToString("F3", System.Globalization.CultureInfo.InvariantCulture);
            var end = p.End.ToString("F3", System.Globalization.CultureInfo.InvariantCulture);
            return $"{{\"text\":\"{p.Text}\",\"audioTranscription\":{{\"text\":\"{p.Text}\",\"speakerLabel\":\"{p.Speaker}\",\"languageCode\":\"en\",\"words\":[{{\"word\":\"{p.Text}\",\"startOffset\":\"{start}s\",\"endOffset\":\"{end}s\"}}]}}}}";
        }));
        return $"{{\"candidates\":[{{\"content\":{{\"parts\":[{partsJson}],\"role\":\"model\"}},\"finishReason\":\"STOP\",\"index\":0}}],\"usageMetadata\":{{\"promptTokenCount\":100,\"candidatesTokenCount\":10,\"totalTokenCount\":110,\"promptTokensDetails\":[{{\"modality\":\"AUDIO\",\"tokenCount\":100}}],\"serviceTier\":\"standard\"}},\"modelVersion\":\"gemini-transcribe-1\",\"responseId\":\"{responseId}\"}}";
    }

    private static byte[] ToBytes(short[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return bytes;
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

    public static async Task RunLiveMultiChunkDiarizationAsync()
    {
        var apiKey = Environment.GetEnvironmentVariable("GOOGLE_API_KEY")
            ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY")
            ?? throw new InvalidOperationException("GOOGLE_API_KEY or GEMINI_API_KEY is required.");

        var wavPath = Environment.GetEnvironmentVariable("GOOGLE_DIARIZATION_WAV")
            ?? throw new InvalidOperationException("GOOGLE_DIARIZATION_WAV (2-speaker reversed-order 16kHz mono WAV) is required.");
        var chunkSeconds = double.TryParse(
            Environment.GetEnvironmentVariable("GOOGLE_DIARIZATION_CHUNK_SECONDS"),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out var s) ? s : 8.0;

        var wavBytes = await File.ReadAllBytesAsync(wavPath);
        using var client = new GoogleTranscriptionClient(apiKey);
        var result = await client.TranscribeAsync(wavBytes, "audio/wav", new GoogleTranscriptionSettings
        {
            Model = GoogleBatchTranscriptionModel.GeminiTranscribe1,
            Diarization = true,
            WordTimestamps = true,
            DiarizationChunkDuration = TimeSpan.FromSeconds(chunkSeconds)
        });

        Check(result.Transcript.Segments.Count >= 2, $"Expected multiple diarized segments, got {result.Transcript.Segments.Count}");
        var distinctSessionSpeakers = result.Transcript.Segments.Select(seg => seg.SessionSpeakerId).Where(id => id != null).Distinct().ToList();
        Console.WriteLine($"LIVE multi-chunk diarization: segments={result.Transcript.Segments.Count}; sessionSpeakers={string.Join(",", distinctSessionSpeakers)}");
        foreach (var seg in result.Transcript.Segments)
        {
            Console.WriteLine($"  [{seg.Start?.TotalSeconds:F1}s-{seg.End?.TotalSeconds:F1}s] native={seg.Speaker} session={seg.SessionSpeakerId ?? "(unresolved)"}: {seg.Text}");
        }
        Check(distinctSessionSpeakers.Count == 2, $"Expected 2 distinct cross-chunk session speakers for two synthetic voices, got {distinctSessionSpeakers.Count}");
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
