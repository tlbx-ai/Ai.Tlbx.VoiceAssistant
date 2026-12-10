using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ai.Tlbx.VoiceAssistant.Interfaces;
using Ai.Tlbx.VoiceAssistant.Models;
using Ai.Tlbx.VoiceAssistant.Reflection;
using Ai.Tlbx.VoiceAssistant.Provider.Google.Models;
using Ai.Tlbx.VoiceAssistant.Provider.Google.Protocol;
using Ai.Tlbx.VoiceAssistant.Provider.Google.Translation;

namespace Ai.Tlbx.VoiceAssistant.Provider.Google
{
    /// <summary>
    /// Google Gemini Live API provider implementation for real-time conversation via WebSocket.
    /// </summary>
    public sealed class GoogleVoiceProvider : IVoiceProvider, IStructuredTranscriptionProvider, IStructuredTranscriptionProgressProvider
    {
        private const int CONNECTION_TIMEOUT_MS = 10000;
        private const int SETUP_TIMEOUT_MS = 10000;
        private const int AUDIO_BUFFER_SIZE = 32384;
        private const int AUDIO_TX_LOG_INTERVAL = 100;
        private const int AUDIO_RX_LOG_INTERVAL = 50;
        private const int MESSAGE_LOG_TRUNCATE_LENGTH = 300;

        private readonly string? _apiKey;
        private readonly bool _hasExplicitApiKey;
        private readonly Action<LogLevel, string> _logAction;
        private readonly GoogleToolTranslator _toolTranslator = new();
        private ClientWebSocket? _webSocket;
        private Task? _receiveTask;
        private CancellationTokenSource? _cts;
        private bool _isDisposed = false;
        private GoogleVoiceSettings? _settings;
        private TaskCompletionSource<bool>? _setupCompletionSource;

        private bool _setupComplete = false;
        private int _reconnecting = 0;
        private bool _responseInterrupted = false;
        private readonly StringBuilder _currentTranscript = new();
        private readonly StringBuilder _currentModelText = new();
        private readonly StringBuilder _currentUserTranscript = new();
        private string? _currentUserLanguage;
        private string? _currentUserSpeaker;
        private TimeSpan? _currentActivityStart;
        private TimeSpan? _currentActivityEnd;
        private readonly Dictionary<string, string> _pendingToolCalls = new();
        private int _audioTxCount = 0;
        private int _audioRxCount = 0;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private Task _toolWork = Task.CompletedTask;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _cancelledTools = new();
        private readonly HashSet<string> _seenTools = new(StringComparer.Ordinal);

        /// <summary>Original server messages, including future API fields. Handlers must return promptly.</summary>
        public Action<JsonElement>? OnEventReceived { get; set; }
        /// <summary>Authoritative background activity signal; turnComplete alone does not mean idle.</summary>
        public string? InteractionStatus { get; private set; }
        public Action<string>? OnInteractionStatusChanged { get; set; }

        /// <summary>
        /// Gets a value indicating whether the provider is connected and ready.
        /// </summary>
        public bool IsConnected => _webSocket?.State == WebSocketState.Open && _setupComplete;

        /// <summary>
        /// Gets the required input audio sample rate for Google (16kHz default; 8kHz also supported on Gemini Transcribe Live 1).
        /// </summary>
        public AudioSampleRate RequiredInputSampleRate => _settings?.InputSampleRate ?? AudioSampleRate.Rate16000;

        /// <summary>
        /// Callback invoked when a message is received from the AI provider.
        /// </summary>
        public Action<ChatMessage>? OnMessageReceived { get; set; }

        /// <summary>
        /// Callback invoked when audio data is received from the AI provider for playback.
        /// </summary>
        public Action<string>? OnAudioReceived { get; set; }

        /// <summary>
        /// Callback invoked when the provider needs to wait for queued playback to drain.
        /// </summary>
        public Func<TimeSpan?, Task<bool>>? WaitForPlaybackDrainAsync { get; set; }

        /// <summary>
        /// Callback invoked when the provider status changes.
        /// </summary>
        public Action<string>? OnStatusChanged { get; set; }

        /// <summary>
        /// Callback invoked when an error occurs in the provider.
        /// </summary>
        public Action<string>? OnError { get; set; }

        /// <summary>
        /// Callback invoked when interruption is detected and audio needs to be cleared.
        /// </summary>
        public Action? OnInterruptDetected { get; set; }

        /// <summary>
        /// Callback invoked when usage data is received from the AI provider.
        /// </summary>
        public Action<UsageReport>? OnUsageReceived { get; set; }
        public Action<string>? OnTranscriptionDelta { get; set; }
        public Action<string>? OnTranscriptionCompleted { get; set; }

        /// <summary>
        /// Callback invoked when a rolling interim hypothesis (<c>interimInputTranscription</c>) is received
        /// from streaming transcription models such as <see cref="GoogleModel.GeminiTranscribeLive1"/>.
        /// Each invocation carries the full current hypothesis (not an append-only delta).
        /// </summary>
        public Action<string>? OnInterimTranscriptionReceived { get; set; }

        /// <summary>
        /// Callback invoked when a finalized structured transcript (with language and voice-activity timing metadata) is available.
        /// </summary>
        public Action<StructuredTranscript>? OnStructuredTranscriptionReceived { get; set; }

        /// <summary>
        /// Callback invoked when a rolling interim hypothesis is available as a non-final <see cref="StructuredTranscript"/>.
        /// </summary>
        public Action<StructuredTranscript>? OnStructuredTranscriptionProgress { get; set; }

        /// <summary>
        /// Initializes a new instance of the <see cref="GoogleVoiceProvider"/> class.
        /// </summary>
        /// <param name="apiKey">Optional Google API key (AI Studio) or OAuth2 access token (Vertex AI). If null, reads GOOGLE_API_KEY and then GEMINI_API_KEY; credentials may also be supplied per connection via <see cref="GoogleVoiceSettings.Connection"/>.</param>
        /// <param name="logAction">Optional logging action.</param>
        public GoogleVoiceProvider(string? apiKey = null, Action<LogLevel, string>? logAction = null)
        {
            _hasExplicitApiKey = !string.IsNullOrEmpty(apiKey);
            _apiKey = apiKey
                ?? Environment.GetEnvironmentVariable("GOOGLE_API_KEY")
                ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY");
            _logAction = logAction ?? ((level, message) => { /* no-op */ });
        }

