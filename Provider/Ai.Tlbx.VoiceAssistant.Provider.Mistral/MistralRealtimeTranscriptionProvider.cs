using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ai.Tlbx.VoiceAssistant.Interfaces;
using Ai.Tlbx.VoiceAssistant.Models;

namespace Ai.Tlbx.VoiceAssistant.Provider.Mistral;

/// <summary>
/// Streaming WebSocket Speech-to-Text provider for Mistral Voxtral Realtime
/// (<c>voxtral-mini-transcribe-realtime-3-0</c>).
/// </summary>
public sealed class MistralRealtimeTranscriptionProvider : IVoiceProvider
{
    private const int ReceiveBufferSize = 32 * 1024;
    private const int Pcm16BytesPerSecond = 16000 * 2;

    private readonly string _apiKey;
    private readonly Action<LogLevel, string> _log;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly StringBuilder _transcript = new();
    private ClientWebSocket? _webSocket;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private TaskCompletionSource<bool>? _ready;
    private TaskCompletionSource<bool>? _done;
    private MistralRealtimeTranscriptionSettings? _settings;
    private long _inputAudioBytes;
    private bool _disposed;

    public MistralRealtimeTranscriptionProvider(string? apiKey = null, Action<LogLevel, string>? logAction = null)
    {
        _apiKey = apiKey ?? Environment.GetEnvironmentVariable("MISTRAL_API_KEY")
            ?? throw new InvalidOperationException("Mistral API key must be provided or set in MISTRAL_API_KEY environment variable.");
        _log = logAction ?? ((_, _) => { });
    }

    public bool IsConnected => _webSocket?.State == WebSocketState.Open;
    public AudioSampleRate RequiredInputSampleRate => AudioSampleRate.Rate16000;

    public Action<ChatMessage>? OnMessageReceived { get; set; }
    public Action<string>? OnAudioReceived { get; set; }
    public Func<TimeSpan?, Task<bool>>? WaitForPlaybackDrainAsync { get; set; }
    public Action<string>? OnStatusChanged { get; set; }
    public Action<string>? OnError { get; set; }
    public Action? OnInterruptDetected { get; set; }
    public Action<UsageReport>? OnUsageReceived { get; set; }
    public Action<string>? OnTranscriptionDelta { get; set; }
    public Action<string>? OnTranscriptionCompleted { get; set; }

    public async Task ConnectAsync(IVoiceSettings settings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (settings is not MistralRealtimeTranscriptionSettings realtimeSettings)
        {
            throw new ArgumentException("Settings must be MistralRealtimeTranscriptionSettings.", nameof(settings));
        }

        ValidateSettings(realtimeSettings);
        _webSocket?.Dispose();
        _cts?.Dispose();
        _settings = realtimeSettings;
        _inputAudioBytes = 0;
        _transcript.Clear();
        _cts = new CancellationTokenSource();
        _ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _webSocket = new ClientWebSocket();
        _settings.Connection.Apply(_webSocket.Options, _apiKey);

        OnStatusChanged?.Invoke("Connecting to Mistral realtime transcription...");
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        connectCts.CancelAfter(TimeSpan.FromSeconds(10));
        await _webSocket.ConnectAsync(BuildEndpoint(realtimeSettings, _apiKey), connectCts.Token).ConfigureAwait(false);
        _receiveTask = ReceiveLoopAsync(_cts.Token);

        using var readyCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        readyCts.CancelAfter(TimeSpan.FromSeconds(10));
        await _ready.Task.WaitAsync(readyCts.Token).ConfigureAwait(false);

        await SendSessionUpdateAsync(realtimeSettings, _cts.Token).ConfigureAwait(false);
        OnStatusChanged?.Invoke("Mistral realtime transcription ready");
    }

