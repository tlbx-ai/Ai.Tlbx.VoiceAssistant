using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Ai.Tlbx.VoiceAssistant.Managers;
using Ai.Tlbx.VoiceAssistant.Models;
using Ai.Tlbx.VoiceAssistant.Provider.Google;
using Ai.Tlbx.VoiceAssistant.Provider.Google.Models;

internal static class GoogleEndpointTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync()
    {
        VerifyHelpersAndDetection();
        VerifyPricingWithVertexModelPaths();
        await VerifyWebSocketWireContractsAsync();
        await VerifyMissingCredentialErrorsAsync();
        Console.WriteLine("Google endpoint contracts passed: Vertex AI & AI Studio auth, turnCoverage defaults/overrides, and pricing.");
    }

    private static void VerifyHelpersAndDetection()
    {
        Check(
            GoogleVoiceSettings.GetVertexAiEndpoint() ==
            "wss://aiplatform.googleapis.com/ws/google.cloud.aiplatform.v1beta1.LlmBidiService/BidiGenerateContent",
            "Global Vertex AI endpoint");
        Check(
            GoogleVoiceSettings.GetVertexAiEndpoint("europe-west4") ==
            "wss://europe-west4-aiplatform.googleapis.com/ws/google.cloud.aiplatform.v1beta1.LlmBidiService/BidiGenerateContent",
            "Regional Vertex AI endpoint");
        Check(
            GoogleVoiceSettings.GetVertexAiModelId("my-proj", GoogleModel.Gemini4Live) ==
            "projects/my-proj/locations/global/publishers/google/models/gemini-4-live",
            "Vertex AI model resource path for Gemini 4 Live");
        Check(
            GoogleVoiceSettings.GetVertexAiModelId("my-proj", GoogleModel.Gemini38Live, "us-central1") ==
            "projects/my-proj/locations/us-central1/publishers/google/models/gemini-3.8-live",
            "Regional Vertex AI model resource path");

        var defaultSettings = new GoogleVoiceSettings();
        Check(!defaultSettings.IsVertexAiTarget(), "Default settings target AI Studio");
        Check(defaultSettings.Connection.Endpoint == GoogleVoiceSettings.AiStudioEndpoint, "Default endpoint is AI Studio");
        Check(defaultSettings.Connection.AuthenticationHeaderName == null && defaultSettings.Connection.ApiKeyQueryParameter == "key",
            "Default AI Studio auth uses key query parameter");

        var vertexSettings = new GoogleVoiceSettings { Model = GoogleModel.Gemini4Live }
            .UseVertexAi("my-proj", "global", "ya29.token");
        Check(vertexSettings.IsVertexAiTarget(), "UseVertexAi marks Vertex AI target");
        Check(vertexSettings.Connection.AuthenticationHeaderName == "Authorization" &&
              vertexSettings.Connection.AuthenticationScheme == "Bearer" &&
              vertexSettings.Connection.ApiKeyQueryParameter == null &&
              vertexSettings.Connection.ApiKey == "ya29.token",
            "UseVertexAi configures Bearer OAuth2 auth without query key");
        Check(vertexSettings.GetModelId() == "projects/my-proj/locations/global/publishers/google/models/gemini-4-live",
            "UseVertexAi configures full Vertex AI model path");

        vertexSettings.UseAiStudio("AIza-key");
        Check(!vertexSettings.IsVertexAiTarget(), "UseAiStudio switches back to AI Studio");
        Check(vertexSettings.Connection.ApiKey == "AIza-key" &&
              vertexSettings.Connection.ApiKeyQueryParameter == "key" &&
              vertexSettings.Connection.AuthenticationHeaderName == null,
            "UseAiStudio restores API key query auth");
        Check(vertexSettings.GetModelId() == "models/gemini-4-live", "UseAiStudio clears Vertex resource ModelId");

        // Manual Vertex AI configuration via proxy path or resource model ID
        var manualProxyByModel = new GoogleVoiceSettings
        {
            Model = GoogleModel.Gemini4Live,
            ModelId = "projects/corp/locations/europe-west4/publishers/google/models/gemini-4-live",
            Connection = new ProviderEndpointOptions("wss://proxy.example.invalid/live") { ApiKey = "tok" }
        };
        Check(manualProxyByModel.IsVertexAiTarget(), "Vertex model resource path detects Vertex AI behind custom proxy");

        var manualRegional = new GoogleVoiceSettings
        {
            Model = GoogleModel.Gemini38Live,
            Connection = new ProviderEndpointOptions("wss://us-central1-aiplatform.googleapis.com/ws/google.cloud.aiplatform.v1beta1.LlmBidiService/BidiGenerateContent")
        };
        Check(manualRegional.IsVertexAiTarget(), "Regional aiplatform host detects Vertex AI");
    }

    private static void VerifyPricingWithVertexModelPaths()
    {
        var g4Vertex = VoiceCostCalculator.GetRates(new UsageReport
        {
            ProviderId = "google",
            ModelId = "projects/my-proj/locations/global/publishers/google/models/gemini-4-live"
        });
        Check(g4Vertex?.AudioOutput == 12m, "Vertex AI Gemini 4 Live model path resolves pricing");

        var g4TranslateVertex = VoiceCostCalculator.GetRates(new UsageReport
        {
            ProviderId = "google",
            ModelId = "projects/my-proj/locations/us-central1/publishers/google/models/gemini-4-live-translate"
        });
        Check(g4TranslateVertex?.AudioOutput == 21m, "Vertex AI Gemini 4 Live Translate model path resolves pricing");
    }

    private static async Task VerifyWebSocketWireContractsAsync()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        var wsRoot = $"ws://localhost:{port}";

        // 1. Vertex AI + Gemini 4 Live (default turnCoverage -> TURN_INCLUDES_ALL_INPUT, Bearer auth, no ?key=)
        {
            var settings = new GoogleVoiceSettings
            {
                Model = GoogleModel.Gemini4Live,
                ModelId = "projects/my-proj/locations/global/publishers/google/models/gemini-4-live",
                Connection = new ProviderEndpointOptions($"{wsRoot}/ws/google.cloud.aiplatform.v1beta1.LlmBidiService/BidiGenerateContent")
                {
                    ApiKey = "ya29.vertex-token"
                }
            };
            var (request, setupJson) = await CaptureSetupAsync(listener, () => new GoogleVoiceProvider(), settings);
            Check(request.Headers["Authorization"] == "Bearer ya29.vertex-token", "Vertex AI sends Bearer Authorization header");
            Check(request.QueryString["key"] == null, "Vertex AI does not send ?key= query parameter");
            using var doc = JsonDocument.Parse(setupJson);
            var setup = doc.RootElement.GetProperty("setup");
            Check(setup.GetProperty("model").GetString() == settings.ModelId, "Vertex AI sends full resource model path");
            Check(setup.GetProperty("realtimeInputConfig").GetProperty("turnCoverage").GetString() == "TURN_INCLUDES_ALL_INPUT",
                "Vertex AI Gemini 4 Live defaults to schema-valid TURN_INCLUDES_ALL_INPUT");
        }

        // 2. Vertex AI + explicit TURN_INCLUDES_ONLY_ACTIVITY
        {
            var settings = new GoogleVoiceSettings
            {
                Model = GoogleModel.Gemini38Live,
                ModelId = "projects/my-proj/locations/us-central1/publishers/google/models/gemini-3.8-live",
                Connection = new ProviderEndpointOptions($"{wsRoot}/proxy/vertex")
                {
                    AuthenticationHeaderName = null,
                    ConfigureWebSocket = opts => opts.SetRequestHeader("Authorization", "Bearer dynamic-vertex-token")
                },
                VoiceActivityDetection = new VoiceActivityDetection
                {
                    TurnCoverage = TurnCoverage.TURN_INCLUDES_ONLY_ACTIVITY
                }
            };
            var (request, setupJson) = await CaptureSetupAsync(listener, () => new GoogleVoiceProvider(), settings);
            Check(request.Headers["Authorization"] == "Bearer dynamic-vertex-token", "Vertex AI supports dynamic ConfigureWebSocket auth");
            using var doc = JsonDocument.Parse(setupJson);
            Check(doc.RootElement.GetProperty("setup").GetProperty("realtimeInputConfig").GetProperty("turnCoverage").GetString() == "TURN_INCLUDES_ONLY_ACTIVITY",
                "Explicit TURN_INCLUDES_ONLY_ACTIVITY override is sent");
        }

        // 3. Vertex AI + TURN_COVERAGE_UNSPECIFIED omits turnCoverage completely
        {
            var settings = new GoogleVoiceSettings
            {
                Model = GoogleModel.Gemini4Live,
                ModelId = "projects/my-proj/locations/global/publishers/google/models/gemini-4-live",
                Connection = new ProviderEndpointOptions($"{wsRoot}/ws/google.cloud.aiplatform.v1beta1.LlmBidiService/BidiGenerateContent")
                {
                    ApiKey = "ya29.omit-token"
                },
                VoiceActivityDetection = new VoiceActivityDetection
                {
                    TurnCoverage = TurnCoverage.TURN_COVERAGE_UNSPECIFIED
                }
            };
            var (_, setupJson) = await CaptureSetupAsync(listener, () => new GoogleVoiceProvider(), settings);
            using var doc = JsonDocument.Parse(setupJson);
            var realtimeInputConfig = doc.RootElement.GetProperty("setup").GetProperty("realtimeInputConfig");
            Check(!realtimeInputConfig.TryGetProperty("turnCoverage", out _),
                "TURN_COVERAGE_UNSPECIFIED omits turnCoverage from setup payload");
        }

        // 4. AI Studio + Gemini 4 Live (default turnCoverage -> TURN_INCLUDES_AUDIO_ACTIVITY_AND_ALL_VIDEO, ?key= auth, no Authorization header)
        {
            var settings = new GoogleVoiceSettings
            {
                Model = GoogleModel.Gemini4Live,
                Connection = new ProviderEndpointOptions($"{wsRoot}/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent")
                {
                    ApiKey = "AIza-studio-key",
                    AuthenticationHeaderName = null,
                    ApiKeyQueryParameter = "key"
                }
            };
            var (request, setupJson) = await CaptureSetupAsync(listener, () => new GoogleVoiceProvider(), settings);
            Check(request.QueryString["key"] == "AIza-studio-key", "AI Studio sends API key query parameter");
            Check(request.Headers["Authorization"] == null, "AI Studio does not send Authorization header");
            using var doc = JsonDocument.Parse(setupJson);
            var setup = doc.RootElement.GetProperty("setup");
            Check(setup.GetProperty("model").GetString() == "models/gemini-4-live", "AI Studio sends models/gemini-4-live");
            Check(setup.GetProperty("realtimeInputConfig").GetProperty("turnCoverage").GetString() == "TURN_INCLUDES_AUDIO_ACTIVITY_AND_ALL_VIDEO",
                "AI Studio Gemini 4 Live retains TURN_INCLUDES_AUDIO_ACTIVITY_AND_ALL_VIDEO default");
        }

        // 5. AI Studio + explicit TURN_INCLUDES_ALL_INPUT override
        {
            var settings = new GoogleVoiceSettings
            {
                Model = GoogleModel.Gemini4Live,
                Connection = new ProviderEndpointOptions($"{wsRoot}/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent")
                {
                    AuthenticationHeaderName = null,
                    ApiKeyQueryParameter = "key"
                },
                VoiceActivityDetection = new VoiceActivityDetection
                {
                    TurnCoverage = TurnCoverage.TURN_INCLUDES_ALL_INPUT
                }
            };
            var (request, setupJson) = await CaptureSetupAsync(listener, () => new GoogleVoiceProvider("AIza-ctor-key"), settings);
            Check(request.QueryString["key"] == "AIza-ctor-key", "AI Studio falls back to constructor API key");
            using var doc = JsonDocument.Parse(setupJson);
            Check(doc.RootElement.GetProperty("setup").GetProperty("realtimeInputConfig").GetProperty("turnCoverage").GetString() == "TURN_INCLUDES_ALL_INPUT",
                "AI Studio respects explicit TurnCoverage override");
        }
    }

    private static async Task VerifyMissingCredentialErrorsAsync()
    {
        // Vertex AI must not silently accept missing OAuth2 token (even if env has AI Studio key)
        await using (var provider = new GoogleVoiceProvider())
        {
            var vertexSettings = new GoogleVoiceSettings { Model = GoogleModel.Gemini4Live }
                .UseVertexAi("my-proj", "global", accessToken: null);
            var threw = false;
            try { await provider.ConnectAsync(vertexSettings); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Vertex AI", StringComparison.OrdinalIgnoreCase))
            {
                threw = true;
            }
            Check(threw, "Vertex AI rejects missing OAuth2 access token with a clear error");
        }

        // AI Studio with no key anywhere must fail clearly
        await using (var provider = new GoogleVoiceProvider(""))
        {
            var studioSettings = new GoogleVoiceSettings();
            var threw = false;
            try { await provider.ConnectAsync(studioSettings); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("API key", StringComparison.OrdinalIgnoreCase))
            {
                threw = true;
            }
            Check(threw, "AI Studio rejects missing API key with a clear error");
        }
    }

    private static async Task<(HttpListenerRequest Request, string SetupJson)> CaptureSetupAsync(
        HttpListener listener,
        Func<GoogleVoiceProvider> createProvider,
        GoogleVoiceSettings settings)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var provider = createProvider();

        var contextTask = listener.GetContextAsync();
        var connectTask = provider.ConnectAsync(settings);
        var context = await contextTask.WaitAsync(timeout.Token);
        var request = context.Request;

        using var server = (await context.AcceptWebSocketAsync(null)).WebSocket;
        var buffer = new byte[65536];
        var receive = await server.ReceiveAsync(buffer.AsMemory(), timeout.Token);
        var setupJson = Encoding.UTF8.GetString(buffer, 0, receive.Count);

        await server.SendAsync(Encoding.UTF8.GetBytes("{\"setupComplete\":{}}").AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
        await connectTask.WaitAsync(timeout.Token);
        Check(provider.IsConnected, "GoogleVoiceProvider connected after setupComplete");

        var drain = Task.Run(async () =>
        {
            try
            {
                var drainBuffer = new byte[4096];
                while (server.State == WebSocketState.Open)
                {
                    var res = await server.ReceiveAsync(drainBuffer.AsMemory(), timeout.Token);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        await server.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token);
                        break;
                    }
                }
            }
            catch (WebSocketException) { }
        });

        await provider.DisconnectAsync().WaitAsync(timeout.Token);
        server.Abort();
        await drain.WaitAsync(timeout.Token);

        return (request, setupJson);
    }
}