        /// <summary>
        /// Connects to the Google Gemini Live API using the specified settings.
        /// </summary>
        /// <param name="settings">Google-specific voice settings.</param>
        /// <returns>A task representing the connection operation.</returns>
        public async Task ConnectAsync(IVoiceSettings settings)
        {
            if (settings is not GoogleVoiceSettings googleSettings)
            {
                throw new ArgumentException("Settings must be of type GoogleVoiceSettings for Google provider", nameof(settings));
            }

            ValidateSettings(googleSettings);
            if (!_toolWork.IsCompleted) throw new InvalidOperationException("Previous Google tools are still running. Wait before reconnecting.");
            ResetConversationState();
            _settings = googleSettings;
            _logAction(LogLevel.Info, $"Settings configured - Voice: {_settings.Voice}, Model: {_settings.Model}");

            try
            {
                var isVertexAi = _settings.IsVertexAiTarget();
                var usesApiKeyQuery = !string.IsNullOrEmpty(_settings.Connection.ApiKeyQueryParameter);
                var fallbackCredential = isVertexAi && !usesApiKeyQuery
                    ? (_hasExplicitApiKey ? _apiKey : null)
                    : _apiKey;

                ValidateConnectionCredentials(_settings.Connection, isVertexAi, fallbackCredential);

                OnStatusChanged?.Invoke("Connecting to Google Gemini...");

                _webSocket = new ClientWebSocket();
                _setupCompletionSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                _settings.Connection.Apply(_webSocket.Options, fallbackCredential ?? "");
                var uri = _settings.Connection.BuildUri(fallbackApiKey: fallbackCredential);
                var effectiveCredential = !string.IsNullOrEmpty(_settings.Connection.ApiKey) ? _settings.Connection.ApiKey : fallbackCredential;
                _logAction(LogLevel.Info, $"Connecting to configured Gemini endpoint ({(isVertexAi ? "Vertex AI" : "AI Studio")})");
                _logAction(LogLevel.Info, $"Credential present: {!string.IsNullOrEmpty(effectiveCredential)}, Length: {effectiveCredential?.Length ?? 0}");

                using (var connectionCts = new CancellationTokenSource(CONNECTION_TIMEOUT_MS))
                {
                    await _webSocket.ConnectAsync(uri, connectionCts.Token);
                }

                OnStatusChanged?.Invoke("Connected to Google Gemini");
                _logAction(LogLevel.Info, $"WebSocket connected, State: {_webSocket.State}");

                _cts = new CancellationTokenSource();
                _logAction(LogLevel.Info, "Starting message receive loop");
                _receiveTask = ReceiveMessagesAsync(_cts.Token);

                await SendSetupMessageAsync();
                await WaitForSetupCompletionAsync();
            }
            catch (Exception ex)
            {
                _setupCompletionSource?.TrySetException(ex);
                _logAction(LogLevel.Error, $"Failed to connect to Google Gemini: {ex.Message}");
                OnError?.Invoke($"Connection failed: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// Disconnects from the Google Gemini Live API.
        /// </summary>
        /// <returns>A task representing the disconnection operation.</returns>
        public async Task DisconnectAsync()
        {
            try
            {
                OnStatusChanged?.Invoke("Disconnecting...");

                _cts?.Cancel();

                if (_webSocket?.State == WebSocketState.Open)
                {
                    await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Disconnecting", CancellationToken.None);
                }

                if (_receiveTask != null)
                {
                    await _receiveTask;
                }

                _setupComplete = false;
                _setupCompletionSource?.TrySetCanceled();
                _setupCompletionSource = null;
                OnStatusChanged?.Invoke("Disconnected");
                _logAction(LogLevel.Info, "Disconnected from Google Gemini");
            }
            catch (Exception ex)
            {
                _logAction(LogLevel.Error, $"Error during disconnection: {ex.Message}");
                OnError?.Invoke($"Disconnection error: {ex.Message}");
            }
        }

        /// <summary>
        /// Updates the settings for an existing connection and sends the configuration to Google.
        /// </summary>
        /// <param name="settings">The new settings to apply.</param>
        /// <returns>A task representing the update operation.</returns>
        public async Task UpdateSettingsAsync(IVoiceSettings settings)
        {
            if (settings is not GoogleVoiceSettings googleSettings)
            {
                throw new ArgumentException("Settings must be of type GoogleVoiceSettings for Google provider", nameof(settings));
            }

            _settings = googleSettings;
            _logAction(LogLevel.Info, $"Settings updated - Voice: {_settings.Voice}, Model: {_settings.Model}");

            if (IsConnected)
            {
                _logAction(LogLevel.Warn, "Updating settings requires reconnection for Google provider");
                await DisconnectAsync();
                await ConnectAsync(settings);
            }
        }

        /// <summary>
        /// Processes audio data received from the microphone and sends it to Google.
        /// </summary>
        /// <param name="base64Audio">Base64-encoded PCM 16-bit audio data.</param>
        /// <returns>A task representing the audio processing operation.</returns>
        public async Task ProcessAudioAsync(string base64Audio)
        {
            if (!IsConnected)
            {
                return;
            }

            try
            {
                if (string.IsNullOrEmpty(base64Audio))
                {
                    return;
                }

                var message = new RealtimeInputMessage
                {
                    RealtimeInput = new RealtimeInput
                    {
                        Audio = new Blob
                        {
                            MimeType = $"audio/pcm;rate={(int)RequiredInputSampleRate}",
                            Data = base64Audio
                        }
                    }
                };

                await SendMessageAsync(message);
            }
            catch (Exception ex)
            {
                _logAction(LogLevel.Error, $"Error processing audio: {ex.Message}");
                OnError?.Invoke($"Audio processing error: {ex.Message}");
            }
        }

        /// <summary>
        /// Sends an interrupt signal to Google to stop current response generation.
        /// </summary>
        /// <returns>A task representing the interrupt operation.</returns>
        public async Task SendInterruptAsync()
        {
            if (!IsConnected)
            {
                return;
            }

            try
            {
                _logAction(LogLevel.Info, "Interrupt handled automatically by Google VAD");
                await Task.CompletedTask;
            }
            catch (Exception ex)
            {
                _logAction(LogLevel.Error, $"Error sending interrupt: {ex.Message}");
                OnError?.Invoke($"Interrupt error: {ex.Message}");
            }
        }

        /// <summary>
        /// Injects conversation history into the current session.
        /// </summary>
        /// <param name="messages">The conversation history to inject.</param>
        /// <returns>A task representing the injection operation.</returns>
        public async Task InjectConversationHistoryAsync(IEnumerable<ChatMessage> messages)
        {
            if (!IsConnected)
            {
                _logAction(LogLevel.Warn, "Cannot inject conversation history: not connected");
                return;
            }

            try
            {
                var turns = new List<Turn>();

                foreach (var message in messages)
                {
                    if (message.Role == ChatMessage.ToolRole)
                        continue;

                    var turn = new Turn
                    {
                        Role = message.Role == ChatMessage.UserRole ? "user" : "model",
                        Parts = new List<Part>
                        {
                            new Part { Text = message.Content }
                        }
                    };

                    turns.Add(turn);
                }

                if (turns.Count > 0)
                {
                    var message = new ClientContentMessage
                    {
                        ClientContent = new ClientContent
                        {
                            Turns = turns,
                            TurnComplete = true
                        }
                    };

                    await SendMessageAsync(message);
                    _logAction(LogLevel.Info, $"Successfully injected {turns.Count} messages into conversation history");
                }
            }
            catch (Exception ex)
            {
                _logAction(LogLevel.Error, $"Error injecting conversation history: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// Updates system instructions and/or active tools mid-session on <see cref="GoogleModel.Gemini4Live"/> without reconnecting.
        /// </summary>
        public async Task SendContextUpdateAsync(string? instructions = null, IReadOnlyList<IVoiceTool>? tools = null)
        {
            if (!IsConnected || _settings == null)
            {
                throw new InvalidOperationException("Google Live session is not connected.");
            }

            if (_settings.Model != GoogleModel.Gemini4Live)
            {
                throw new NotSupportedException("Mid-session contextUpdate requires Gemini4Live.");
            }

            if (instructions == null && tools == null)
            {
                return;
            }

            var update = new ContextUpdate();
            if (instructions != null)
            {
                _settings.Instructions = instructions;
                update.SystemInstruction = new SystemInstruction
                {
                    Parts = new List<Part> { new Part { Text = instructions } }
                };
            }

            if (tools != null)
            {
                _settings.Tools = tools.ToList();
                update.Tools = new ContextUpdateTools
                {
                    Tools = ConvertToolsToGoogleFormat(_settings.Tools)
                };
            }

            await SendMessageAsync(new ContextUpdateMessage { ContextUpdate = update });
            _logAction(LogLevel.Info, "Sent Gemini 4 Live contextUpdate");
        }

        /// <summary>
        /// Signals the end of the current audio stream (<c>realtimeInput.audioStreamEnd</c>) so Google Live
        /// can flush any pending transcription or response without closing the WebSocket session.
        /// </summary>
        public async Task SendAudioStreamEndAsync()
        {
            if (!IsConnected)
            {
                return;
            }

            await SendMessageAsync(new RealtimeInputMessage
            {
                RealtimeInput = new RealtimeInput
                {
                    AudioStreamEnd = true
                }
            });
            _logAction(LogLevel.Info, "Sent Google Live audioStreamEnd");
        }

        internal static bool IsTranscribeLiveModel(GoogleModel model) =>
            model is GoogleModel.GeminiTranscribeLive1 or GoogleModel.Gemini35TranscribeLive;

        private static void ValidateSettings(GoogleVoiceSettings settings)
        {
            if (settings.InputSampleRate != AudioSampleRate.Rate16000)
            {
                if (settings.InputSampleRate == AudioSampleRate.Rate8000 && settings.Model == GoogleModel.GeminiTranscribeLive1)
                {
                    // Supported 8 kHz telephony PCM on Gemini Transcribe Live 1.
                }
                else
                {
                    throw new ArgumentException(
                        $"InputSampleRate {settings.InputSampleRate} is not supported for {settings.Model}. Use Rate16000 (or Rate8000 for GeminiTranscribeLive1).");
                }
            }

            if (settings.TranscriptionConfig.CustomVocabulary is { Count: > AudioTranscriptionConfig.MaxCustomVocabularyTerms })
            {
                throw new ArgumentException(
                    $"CustomVocabulary supports at most {AudioTranscriptionConfig.MaxCustomVocabularyTerms} terms.");
            }

            if (!string.IsNullOrEmpty(settings.TranscriptionConfig.SourceText) &&
                Encoding.UTF8.GetByteCount(settings.TranscriptionConfig.SourceText) > 65536)
            {
                throw new ArgumentException("TranscriptionConfig.SourceText must not exceed 64 KB.");
            }

            if (settings.TranscriptionConfig.Diarization == true)
            {
                throw new ArgumentException(
                    "Speaker diarization is not supported by Google's Live BidiGenerateContent API. Use GoogleTranscriptionClient with GeminiTranscribe1 for diarized transcription.");
            }

            if (settings.TranscriptionConfig.WordTimestamps == true)
            {
                throw new ArgumentException(
                    "Word timestamps are not supported by Google's Live BidiGenerateContent API. Use GoogleTranscriptionClient with GeminiTranscribe1 for word-level timestamps.");
            }
            if (settings.Model == GoogleModel.Gemini4Live)
            {
                if (settings.ResponseModality != "AUDIO") throw new ArgumentException("Gemini 4 Live requires AUDIO; enable output transcription for text.");
                if (settings.Thinking.Budget.HasValue) throw new ArgumentException("Gemini 4 Live uses Thinking.Level (minimal, low, medium, high), not token budgets.");
            }
            if (settings.ProactiveVideo && settings.Model != GoogleModel.Gemini4Live)
            {
                throw new ArgumentException("ProactiveVideo requires Gemini 4 Live.");
            }
            if (settings.Model is GoogleModel.Gemini38Live or GoogleModel.Gemini38LiveExtendedThinking)
            {
                if (settings.ResponseModality != "AUDIO") throw new ArgumentException("Gemini 3.8 Live requires AUDIO; enable output transcription for text.");
                if (settings.Model == GoogleModel.Gemini38Live && settings.Thinking.IsConfigured)
                    throw new ArgumentException("Gemini 3.8 Live uses interleaved reasoning; omit Thinking or select Extended Thinking.");
                if (settings.Model == GoogleModel.Gemini38LiveExtendedThinking &&
                    (settings.Thinking.Level == SessionThinkingLevel.Minimal || settings.Thinking.Budget.HasValue))
                    throw new ArgumentException("Extended Thinking supports low, medium or high thinking levels, not minimal or token budgets.");
            }
            if (settings.Model is GoogleModel.Gemini4LiveTranslate or GoogleModel.Gemini35LiveTranslatePreview &&
                string.IsNullOrWhiteSpace(settings.TranslationConfig?.TargetLanguageCode))
            {
                throw new ArgumentException("Gemini Live Translate requires TranslationConfig.TargetLanguageCode.");
            }
            if (!settings.VoiceActivityDetection.AutomaticDetection)
            {
                throw new InvalidOperationException(
                    "Google Live manual activity signaling is not supported by this toolkit. Set VoiceActivityDetection.AutomaticDetection to true.");
            }
        }

        private static void ValidateConnectionCredentials(ProviderEndpointOptions connection, bool isVertexAi, string? fallbackCredential)
        {
            var effectiveCredential = !string.IsNullOrEmpty(connection.ApiKey) ? connection.ApiKey : fallbackCredential;
            var hasEndpointQueryKey = !string.IsNullOrEmpty(connection.ApiKeyQueryParameter) &&
                Uri.TryCreate(connection.Endpoint, UriKind.Absolute, out var endpointUri) &&
                endpointUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Any(p => string.Equals(Uri.UnescapeDataString(p.Split('=')[0]), connection.ApiKeyQueryParameter, StringComparison.Ordinal));

            if (!string.IsNullOrEmpty(connection.ApiKeyQueryParameter) &&
                string.IsNullOrEmpty(effectiveCredential) &&
                !hasEndpointQueryKey)
            {
                throw new InvalidOperationException(
                    "Google API key is not set. Provide an API key via constructor, settings.Connection.ApiKey, or GOOGLE_API_KEY / GEMINI_API_KEY.");
            }

            if (!string.IsNullOrEmpty(connection.AuthenticationHeaderName))
            {
                var hasExplicitHeader = connection.Headers.ContainsKey(connection.AuthenticationHeaderName);
                var hasDynamicCallback = connection.ConfigureWebSocket != null;
                if (string.IsNullOrEmpty(effectiveCredential) && !hasExplicitHeader && !hasDynamicCallback)
                {
                    throw new InvalidOperationException(isVertexAi
                        ? "Google Vertex AI requires an OAuth2 access token via settings.Connection.ApiKey, an Authorization header, ConfigureWebSocket, or the provider constructor."
                        : $"Google authentication header '{connection.AuthenticationHeaderName}' requires a credential via settings.Connection.ApiKey, headers, ConfigureWebSocket, or GOOGLE_API_KEY / GEMINI_API_KEY.");
                }
            }
        }

        internal static string? ResolveTurnCoverage(GoogleVoiceSettings settings)
        {
            if (settings.VoiceActivityDetection.TurnCoverage.HasValue)
            {
                return settings.VoiceActivityDetection.TurnCoverage.Value.ToApiString();
            }

            if (settings.IsVertexAiTarget())
            {
                return "TURN_INCLUDES_ALL_INPUT";
            }

            return settings.Model is GoogleModel.Gemini4Live or GoogleModel.Gemini38Live or GoogleModel.Gemini38LiveExtendedThinking
                ? "TURN_INCLUDES_AUDIO_ACTIVITY_AND_ALL_VIDEO"
                : "TURN_INCLUDES_ALL_INPUT";
        }

        private void ResetConversationState()
        {
            _setupComplete = false;
            _responseInterrupted = false;
            _currentTranscript.Clear();
            _currentModelText.Clear();
            _currentUserTranscript.Clear();
            _currentUserLanguage = null;
            _currentUserSpeaker = null;
            _currentActivityStart = null;
            _currentActivityEnd = null;
            _pendingToolCalls.Clear();
            _audioTxCount = 0;
            _audioRxCount = 0;
            InteractionStatus = null;
            _cancelledTools.Clear();
            _seenTools.Clear();
        }

        private async Task WaitForSetupCompletionAsync()
        {
            var setupTask = _setupCompletionSource?.Task
                ?? throw new InvalidOperationException("Google setup completion task was not initialized.");

            var completedTask = await Task.WhenAny(setupTask, Task.Delay(SETUP_TIMEOUT_MS));
            if (completedTask != setupTask)
            {
                throw new TimeoutException("Timed out waiting for Google Live setupComplete.");
            }

            await setupTask;
        }

        private void ReportTransportError(string message, Exception ex)
        {
            _setupComplete = false;
            _logAction(LogLevel.Error, $"{message}\n{ex}");
            _setupCompletionSource?.TrySetException(new InvalidOperationException(message, ex));
            OnError?.Invoke(message);
        }

        private async Task SendSetupMessageAsync()
        {
            if (_settings == null || !(_webSocket?.State == WebSocketState.Open))
                return;

            var voiceName = _settings.Voice.ToString();

            var isTranscribeLive = IsTranscribeLiveModel(_settings.Model);
            var isTranslateLive = _settings.Model is GoogleModel.Gemini4LiveTranslate or GoogleModel.Gemini35LiveTranslatePreview;
            var responseModality = isTranscribeLive ? "TEXT" : _settings.ResponseModality;

            var useInstantVoiceReplication = _settings.Model == GoogleModel.Gemini4LiveTranslate &&
                string.IsNullOrWhiteSpace(_settings.VoiceId) &&
                (_settings.TranslationConfig?.UseInstantVoiceReplication ?? true);

            SpeechConfig? speechConfig = null;
            if (!isTranscribeLive && !useInstantVoiceReplication)
            {
                speechConfig = new SpeechConfig
                {
                    VoiceConfig = !string.IsNullOrWhiteSpace(_settings.VoiceId)
                        ? new VoiceConfig { Voice = _settings.VoiceId }
                        : new VoiceConfig
                        {
                            PrebuiltVoiceConfig = new PrebuiltVoiceConfig
                            {
                                VoiceName = voiceName
                            }
                        },
                    LanguageCode = _settings.LanguageCode
                };
            }

            SystemInstruction? systemInstruction = null;
            if (!isTranscribeLive && !isTranslateLive)
            {
                systemInstruction = new SystemInstruction
                {
                    Parts = new List<Part>
                    {
                        new Part { Text = _settings.Instructions }
                    }
                };
            }
            else if (_settings.Model == GoogleModel.Gemini4LiveTranslate &&
                !string.IsNullOrWhiteSpace(_settings.TranslationConfig?.Instructions))
            {
                systemInstruction = new SystemInstruction
                {
                    Parts = new List<Part>
                    {
                        new Part { Text = _settings.TranslationConfig.Instructions }
                    }
                };
            }

            object? inputAudioTranscription = null;
            if (isTranscribeLive || _settings.TranscriptionConfig.EnableInputTranscription)
            {
                var tc = _settings.TranscriptionConfig;
                var hasCustomTranscriptionConfig =
                    (tc.LanguageCodes?.Count ?? 0) > 0 ||
                    (tc.CustomVocabulary?.Count ?? 0) > 0 ||
                    tc.Mode.HasValue ||
                    !string.IsNullOrEmpty(tc.SourceText) ||
                    tc.WordTimestamps.HasValue ||
                    tc.Diarization.HasValue;
                inputAudioTranscription = hasCustomTranscriptionConfig
                    ? new InputAudioTranscriptionConfig
                    {
                        LanguageCodes = tc.LanguageCodes is { Count: > 0 } codes ? codes : null,
                        CustomVocabulary = tc.CustomVocabulary is { Count: > 0 } vocab ? vocab : null,
                        Mode = tc.Mode?.ToApiString(),
                        SourceText = string.IsNullOrEmpty(tc.SourceText) ? null : tc.SourceText,
                        WordTimestamp = tc.WordTimestamps,
                        Diarization = tc.Diarization
                    }
                    : new EmptyObject();
            }

            var turnCoverage = ResolveTurnCoverage(_settings);

            var setup = new SetupMessage
            {
                Setup = new Setup
                {
                    Model = _settings.GetModelId(),
                    GenerationConfig = new GenerationConfig
                    {
                        ResponseModalities = new List<string> { responseModality },
                        ThinkingConfig = BuildThinkingConfig(_settings),
                        TranslationConfig = isTranslateLive && _settings.TranslationConfig != null
                            ? new TranslationConfig
                            {
                                TargetLanguageCode = _settings.TranslationConfig.TargetLanguageCode,
                                EchoTargetLanguage = _settings.TranslationConfig.EchoTargetLanguage
                            }
                            : null,
                        SpeechConfig = speechConfig,
                        Temperature = _settings.Temperature,
                        TopP = _settings.TopP,
                        TopK = _settings.TopK,
                        MaxOutputTokens = _settings.MaxTokens
                    },
                    SystemInstruction = systemInstruction,
                    Tools = !isTranscribeLive && !isTranslateLive && _settings.Tools.Count > 0 ? ConvertToolsToGoogleFormat() : null,
                    InputAudioTranscription = inputAudioTranscription,
                    OutputAudioTranscription = !isTranscribeLive && _settings.TranscriptionConfig.EnableOutputTranscription ? new EmptyObject() : null,
                    Proactivity = _settings.ProactiveAudio || _settings.ProactiveVideo
                        ? new ProactivityConfig
                        {
                            ProactiveAudio = _settings.ProactiveAudio ? true : null,
                            ProactiveVideo = _settings.ProactiveVideo ? true : null
                        }
                        : null,
                    RealtimeInputConfig = new RealtimeInputConfig
                    {
                        AutomaticActivityDetection = _settings.VoiceActivityDetection.AutomaticDetection ? new Protocol.AutomaticActivityDetection
                        {
                            StartOfSpeechSensitivity = _settings.VoiceActivityDetection.StartOfSpeechSensitivity.ToApiString(true),
                            EndOfSpeechSensitivity = _settings.VoiceActivityDetection.EndOfSpeechSensitivity.ToApiString(false),
                            PrefixPaddingMs = _settings.VoiceActivityDetection.PrefixPaddingMs,
                            SilenceDurationMs = _settings.VoiceActivityDetection.SilenceDurationMs,
                            Disabled = false
                        } : new Protocol.AutomaticActivityDetection { Disabled = true },
                        ActivityHandling = _settings.VoiceActivityDetection.ActivityHandling.ToApiString(),
                        TurnCoverage = turnCoverage
                    },
                    ContextWindowCompression = _settings.AutomaticContextCompression
                        ? new ContextWindowCompressionConfig
                        {
                            TriggerTokens = _settings.ContextCompressionTriggerTokens
                        }
                        : null,
                    SessionResumption = _settings.EnableSessionResumption
                        ? new SessionResumptionConfig
                        {
                            Handle = _settings.SessionResumptionHandle
                        }
                        : null,
                    HistoryConfig = _settings.Model == GoogleModel.Gemini31FlashLivePreview
                        ? new HistoryConfig { InitialHistoryInClientContent = true }
                        : null
                }
            };

            _logAction(LogLevel.Info, $"Configuring session - Transcription (In/Out): {_settings.TranscriptionConfig.EnableInputTranscription}/{_settings.TranscriptionConfig.EnableOutputTranscription}");
            _logAction(LogLevel.Info, $"VAD: Start={_settings.VoiceActivityDetection.StartOfSpeechSensitivity}, End={_settings.VoiceActivityDetection.EndOfSpeechSensitivity}, Prefix={_settings.VoiceActivityDetection.PrefixPaddingMs}ms, Silence={_settings.VoiceActivityDetection.SilenceDurationMs}ms");
            _logAction(LogLevel.Info, $"Turn handling: ActivityHandling={_settings.VoiceActivityDetection.ActivityHandling}, TurnCoverage={turnCoverage ?? "(omitted)"}");

            await SendMessageAsync(setup);
            _logAction(LogLevel.Info, "Setup message sent, awaiting confirmation");
        }

        private void HandleUsageMetadata(JsonElement usageMetadata)
        {
            var operationType = _settings != null && IsTranscribeLiveModel(_settings.Model)
                ? UsageOperationType.Transcription
                : UsageOperationType.VoiceResponse;
            var report = GoogleLiveUsageMapper.CreateUsageReport(
                usageMetadata,
                _settings?.GetModelId(),
                operationType);

            if (report.HasUsage)
            {
                OnUsageReceived?.Invoke(report);
            }
        }

        private List<Tool> ConvertToolsToGoogleFormat(IReadOnlyList<IVoiceTool>? overrideTools = null)
        {
            var tools = overrideTools ?? _settings?.Tools;
            if (tools == null || tools.Count == 0)
                return new List<Tool>();

            var functionDeclarations = tools.Select(tool =>
            {
                var schema = ToolSchemaInferrer.InferSchema(tool.ArgsType);
                var declaration = (FunctionDeclaration)_toolTranslator.TranslateToolDefinition(tool, schema);
                if (_settings?.Model is GoogleModel.Gemini4Live or GoogleModel.Gemini38Live or GoogleModel.Gemini38LiveExtendedThinking)
                    declaration.Behavior = "NON_BLOCKING";
                return declaration;
            }).ToList();

            return new List<Tool>
            {
                new Tool { FunctionDeclarations = functionDeclarations }
            };
        }

        private static GoogleThinkingConfig? BuildThinkingConfig(GoogleVoiceSettings settings)
        {
            var thinking = settings.Thinking;
            if (!thinking.IsConfigured)
            {
                return null;
            }

            var config = new GoogleThinkingConfig
            {
                ThinkingLevel = settings.Model.SupportsThinkingLevel() && thinking.Level.HasValue
                    ? thinking.Level.Value.ToApiString()
                    : null,
                ThinkingBudget = settings.Model.SupportsThinkingBudget()
                    ? thinking.Budget
                    : null,
                IncludeThoughts = settings.Model.SupportsThoughtSummaries() && thinking.IncludeThoughts
                    ? true
                    : null
            };

            if (config.ThinkingLevel == null && config.ThinkingBudget == null && config.IncludeThoughts == null)
            {
                return null;
            }

            return config;
        }

        private Task SendMessageAsync(SetupMessage message) =>
            SendJsonAsync(JsonSerializer.Serialize(message, GoogleJsonContext.Default.SetupMessage), nameof(SetupMessage));

        private Task SendMessageAsync(RealtimeInputMessage message)
        {
            _audioTxCount++;
            if (_audioTxCount % AUDIO_TX_LOG_INTERVAL == 1)
            {
                _logAction(LogLevel.Info, $"[AUDIO-TX] Sent {_audioTxCount} audio chunks to Google");
            }
            return SendJsonAsync(JsonSerializer.Serialize(message, GoogleJsonContext.Default.RealtimeInputMessage), null);
        }

        private Task SendMessageAsync(ClientContentMessage message) =>
            SendJsonAsync(JsonSerializer.Serialize(message, GoogleJsonContext.Default.ClientContentMessage), nameof(ClientContentMessage));

        private Task SendMessageAsync(ToolResponseMessage message) =>
            SendJsonAsync(JsonSerializer.Serialize(message, GoogleJsonContext.Default.ToolResponseMessage), nameof(ToolResponseMessage));

        private Task SendMessageAsync(ContextUpdateMessage message) =>
            SendJsonAsync(JsonSerializer.Serialize(message, GoogleJsonContext.Default.ContextUpdateMessage), nameof(ContextUpdateMessage));

        private async Task SendJsonAsync(string json, string? messageType)
        {
            try
            {
                if (_webSocket?.State != WebSocketState.Open)
                    return;

                if (messageType != null)
                {
                    var logMessage = json.Length > MESSAGE_LOG_TRUNCATE_LENGTH
                        ? json.Substring(0, MESSAGE_LOG_TRUNCATE_LENGTH) + "..."
                        : json;
                    _logAction(LogLevel.Info, $"[MSG-TX] {messageType}: {logMessage}");
                }

                var buffer = Encoding.UTF8.GetBytes(json);
                await _sendLock.WaitAsync();
                try
                {
                    if (_webSocket?.State == WebSocketState.Open)
                        await _webSocket.SendAsync(new ArraySegment<byte>(buffer), WebSocketMessageType.Text, true, CancellationToken.None);
                }
                finally { _sendLock.Release(); }
            }
            catch (ObjectDisposedException)
            {
                if (!_isDisposed)
                {
                    throw;
                }
            }
            catch (WebSocketException ex)
            {
                ReportTransportError($"WebSocket send failed: {ex.Message}", ex);
                throw;
            }
        }

        private async Task ReceiveMessagesAsync(CancellationToken cancellationToken)
        {
            var buffer = new byte[AUDIO_BUFFER_SIZE];

            try
            {
                _logAction(LogLevel.Info, "[RX-LOOP] Receive loop started");

                while (_webSocket?.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
                {
                    using var messageBuilder = new MemoryStream();
                    WebSocketReceiveResult result;

                    do
                    {
                        result = await _webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);

                        if (result.MessageType == WebSocketMessageType.Text || result.MessageType == WebSocketMessageType.Binary)
                        {
                            messageBuilder.Write(buffer, 0, result.Count);
                        }
                        else if (result.MessageType == WebSocketMessageType.Close)
                        {
                            var closeStatus = result.CloseStatus?.ToString() ?? "Unknown";
                            var closeDescription = result.CloseStatusDescription ?? "No description provided";
                            var closeMessage = $"Connection closed by server: {closeStatus} - {closeDescription}";
                            _logAction(LogLevel.Info, $"[RX-LOOP] Close message received from server - Status: {closeStatus}, Description: {closeDescription}");
                            _setupCompletionSource?.TrySetException(new InvalidOperationException(closeMessage));
                            OnStatusChanged?.Invoke(closeMessage);
                            return;
                        }
                    }
                    while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Text || result.MessageType == WebSocketMessageType.Binary)
                    {
                        var message = Encoding.UTF8.GetString(messageBuilder.ToArray());
                        await ProcessReceivedMessage(message);
                    }
                }

                _logAction(LogLevel.Info, $"[RX-LOOP] Exited loop - WebSocket State: {_webSocket?.State}, Cancelled: {cancellationToken.IsCancellationRequested}");
            }
            catch (OperationCanceledException)
            {
                _logAction(LogLevel.Info, "[RX-LOOP] Receive loop cancelled");
            }
            catch (Exception ex)
            {
                _logAction(LogLevel.Error, $"[RX-LOOP] Error in message receive loop: {ex.Message}");
                _logAction(LogLevel.Error, $"[RX-LOOP] Stack trace: {ex.StackTrace}");
                _setupCompletionSource?.TrySetException(ex);
                OnError?.Invoke($"Message receive error: {ex.Message}");
            }
        }

        private async Task ProcessReceivedMessage(string message)
        {
            try
            {
                using var document = JsonDocument.Parse(message);
                var root = document.RootElement;
                OnEventReceived?.Invoke(root.Clone());
                if (root.TryGetProperty("interactionStatus", out var interaction) || root.TryGetProperty("interaction_status", out interaction))
                {
                    InteractionStatus = interaction.GetString();
                    if (InteractionStatus != null) OnInteractionStatusChanged?.Invoke(InteractionStatus);
                }

                if (root.TryGetProperty("setupComplete", out _))
                {
                    _setupComplete = true;
                    _setupCompletionSource?.TrySetResult(true);
                    _logAction(LogLevel.Info, "Setup complete - ready for interaction");
                    OnStatusChanged?.Invoke("Ready");
                    return;
                }

                if (root.TryGetProperty("usageMetadata", out var usageMetadata))
                {
                    HandleUsageMetadata(usageMetadata);
                }

                if (root.TryGetProperty("sessionResumptionUpdate", out var resumptionUpdate))
                {
                    HandleSessionResumptionUpdate(resumptionUpdate);
                    return;
                }

                if (root.TryGetProperty("goAway", out var goAway))
                {
                    var timeLeft = goAway.TryGetProperty("timeLeft", out var timeLeftElement)
                        ? timeLeftElement.GetString()
                        : null;
                    var status = string.IsNullOrWhiteSpace(timeLeft)
                        ? "Google Live connection will close soon"
                        : $"Google Live connection will close in {timeLeft}";
                    _logAction(LogLevel.Warn, status);
                    OnStatusChanged?.Invoke(status);

                    if (_settings is { EnableSessionResumption: true } &&
                        !string.IsNullOrWhiteSpace(_settings.SessionResumptionHandle) &&
                        !_isDisposed &&
                        Interlocked.CompareExchange(ref _reconnecting, 1, 0) == 0)
                    {
                        _ = ReconnectForSessionResumptionAsync();
                    }
                    return;
                }

                if (root.TryGetProperty("voiceActivity", out var voiceActivity))
                {
                    HandleVoiceActivity(voiceActivity);
                }

                if (root.TryGetProperty("serverContent", out var serverContent))
                {
                    await HandleServerContent(serverContent);
                    return;
                }

                if (root.TryGetProperty("toolCall", out var toolCall))
                {
                    FlushUserTranscript();
                    if (_settings?.Model is GoogleModel.Gemini4Live or GoogleModel.Gemini38Live or GoogleModel.Gemini38LiveExtendedThinking)
                    {
                        var snapshot = toolCall.Clone();
                        var previous = _toolWork;
                        var token = _cts?.Token ?? CancellationToken.None;
                        _toolWork = Task.Run(async () =>
                        {
                            try { await previous.ConfigureAwait(false); await HandleToolCall(snapshot, token).ConfigureAwait(false); }
                            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                            catch (Exception ex) { OnError?.Invoke($"Google tool work failed: {ex.Message}"); }
                        });
                    }
                    else await HandleToolCall(toolCall);
                    return;
                }

                if (root.TryGetProperty("toolCallCancellation", out var cancellation))
                {
                    HandleToolCallCancellation(cancellation);
                    return;
                }

                if (root.TryGetProperty("error", out var error))
                {
                    var errorMessage = error.ToString();
                    _logAction(LogLevel.Error, $"[ERROR-FROM-SERVER] {errorMessage}");
                    _setupCompletionSource?.TrySetException(new InvalidOperationException(errorMessage));
                    OnError?.Invoke($"Server error: {errorMessage}");
                    return;
                }

                _logAction(LogLevel.Info, $"Received unhandled message type: {message}");
            }
            catch (Exception ex)
            {
                _logAction(LogLevel.Error, $"Error processing received message: {ex.Message}");
                OnError?.Invoke($"Message processing error: {ex.Message}");
            }
        }

        private async Task HandleServerContent(JsonElement serverContent)
        {
            if (serverContent.TryGetProperty("interactionStatus", out var interaction) || serverContent.TryGetProperty("interaction_status", out interaction))
            {
                InteractionStatus = interaction.GetString();
                if (InteractionStatus != null) OnInteractionStatusChanged?.Invoke(InteractionStatus);
            }

            if (serverContent.TryGetProperty("interimInputTranscription", out var interimInput))
            {
                if (interimInput.TryGetProperty("text", out var interimTextProp))
                {
                    var interimText = interimTextProp.GetString();
                    if (!string.IsNullOrEmpty(interimText))
                    {
                        var interimLanguage = interimInput.TryGetProperty("languageCode", out var langProp) && langProp.ValueKind == JsonValueKind.String
                            ? langProp.GetString()
                            : _currentUserLanguage;
                        var interimSpeaker = interimInput.TryGetProperty("speakerLabel", out var spkProp) && spkProp.ValueKind == JsonValueKind.String
                            ? spkProp.GetString()
                            : _currentUserSpeaker;
                        OnInterimTranscriptionReceived?.Invoke(interimText);
                        OnStructuredTranscriptionProgress?.Invoke(new StructuredTranscript
                        {
                            ProviderId = "google",
                            ModelId = _settings?.GetModelId(),
                            Text = interimText,
                            Language = interimLanguage,
                            IsFinal = false,
                            IsSpeechFinal = false,
                            AudioStart = _currentActivityStart,
                            Segments = !string.IsNullOrWhiteSpace(interimSpeaker)
                                ? [new TranscriptSegment { Text = interimText, Speaker = interimSpeaker, LocalSpeaker = interimSpeaker, SpeakerScope = TranscriptSpeakerScope.Request }]
                                : Array.Empty<TranscriptSegment>()
                        });
                    }
                }
            }

            if (serverContent.TryGetProperty("inputTranscription", out var inputTranscription))
            {
                if (inputTranscription.TryGetProperty("languageCode", out var langProp) && langProp.ValueKind == JsonValueKind.String)
                {
                    var langValue = langProp.GetString();
                    if (!string.IsNullOrWhiteSpace(langValue))
                    {
                        _currentUserLanguage = langValue;
                    }
                }

                if (inputTranscription.TryGetProperty("speakerLabel", out var speakerProp) && speakerProp.ValueKind == JsonValueKind.String)
                {
                    var speakerValue = speakerProp.GetString();
                    if (!string.IsNullOrWhiteSpace(speakerValue))
                    {
                        _currentUserSpeaker = speakerValue;
                    }
                }

                if (inputTranscription.TryGetProperty("text", out var inputText))
                {
                    var textValue = inputText.GetString();
                    if (!string.IsNullOrEmpty(textValue))
                    {
                        if (_currentUserTranscript.Length == 0)
                        {
                            _logAction(LogLevel.Info, "[VAD] Speech detected - starting user transcription");
                        }
                        _currentUserTranscript.Append(textValue);
                        OnTranscriptionDelta?.Invoke(textValue);
                    }
                }
                if (inputTranscription.TryGetProperty("finished", out var finished) && finished.GetBoolean())
                {
                    FlushUserTranscript();
                }
                else if (_settings != null && IsTranscribeLiveModel(_settings.Model) && _currentUserTranscript.Length > 0)
                {
                    FlushUserTranscript();
                }
            }

            if (serverContent.TryGetProperty("generationComplete", out var generationComplete) && generationComplete.GetBoolean())
            {
                _logAction(LogLevel.Info, "[GENERATION] Model generation complete; playback may still be draining");
                if (_settings != null && IsTranscribeLiveModel(_settings.Model))
                {
                    FlushUserTranscript();
                }
                OnStatusChanged?.Invoke("Generation complete");
            }

            if (serverContent.TryGetProperty("outputTranscription", out var outputTranscription))
            {
                if (outputTranscription.TryGetProperty("text", out var outputText))
                {
                    var textValue = outputText.GetString();
                    if (!string.IsNullOrEmpty(textValue))
                    {
                        _currentTranscript.Append(textValue);
                    }
                }
            }

            if (serverContent.TryGetProperty("interrupted", out var interrupted) && interrupted.GetBoolean())
            {
                _logAction(LogLevel.Info, "Response interrupted by user - discarding remaining audio from interrupted turn");
                _responseInterrupted = true;
                OnInterruptDetected?.Invoke();
                _currentTranscript.Clear();
                _currentModelText.Clear();
                return;
            }

            if (serverContent.TryGetProperty("modelTurn", out var modelTurn))
            {
                FlushUserTranscript();

                if (modelTurn.TryGetProperty("parts", out var parts))
                {
                    foreach (var part in parts.EnumerateArray())
                    {
                        if (part.TryGetProperty("text", out var text))
                        {
                            var isThought = part.TryGetProperty("thought", out var thoughtProp) && thoughtProp.GetBoolean();

                            var textValue = text.GetString();
                            if (!string.IsNullOrEmpty(textValue))
                            {
                                if (isThought)
                                {
                                    _logAction(LogLevel.Info, $"[THOUGHT] {textValue}");
                                }
                                else
                                {
                                    _currentModelText.Append(textValue);
                                }
                            }
                        }

                        if (part.TryGetProperty("inlineData", out var inlineData))
                        {
                            if (inlineData.TryGetProperty("mimeType", out var mimeType) &&
                                mimeType.GetString()?.Contains("audio") == true &&
                                inlineData.TryGetProperty("data", out var data))
                            {
                                var audioData = data.GetString();
                                if (!string.IsNullOrEmpty(audioData))
                                {
                                    if (_responseInterrupted)
                                    {
                                        _logAction(LogLevel.Info, "[AUDIO-RX] Discarding audio chunk from interrupted response");
                                    }
                                    else
                                    {
                                        _audioRxCount++;
                                        if (_audioRxCount % AUDIO_RX_LOG_INTERVAL == 1)
                                        {
                                            _logAction(LogLevel.Info, $"[AUDIO-RX] Received {_audioRxCount} audio chunks from Google");
                                        }
                                        OnAudioReceived?.Invoke(audioData);
                                    }
                                }
                            }
                        }
                    }
                }
            }

            if (serverContent.TryGetProperty("turnComplete", out var turnComplete) && turnComplete.GetBoolean())
            {
                _logAction(LogLevel.Info, "[TURN] Model turn complete - ready for user input");

                if (_responseInterrupted)
                {
                    _logAction(LogLevel.Info, "[TURN] Turn complete after interruption - ready for new response");
                    _responseInterrupted = false;
                }

                FlushUserTranscript();
                FlushAssistantMessage();
            }
        }

        private async Task ReconnectForSessionResumptionAsync()
        {
            try
            {
                var settings = _settings;
                if (settings == null || _isDisposed)
                {
                    return;
                }

                _logAction(LogLevel.Info, "Reconnecting Google Live session transparently using saved resumption handle...");
                OnStatusChanged?.Invoke("Resuming Google Live session...");
                await DisconnectAsync().ConfigureAwait(false);
                if (!_isDisposed)
                {
                    await ConnectAsync(settings).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logAction(LogLevel.Error, $"Automatic Google Live session resumption failed: {ex.Message}");
                OnError?.Invoke($"Session resumption failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _reconnecting, 0);
            }
        }

        private void HandleSessionResumptionUpdate(JsonElement update)
        {
            if (_settings == null ||
                !update.TryGetProperty("resumable", out var resumable) || !resumable.GetBoolean() ||
                !update.TryGetProperty("newHandle", out var handleElement))
            {
                return;
            }

            var handle = handleElement.GetString();
            if (!string.IsNullOrWhiteSpace(handle))
            {
                _settings.SessionResumptionHandle = handle;
                _logAction(LogLevel.Info, "Received resumable Google Live session handle");
            }
        }

        private void HandleVoiceActivity(JsonElement voiceActivity)
        {
            if (voiceActivity.ValueKind != JsonValueKind.Object ||
                !voiceActivity.TryGetProperty("type", out var typeProp) ||
                typeProp.ValueKind != JsonValueKind.String)
            {
                return;
            }

            var type = typeProp.GetString();
            TimeSpan? offset = null;
            if (voiceActivity.TryGetProperty("audioOffset", out var offsetProp) && offsetProp.ValueKind == JsonValueKind.String)
            {
                offset = ParseProtobufDuration(offsetProp.GetString());
            }

            if (string.Equals(type, "ACTIVITY_START", StringComparison.OrdinalIgnoreCase))
            {
                _currentActivityStart = offset;
                _currentActivityEnd = null;
            }
            else if (string.Equals(type, "ACTIVITY_END", StringComparison.OrdinalIgnoreCase))
            {
                _currentActivityEnd = offset;
                if (_settings != null && IsTranscribeLiveModel(_settings.Model) && _currentUserTranscript.Length > 0)
                {
                    FlushUserTranscript();
                }
            }
        }

        internal static TimeSpan? ParseProtobufDuration(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            var trimmed = value.Trim();
            if (trimmed.EndsWith('s') || trimmed.EndsWith('S'))
            {
                trimmed = trimmed[..^1];
            }

            return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
                !double.IsNaN(seconds) && !double.IsInfinity(seconds)
                    ? TimeSpan.FromSeconds(seconds)
                    : null;
        }

        private void FlushUserTranscript()
        {
            if (_currentUserTranscript.Length == 0)
            {
                return;
            }

            var userMessage = _currentUserTranscript.ToString();
            var language = _currentUserLanguage;
            var speaker = _currentUserSpeaker;
            var audioStart = _currentActivityStart;
            var audioEnd = _currentActivityEnd;
            _logAction(LogLevel.Info, $"[USER-COMPLETE] {userMessage}");
            if (_settings != null && IsTranscribeLiveModel(_settings.Model) && OnTranscriptionCompleted != null)
            {
                OnTranscriptionCompleted.Invoke(userMessage);
            }
            else
            {
                OnMessageReceived?.Invoke(ChatMessage.CreateUserMessage(userMessage));
            }

            OnStructuredTranscriptionReceived?.Invoke(new StructuredTranscript
            {
                ProviderId = "google",
                ModelId = _settings?.GetModelId(),
                Text = userMessage,
                Language = language,
                IsFinal = true,
                IsSpeechFinal = true,
                AudioStart = audioStart,
                AudioEnd = audioEnd,
                Segments = !string.IsNullOrWhiteSpace(speaker)
                    ? [new TranscriptSegment
                    {
                        Text = userMessage,
                        Speaker = speaker,
                        LocalSpeaker = speaker,
                        SpeakerScope = TranscriptSpeakerScope.Request,
                        Start = audioStart,
                        End = audioEnd
                    }]
                    : Array.Empty<TranscriptSegment>()
            });

            _currentUserTranscript.Clear();
            _currentUserLanguage = null;
            _currentUserSpeaker = null;
        }

        private void FlushAssistantMessage()
        {
            string transcriptText = ChooseAssistantMessageText();
            if (string.IsNullOrWhiteSpace(transcriptText))
            {
                _currentTranscript.Clear();
                _currentModelText.Clear();
                return;
            }

            _logAction(LogLevel.Info, $"[AI] {transcriptText}");
            OnMessageReceived?.Invoke(ChatMessage.CreateAssistantMessage(transcriptText));
            _currentTranscript.Clear();
            _currentModelText.Clear();
        }

        private string ChooseAssistantMessageText()
        {
            if (string.Equals(_settings?.ResponseModality, "AUDIO", StringComparison.OrdinalIgnoreCase) &&
                _currentTranscript.Length > 0)
            {
                return _currentTranscript.ToString();
            }

            if (_currentModelText.Length > 0)
            {
                return _currentModelText.ToString();
            }

            return _currentTranscript.ToString();
        }

        private async Task HandleToolCall(JsonElement toolCall, CancellationToken cancellationToken = default)
        {
            if (!toolCall.TryGetProperty("functionCalls", out var functionCalls))
                return;

            var responses = new List<FunctionResponse>();

            foreach (var functionCall in functionCalls.EnumerateArray())
            {
                if (!functionCall.TryGetProperty("id", out var idElement) ||
                    !functionCall.TryGetProperty("name", out var nameElement))
                    continue;

                var id = idElement.GetString() ?? "";
                var name = nameElement.GetString() ?? "";
                cancellationToken.ThrowIfCancellationRequested();
                if (_cancelledTools.ContainsKey(id) || !_seenTools.Add(id)) continue;

                _logAction(LogLevel.Info, $"Tool call received: {name} (ID: {id})");

                var tool = _settings?.Tools.FirstOrDefault(t => t.Name == name);

                if (tool != null)
                {
                    try
                    {
                        var argsJson = functionCall.TryGetProperty("args", out var args)
                            ? args.GetRawText()
                            : "{}";

                        _logAction(LogLevel.Info, $"Executing tool: {name}");
                        var result = await tool.ExecuteAsync(argsJson);

                        responses.Add(new FunctionResponse
                        {
                            Id = id,
                            Name = name,
                            Response = new FunctionResponseData { Result = result }
                        });

                        OnMessageReceived?.Invoke(ChatMessage.CreateAssistantMessage($"Calling tool: {name}"));
                        OnMessageReceived?.Invoke(ChatMessage.CreateToolMessage(name, result, id));
                    }
                    catch (Exception ex)
                    {
                        _logAction(LogLevel.Error, $"Error executing tool {name}: {ex.Message}");
                        responses.Add(new FunctionResponse
                        {
                            Id = id,
                            Name = name,
                            Response = new FunctionResponseData { Result = $"Error: {ex.Message}" }
                        });
                    }
                }
                else
                {
                    _logAction(LogLevel.Warn, $"Tool not found: {name}");
                    responses.Add(new FunctionResponse
                    {
                        Id = id,
                        Name = name,
                        Response = new FunctionResponseData { Result = $"Tool not found: {name}" }
                    });
                }
            }

            if (responses.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                responses.RemoveAll(r => _cancelledTools.ContainsKey(r.Id));
                if (responses.Count == 0) return;
                var toolResponse = new ToolResponseMessage
                {
                    ToolResponse = new ToolResponse
                    {
                        FunctionResponses = responses
                    }
                };

                await SendMessageAsync(toolResponse);
                _logAction(LogLevel.Info, $"Sent {responses.Count} tool response(s)");
            }
        }

        private void HandleToolCallCancellation(JsonElement cancellation)
        {
            if (cancellation.TryGetProperty("ids", out var ids))
            {
                var cancelledIds = new List<string>();
                foreach (var id in ids.EnumerateArray())
                {
                    var idValue = id.GetString();
                    if (!string.IsNullOrEmpty(idValue))
                    {
                        cancelledIds.Add(idValue);
                        _cancelledTools.TryAdd(idValue, 0);
                        _pendingToolCalls.Remove(idValue);
                    }
                }

                if (cancelledIds.Count > 0)
                {
                    _logAction(LogLevel.Info, $"Tool calls cancelled: {string.Join(", ", cancelledIds)}");
                }
            }
        }

        /// <summary>
        /// Performs application-defined tasks associated with freeing, releasing, or resetting unmanaged resources asynchronously.
        /// </summary>
        /// <returns>A task that represents the asynchronous dispose operation.</returns>
        public async ValueTask DisposeAsync()
        {
            if (_isDisposed)
                return;

            try
            {
                await DisconnectAsync();

                _webSocket?.Dispose();
                _cts?.Dispose();

                _isDisposed = true;
                _logAction(LogLevel.Info, "Google voice provider disposed");
            }
            catch (Exception ex)
            {
                _logAction(LogLevel.Error, $"Error during disposal: {ex.Message}");
            }
        }
    }
}