    public async Task DisconnectAsync()
    {
        if (_webSocket?.State == WebSocketState.Open)
        {
            try
            {
                await SendTextAsync("{\"type\":\"input_audio.end\"}", CancellationToken.None).ConfigureAwait(false);
                if (_done != null)
                {
                    using var flushCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await _done.Task.WaitAsync(flushCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                _log(LogLevel.Warn, "Timed out waiting for Mistral's final realtime transcript.");
            }
            catch (WebSocketException ex)
            {
                _log(LogLevel.Warn, $"Could not finalize Mistral realtime transcription: {ex.Message}");
            }
        }

        _cts?.Cancel();
        if (_webSocket?.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Transcription complete", CancellationToken.None).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
            }
        }

        if (_receiveTask != null)
        {
            try
            {
                await _receiveTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        PublishMeasuredUsage();
        OnStatusChanged?.Invoke("Disconnected");
    }

    public async Task UpdateSettingsAsync(IVoiceSettings settings)
    {
        if (settings is not MistralRealtimeTranscriptionSettings realtimeSettings)
        {
            throw new ArgumentException("Settings must be MistralRealtimeTranscriptionSettings.", nameof(settings));
        }

        ValidateSettings(realtimeSettings);
        if (IsConnected)
        {
            await DisconnectAsync().ConfigureAwait(false);
            await ConnectAsync(realtimeSettings).ConfigureAwait(false);
        }
        else
        {
            _settings = realtimeSettings;
        }
    }

    public async Task ProcessAudioAsync(string base64Audio)
    {
        if (!IsConnected || string.IsNullOrWhiteSpace(base64Audio))
        {
            return;
        }

        var byteCount = Convert.FromBase64String(base64Audio).Length;
        var payload = new JsonObject
        {
            ["type"] = "input_audio.append",
            ["audio"] = base64Audio
        };
        await SendTextAsync(payload.ToJsonString(), _cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
        Interlocked.Add(ref _inputAudioBytes, byteCount);
    }

    public Task SendInterruptAsync() => Task.CompletedTask;
    public Task InjectConversationHistoryAsync(IEnumerable<ChatMessage> messages) => Task.CompletedTask;

    private async Task SendSessionUpdateAsync(MistralRealtimeTranscriptionSettings settings, CancellationToken cancellationToken)
    {
        var session = new JsonObject
        {
            ["audio_format"] = new JsonObject
            {
                ["encoding"] = "pcm_s16le",
                ["sample_rate"] = 16000
            }
        };
        if (!string.IsNullOrWhiteSpace(settings.Language))
        {
            session["language"] = settings.Language;
        }
        if (settings.TargetStreamingDelayMs.HasValue)
        {
            session["target_streaming_delay_ms"] = settings.TargetStreamingDelayMs.Value;
        }

        var message = new JsonObject
        {
            ["type"] = "session.update",
            ["session"] = session
        };
        await SendTextAsync(message.ToJsonString(), cancellationToken).ConfigureAwait(false);
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[ReceiveBufferSize];
        try
        {
            while (_webSocket?.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await _webSocket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }

                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    ProcessReceivedMessage(Encoding.UTF8.GetString(message.ToArray()));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _ready?.TrySetException(ex);
            OnError?.Invoke($"Mistral realtime transcription receive error: {ex.Message}");
            _log(LogLevel.Error, $"Mistral realtime transcription receive error: {ex.Message}");
        }
    }

    private void ProcessReceivedMessage(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;

        switch (type)
        {
            case "session.created":
                _ready?.TrySetResult(true);
                break;
            case "session.updated":
                break;
            case "transcription.text.delta":
                if (root.TryGetProperty("text", out var textElement) || root.TryGetProperty("delta", out textElement))
                {
                    var delta = textElement.GetString();
                    if (!string.IsNullOrEmpty(delta))
                    {
                        _transcript.Append(delta);
                        OnTranscriptionDelta?.Invoke(delta);
                    }
                }
                break;
            case "transcription.done":
                var finalText = root.TryGetProperty("text", out var doneText) ? doneText.GetString() : null;
                if (string.IsNullOrWhiteSpace(finalText))
                {
                    finalText = _transcript.ToString();
                }
                _transcript.Clear();
                if (!string.IsNullOrWhiteSpace(finalText))
                {
                    OnTranscriptionCompleted?.Invoke(finalText);
                }
                _done?.TrySetResult(true);
                break;
            case "error":
                var error = root.TryGetProperty("error", out var errorObject) && errorObject.TryGetProperty("message", out var nestedMessage)
                    ? nestedMessage.GetString()
                    : root.TryGetProperty("message", out var messageElement) ? messageElement.GetString() : json;
                var errorMessage = error ?? "Unknown Mistral realtime transcription error";
                _ready?.TrySetException(new InvalidOperationException(errorMessage));
                OnError?.Invoke(errorMessage);
                _log(LogLevel.Error, errorMessage);
                break;
            default:
                _log(LogLevel.Info, $"Unhandled Mistral realtime transcription event: {type}");
                break;
        }
    }

    public static Uri BuildEndpoint(MistralRealtimeTranscriptionSettings settings, string? apiKey = null)
    {
        return settings.Connection.BuildUri($"model={Uri.EscapeDataString(settings.ModelId)}", apiKey);
    }

    private static void ValidateSettings(MistralRealtimeTranscriptionSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.ModelId);
        if (settings.TargetStreamingDelayMs is < 0 or > 10000)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "TargetStreamingDelayMs must be between 0 and 10000 ms.");
        }
    }

    private async Task SendTextAsync(string json, CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_webSocket?.State == WebSocketState.Open)
            {
                await _webSocket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private void PublishMeasuredUsage()
    {
        var bytes = Interlocked.Exchange(ref _inputAudioBytes, 0);
        if (bytes <= 0)
        {
            return;
        }

        OnUsageReceived?.Invoke(new UsageReport
        {
            ProviderId = "mistral",
            ModelId = _settings?.ModelId ?? MistralRealtimeTranscriptionSettings.DefaultModelId,
            OperationType = UsageOperationType.Transcription,
            MeasurementSource = UsageMeasurementSource.ClientMeasured,
            InputAudioDuration = TimeSpan.FromSeconds(bytes / (double)Pcm16BytesPerSecond),
            IsEstimated = true
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await DisconnectAsync().ConfigureAwait(false);
        _webSocket?.Dispose();
        _cts?.Dispose();
        _sendLock.Dispose();
        _disposed = true;
    }
}
