// WebAudioAccess.cs
using Ai.Tlbx.VoiceAssistant.Interfaces;
using Ai.Tlbx.VoiceAssistant.Models;
using Microsoft.JSInterop;
using System.Text.Json;
using System.Threading.Channels;

namespace Ai.Tlbx.VoiceAssistant.Hardware.Web
{
    public class WebAudioAccess : IAudioHardwareAccess
    {
        private readonly IJSRuntime _jsRuntime;
        private IJSObjectReference? _audioModule;

        // Channel-based audio queue - eliminates race conditions with Task.Run
        private sealed record PlaybackCommand(string? Audio, int SampleRate, long Generation, long Sequence,
            TaskCompletionSource<bool>? Drain = null, int TimeoutMs = 0);
        private readonly Channel<PlaybackCommand> _audioChannel;
        private readonly object _playbackLock = new();
        private readonly HashSet<TaskCompletionSource<bool>> _playbackDrains = new();
        private static long _generationSource = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private long _playbackGeneration = Interlocked.Increment(ref _generationSource);
        private long _playbackSequence;
        private long _failedPlaybackGeneration = -1;
        private Task? _audioProcessorTask;
        private CancellationTokenSource? _audioProcessorCts;

        private bool _isRecording = false;
        private bool _isAudioInitialized = false;
        private bool _supportsBatchPlayback = false;
        private bool _playbackSessionLogged = false;
        private bool _playbackSmoothingEnabled = true;
        
        // Add these fields for recording        
        private MicrophoneAudioReceivedEventHandler? _audioDataReceivedHandler;
        private int _audioDataCallCount = 0;
        
        // Store a reference to the DotNetObjectReference to prevent it from being garbage collected
        private DotNetObjectReference<WebAudioAccess>? _dotNetReference;

        // Store the selected microphone device id
        private string? _selectedMicrophoneId = null;
        
        // Store the current diagnostic level
        private DiagnosticLevel _diagnosticLevel = DiagnosticLevel.Basic;
        
        // Logging
        private Action<LogLevel, string>? _logAction;
        
        private long _recordingGeneration;

        // Event for audio errors
        public event EventHandler<string>? AudioError;

        public WebAudioAccess(IJSRuntime jsRuntime)
        {
            _jsRuntime = jsRuntime;

            // Unbounded channel ensures we never block on write, single reader for ordering
            _audioChannel = Channel.CreateUnbounded<PlaybackCommand>(
                new UnboundedChannelOptions { SingleReader = true });
        }

        /// <summary>
        /// Sets the logging action for this hardware component.
        /// </summary>
        /// <param name="logAction">Action to be called with log level and message.</param>
        public void SetLogAction(Action<LogLevel, string> logAction)
        {
            _logAction = logAction;
        }

        /// <summary>
        /// Logs a message with the specified log level.
        /// </summary>
        /// <param name="level">The log level.</param>
        /// <param name="message">The message to log.</param>
        private void Log(LogLevel level, string message)
        {
            _logAction?.Invoke(level, $"[WebAudioAccess] {message}");
        }

        private async Task LoadJavaScriptModule()
        {
            if (_audioModule == null)
            {
                try
                {
                    // Try to import as a module
                    _audioModule = await _jsRuntime.InvokeAsync<IJSObjectReference>("import", "./js/webAudioAccess.js");
                    Log(LogLevel.Info, "Successfully imported webAudioAccess.js as a module");
                }
                catch (Exception importEx)
                {
                    Log(LogLevel.Warn, $"Module import failed: {importEx.Message}");
                    
                    try
                    {
                        // Then try accessing via global window.audioInterop
                        Log(LogLevel.Info, "Trying window.audioInterop");
                        _audioModule = await _jsRuntime.InvokeAsync<IJSObjectReference>("eval", "window.audioInterop");
                        
                        if (_audioModule == null)
                        {
                            throw new InvalidOperationException("window.audioInterop is null or undefined");
                        }
                        
                        Log(LogLevel.Info, "Successfully accessed webAudioAccess.js via window.audioInterop");
                    }
                    catch (Exception globalEx)
                    {
                        Log(LogLevel.Error, $"Both module import and global access failed. Import error: {importEx.Message}, Global error: {globalEx.Message}");
                        throw new InvalidOperationException($"Failed to load audio module: {globalEx.Message}");
                    }
                }

                // Set .NET reference in JavaScript
                if (_audioModule != null)
                {
                    var objRef = DotNetObjectReference.Create(this);
                    await _audioModule.InvokeVoidAsync("setDotNetReference", objRef);
                    if (!await SetPlaybackSmoothingEnabledAsync(_playbackSmoothingEnabled))
                        throw new InvalidOperationException("Could not initialize playback smoothing.");
                    _supportsBatchPlayback = true;
                    Log(LogLevel.Info, "Successfully set DotNet reference");
                }
            }
        }

        public async Task InitAudioAsync()
        {
            if (_isAudioInitialized && _audioModule != null)
            {
                StartAudioProcessor();
                return;
            }

            try
            {
                // First ensure the JavaScript module is loaded
                await LoadJavaScriptModule();
                
                if (_audioModule == null)
                {
                    throw new InvalidOperationException("Failed to load JavaScript audio module");
                }
                    
                // Make sure audio permissions are properly requested and the AudioContext is activated
                try
                {
                    var permissionResult = await _audioModule.InvokeAsync<bool>("initAudioWithUserInteraction");
                    if (!permissionResult)
                    {
                        throw new InvalidOperationException("Failed to initialize audio system. Microphone permission might be denied.");
                    }
                    _isAudioInitialized = true;
                    Log(LogLevel.Info, "Successfully initialized audio with user interaction");
                    
                    // Set the diagnostic level now that the module is initialized
                    await _audioModule.InvokeVoidAsync("setDiagnosticLevel", (int)_diagnosticLevel);
                    Log(LogLevel.Info, $"Diagnostic level set to: {_diagnosticLevel}");

                    // Start the audio processor task (single consumer for the channel)
                    StartAudioProcessor();
                }
                catch (Exception initEx)
                {
                    Log(LogLevel.Error, $"Error initializing audio with user interaction: {initEx.Message}");
                    throw new InvalidOperationException($"Failed to initialize audio: {initEx.Message}");
                }
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("JavaScript interop calls cannot be issued at this time"))
            {
                // This happens during prerendering in Blazor
                // Just silently fail and let the caller handle it
                throw new InvalidOperationException("JavaScript interop calls cannot be issued during prerendering");
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"Error initializing audio: {ex.Message}");
                await OnAudioError($"Audio initialization failed: {ex.Message}");
                throw;
            }
        }

        [JSInvokable]
        public Task OnAudioError(string errorMessage)
        {
            Log(LogLevel.Error, $"Audio error from JavaScript: {errorMessage}");
            AudioError?.Invoke(this, errorMessage);
            return Task.CompletedTask;
        }

        [JSInvokable]
        public Task OnJavaScriptDiagnostic(string diagnosticJson)
        {
            try
            {
                using var doc = JsonDocument.Parse(diagnosticJson);
                var diagnostic = doc.RootElement;

                var timestamp = diagnostic.GetProperty("timestamp").GetString();
                var message = diagnostic.GetProperty("message").GetString() ?? "";
                var dataJson = diagnostic.TryGetProperty("data", out var dataElement) && dataElement.ValueKind != JsonValueKind.Null
                    ? dataElement.GetString()
                    : null;

                // Only log important JS diagnostic messages (errors, warnings, or significant events)
                if (message.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                    message.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                    message.Contains("Audio system fully initialized", StringComparison.OrdinalIgnoreCase))
                {
                    var logMessage = $"[JS-DIAG] {message}";
                    if (!string.IsNullOrEmpty(dataJson))
                    {
                        Log(LogLevel.Info, $"{logMessage} | Data: {dataJson}");
                    }
                    else
                    {
                        Log(LogLevel.Info, logMessage);
                    }
                }
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"Error processing JavaScript diagnostic: {ex.Message}");
            }

            return Task.CompletedTask;
        }

        [JSInvokable]
        public Task OnAudioDataAvailable(string base64EncodedPcm16Audio, long recordingGeneration = 0)
        {
            if (recordingGeneration != _recordingGeneration) return Task.CompletedTask;
            // Use counters to reduce logging noise
            _audioDataCallCount++;
            
            // Only log every 50th call to reduce noise
            if (_audioDataCallCount % 50 == 1)
            {
                Log(LogLevel.Info, $"OnAudioDataAvailable called {_audioDataCallCount} times, data length: {base64EncodedPcm16Audio?.Length ?? 0}");
            }

            if (_audioDataReceivedHandler == null)
            {
                if (_audioDataCallCount % 50 == 1)
                {
                    Log(LogLevel.Warn, "_audioDataReceivedHandler is null");
                }
                return Task.CompletedTask;
            }

            if (string.IsNullOrEmpty(base64EncodedPcm16Audio))
            {
                if (_audioDataCallCount % 50 == 1)
                {
                    Log(LogLevel.Warn, "Received empty audio data");
                }
                return Task.CompletedTask;
            }

            try
            {
                if (_audioDataCallCount % 50 == 1)
                {
                    Log(LogLevel.Info, $"[AUDIO-CAPTURE] Invoking handler with audio data: {base64EncodedPcm16Audio.Length} bytes");
                }
                _audioDataReceivedHandler.Invoke(this, new MicrophoneAudioReceivedEventArgs(base64EncodedPcm16Audio));
                if (_audioDataCallCount % 50 == 1)
                {
                    Log(LogLevel.Info, $"[AUDIO-CAPTURE] Handler invoked successfully");
                }
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"Error invoking _audioDataReceivedHandler: {ex.Message}");
                AudioError?.Invoke(this, "Microphone audio callback failed.");
                throw;
            }

            return Task.CompletedTask;
        }

        [JSInvokable]
        public Task OnRecordingStateChanged(bool isRecording)
        {
            Log(LogLevel.Info, $"OnRecordingStateChanged: {isRecording}");
            _isRecording = isRecording;
            return Task.CompletedTask;
        }

        public bool PlayAudio(string base64EncodedPcm16Audio, int sampleRate = 24000)
        {
            if (_audioModule == null)
                return false;

            if (string.IsNullOrEmpty(base64EncodedPcm16Audio))
                return false;

            // Non-blocking write to channel - processor task handles playback
            lock (_playbackLock)
                return _audioChannel.Writer.TryWrite(new(base64EncodedPcm16Audio, sampleRate,
                    _playbackGeneration, ++_playbackSequence));
        }

        private void StartAudioProcessor()
        {
            if (_audioProcessorTask != null)
                return;

            _audioProcessorCts = new CancellationTokenSource();
            _audioProcessorTask = ProcessAudioChannelAsync(_audioProcessorCts.Token);
            Log(LogLevel.Info, "Audio processor task started");
        }

        private async Task ProcessAudioChannelAsync(CancellationToken ct)
        {
            const int MaxBatchChunks = 16;
            PlaybackCommand? carryOver = null;
            var batch = new List<string>(MaxBatchChunks);

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    PlaybackCommand command;
                    if (carryOver != null)
                    {
                        command = carryOver;
                        carryOver = null;
                    }
                    else
                    {
                        if (!await _audioChannel.Reader.WaitToReadAsync(ct))
                            break;
                        if (!_audioChannel.Reader.TryRead(out command!))
                            continue;
                    }

                    if (command.Generation != Volatile.Read(ref _playbackGeneration))
                    {
                        command.Drain?.TrySetResult(false);
                        continue;
                    }
                    if (command.Drain != null)
                    {
                        if (command.Drain.Task.IsCompleted) continue;
                        // Send the fence after all earlier submissions, but keep consuming so
                        // a clear or later audio never waits behind a suspended audio device.
                        _ = CompletePlaybackDrainAsync(command, ct);
                        continue;
                    }
                    if (!_playbackSessionLogged)
                    {
                        Log(LogLevel.Info, "Audio playback session started");
                        _playbackSessionLogged = true;
                    }

                    // Coalesce immediately available consecutive chunks of the same generation/sampleRate
                    // into a single JSInterop roundtrip to eliminate SignalR per-chunk starvation.
                    batch.Clear();
                    batch.Add(command.Audio!);
                    if (_supportsBatchPlayback)
                    {
                        while (batch.Count < MaxBatchChunks && _audioChannel.Reader.TryRead(out var next))
                        {
                            if (next.Generation != Volatile.Read(ref _playbackGeneration))
                            {
                                next.Drain?.TrySetResult(false);
                                continue;
                            }
                            if (next.Drain == null && next.Generation == command.Generation && next.SampleRate == command.SampleRate)
                            {
                                batch.Add(next.Audio!);
                            }
                            else
                            {
                                carryOver = next;
                                break;
                            }
                        }
                    }

                    try
                    {
                        if (_audioModule != null)
                        {
                            bool accepted;
                            if (batch.Count > 1)
                            {
                                accepted = await _audioModule.InvokeAsync<bool>("playAudioBatch", ct,
                                    batch.ToArray(), command.SampleRate, command.Generation, command.Sequence);
                            }
                            else
                            {
                                accepted = await _audioModule.InvokeAsync<bool>("playAudio", ct,
                                    command.Audio, command.SampleRate, command.Generation, command.Sequence);
                            }
                            if (!accepted && command.Generation == Volatile.Read(ref _playbackGeneration))
                                throw new InvalidOperationException("Browser rejected an audio chunk.");
                        }
                    }
                    catch (JSDisconnectedException)
                    {
                        // Circuit disconnected - drain remaining items and stop
                        carryOver?.Drain?.TrySetResult(false);
                        carryOver = null;
                        while (_audioChannel.Reader.TryRead(out var pending)) pending.Drain?.TrySetResult(false);
                        break;
                    }
                    catch (Exception ex)
                    {
                        Volatile.Write(ref _failedPlaybackGeneration, command.Generation);
                        Log(LogLevel.Error, $"Error playing audio chunk: {ex.Message}");
                        AudioError?.Invoke(this, $"Error playing audio: {ex.Message}");
                        // Continue processing next chunk
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal cancellation during shutdown
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"Audio processor error: {ex.Message}");
            }

            Log(LogLevel.Info, "Audio processor task stopped");
        }

        public async Task<bool> StartRecordingAudio(MicrophoneAudioReceivedEventHandler audioDataReceivedHandler, AudioSampleRate targetSampleRate = AudioSampleRate.Rate24000)
        {
            try
            {
                // Don't start if already recording
                if (_isRecording)
                {
                    Log(LogLevel.Warn, "Already recording, ignoring start request");
                    return true;
                }

                // Reset playback session logging for new recording session
                _playbackSessionLogged = false;

                if (_audioModule == null)
                {
                    await InitAudioAsync();
                }

                if (_audioModule == null)
                {
                    throw new InvalidOperationException("Audio module couldn't be initialized");
                }

                // Set handler
                _audioDataReceivedHandler = audioDataReceivedHandler;

                // Create the .NET reference if not already done
                if (_dotNetReference == null)
                {
                    _dotNetReference = DotNetObjectReference.Create(this);
                }

                // Start recording in JavaScript with the selected device and target sample rate
                try
                {
                    var sampleRateHz = (int)targetSampleRate;
                    Log(LogLevel.Info, $"Starting recording with JS - device: {_selectedMicrophoneId ?? "default"}, targetSampleRate: {sampleRateHz}Hz");
                    var result = await _audioModule.InvokeAsync<bool>("startRecording", _dotNetReference, 500, _selectedMicrophoneId, sampleRateHz, ++_recordingGeneration);
                    
                    if (result)
                    {
                        Log(LogLevel.Info, "Recording started successfully");
                        _isRecording = true;
                        return true;
                    }
                    else
                    {
                        Log(LogLevel.Error, "Failed to start recording from JS");
                        CleanupRecording();
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    Log(LogLevel.Error, $"Exception while starting recording: {ex.Message}");
                    
                    // Get diagnostic information when recording fails
                    var diagnostics = await GetDiagnosticsAsync();
                    if (diagnostics != null)
                    {
                        Log(LogLevel.Error, $"Diagnostics when recording failed: {diagnostics}");
                    }
                    
                    await OnAudioError($"Failed to start recording: {ex.Message}");
                    CleanupRecording();
                    return false;
                }
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"Exception in StartRecordingAudio: {ex.Message}");
                
                // Get diagnostic information when recording fails completely
                var diagnostics = await GetDiagnosticsAsync();
                if (diagnostics != null)
                {
                    Log(LogLevel.Error, $"Diagnostics when recording failed completely: {diagnostics}");
                }
                
                await OnAudioError($"Microphone access failed: {ex.Message}");
                return false;
            }
        }

        [JSInvokable]
        public Task ReceiveAudioData(string base64EncodedPcm16Audio)
        {
            // Log that the method was called using console logging
            // Reduced logging - this is called frequently
            // Log(LogLevel.Info, $"ReceiveAudioData called, data length: {base64EncodedPcm16Audio?.Length ?? 0}");

            try
            {
                // Check if the handler is null
                if (_audioDataReceivedHandler == null)
                {
                    Log(LogLevel.Error, "Error: _audioDataReceivedHandler is null");
                    return Task.CompletedTask;
                }

                // Check if the data is valid
                if (string.IsNullOrEmpty(base64EncodedPcm16Audio))
                {
                    Log(LogLevel.Warn, "Error: Received empty audio data");
                    return Task.CompletedTask;
                }

                // Invoke the callback with the received audio data
                _audioDataReceivedHandler.Invoke(this, new MicrophoneAudioReceivedEventArgs(base64EncodedPcm16Audio));
                // Reduced logging - success is normal
                // Log(LogLevel.Info, "Successfully invoked _audioDataReceivedHandler");
            }
            catch (Exception ex)
            {
                // Log the error with console logging
                Log(LogLevel.Error, $"Error in ReceiveAudioData: {ex.Message}");
                Log(LogLevel.Error, $"Stack trace: {ex.StackTrace}");
            }

            return Task.CompletedTask;
        }

        public async Task<bool> StopRecordingAudio()
        {
            if (_audioModule == null) return false;

            if (!_isRecording)
            {
                return false;
            }

            try
            {
                bool success = await _audioModule.InvokeAsync<bool>("stopRecording");
                CleanupRecording();
                return success;
            }
            catch (JSDisconnectedException)
            {
                // Handle circuit disconnection gracefully
                CleanupRecording();
                AudioError?.Invoke(this, "Browser disconnected before capture stop acknowledgment.");
                return false;
            }
            catch (JSException)
            {
                // Handle JavaScript errors gracefully (e.g., if audio context is already closed or JSON conversion issues)
                // This is expected when stopping recording in some browser states
                CleanupRecording();
                AudioError?.Invoke(this, "Browser capture stop failed.");
                return false;
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"Unexpected error stopping recording: {ex.Message}");
                CleanupRecording();
                return false;
            }
        }

        private void CleanupRecording()
        {
            _isRecording = false;
            
            // Don't dispose the DotNetObjectReference here, as we might use it again
            _audioDataReceivedHandler = null;
            _recordingGeneration++;
        }

        public async Task ClearAudioQueueAsync()
        {
            long generation;
            lock (_playbackLock)
            {
                generation = Interlocked.Increment(ref _generationSource);
                Volatile.Write(ref _playbackGeneration, generation);
                _playbackSequence = 0;
                foreach (var drain in _playbackDrains) drain.TrySetResult(false);
                _playbackDrains.Clear();
            }
            // The single consumer discards old-generation commands. Never read from
            // its channel here: that breaks the SingleReader contract.
            _playbackSessionLogged = false;

            // Stop any current audio playback in JS
            if (_audioModule != null)
            {
                try
                {
                    await _audioModule.InvokeVoidAsync("stopAudioPlayback", generation);
                }
                catch (JSDisconnectedException)
                {
                    // Circuit disconnected - already cleared channel above
                }
                catch (Exception)
                {
                    // JS call failed but channel is cleared
                }
            }
        }

        public async Task<List<AudioDeviceInfo>> GetAvailableMicrophonesAsync()
        {
            if (_audioModule == null)
            {
                // Only load the JS module, don't initialize audio context to avoid Bluetooth SCO activation
                await LoadJavaScriptModule();
            }

            if (_audioModule == null)
            {
                Log(LogLevel.Error, "Cannot get available microphones: audio module is null");
                return new List<AudioDeviceInfo>();
            }

            try
            {
                var json = await _audioModule.InvokeAsync<string>("getAvailableMicrophonesJson");
                var devices = JsonSerializer.Deserialize(json, WebAudioJsonContext.Default.ListAudioDeviceInfo)
                              ?? new List<AudioDeviceInfo>();
                Log(LogLevel.Info, $"Found {devices.Count} microphone devices");
                return devices;
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"Error getting available microphones: {ex.Message}");
                await OnAudioError($"Failed to get microphone list: {ex.Message}");
                return new List<AudioDeviceInfo>();
            }
        }

        public async Task<List<AudioDeviceInfo>> RequestMicrophonePermissionAndGetDevicesAsync()
        {
            if (_audioModule == null)
            {
                await LoadJavaScriptModule();
            }

            if (_audioModule == null)
            {
                Log(LogLevel.Error, "Cannot request microphone permission: audio module is null");
                return new List<AudioDeviceInfo>();
            }

            try
            {
                var json = await _audioModule.InvokeAsync<string>("requestMicrophonePermissionAndGetDevicesJson");
                var devices = JsonSerializer.Deserialize(json, WebAudioJsonContext.Default.ListAudioDeviceInfo)
                              ?? new List<AudioDeviceInfo>();
                Log(LogLevel.Info, $"Found {devices.Count} microphone devices after permission request");
                return devices;
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"Error requesting microphone permission: {ex.Message}");
                await OnAudioError($"Failed to request microphone permission: {ex.Message}");
                return new List<AudioDeviceInfo>();
            }
        }

        public async Task<bool> SetMicrophoneDeviceAsync(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId))
            {
                Log(LogLevel.Error, "Cannot set microphone device: deviceId is null or empty");
                return false;
            }

            if (_audioModule == null)
            {
                await InitAudioAsync();
            }

            if (_audioModule == null)
            {
                Log(LogLevel.Error, "Cannot set microphone device: audio module is null");
                return false;
            }

            try
            {
                _selectedMicrophoneId = deviceId;
                Log(LogLevel.Info, $"Microphone device set to: {deviceId}");
                return true;
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"Error setting microphone device: {ex.Message}");
                await OnAudioError($"Failed to set microphone device: {ex.Message}");
                return false;
            }
        }

        public async Task<string?> GetCurrentMicrophoneDeviceAsync()
        {
            await Task.CompletedTask;
            return _selectedMicrophoneId;
        }

        /// <summary>
        /// Gets comprehensive diagnostic information from the JavaScript audio system.
        /// </summary>
        /// <returns>JSON string containing diagnostic information or null if unavailable.</returns>
        public async Task<string?> GetDiagnosticsAsync()
        {
            if (_audioModule == null)
            {
                Log(LogLevel.Error, "Cannot get diagnostics: audio module is null");
                return null;
            }

            try
            {
                var diagnostics = await _audioModule.InvokeAsync<object>("getDiagnostics");
                Log(LogLevel.Info, $"Retrieved diagnostics: {diagnostics}");
                return diagnostics?.ToString();
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"Error getting diagnostics: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Sets the diagnostic logging level for the JavaScript audio system.
        /// </summary>
        /// <param name="level">The diagnostic level to set.</param>
        /// <returns>True if successful, false otherwise.</returns>
        public async Task<bool> SetDiagnosticLevelAsync(DiagnosticLevel level)
        {
            if (_audioModule == null)
            {
                Log(LogLevel.Error, "Cannot set diagnostic level: audio module is null");
                // Store the level for when the module is initialized
                _diagnosticLevel = level;
                return true;
            }

            try
            {
                await _audioModule.InvokeVoidAsync("setDiagnosticLevel", (int)level);
                _diagnosticLevel = level;
                Log(LogLevel.Info, $"Diagnostic level set to: {level}");
                return true;
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"Error setting diagnostic level: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Gets the current diagnostic logging level.
        /// </summary>
        /// <returns>The current diagnostic level.</returns>
        public async Task<DiagnosticLevel> GetDiagnosticLevelAsync()
        {
            await Task.CompletedTask;
            return _diagnosticLevel;
        }

        /// <summary>Whether 5 ms playback start/resume and underrun transitions are enabled (default: true).</summary>
        public bool PlaybackSmoothingEnabled => _playbackSmoothingEnabled;

        /// <summary>
        /// Enables or bypasses the 5 ms PCM playback transitions. May be set before initialization
        /// or during playback. Preserves queued PCM, resampling state and the 60 ms prebuffer.
        /// Does not affect browser-direct WebRTC providers.
        /// </summary>
        public async Task<bool> SetPlaybackSmoothingEnabledAsync(bool enabled)
        {
            try
            {
                if (_audioModule != null && !await _audioModule.InvokeAsync<bool>("setPlaybackSmoothingEnabled", enabled))
                    return false;
                _playbackSmoothingEnabled = enabled;
                return true;
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"Could not change playback smoothing: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Sets the playback EQ preset. Available presets:
        /// flat (default), clarity, presence, brightness, warm, broadcast, demud, bathtub, loudness
        /// </summary>
        public async Task<bool> SetPlaybackEqPresetAsync(string presetName)
        {
            if (_audioModule == null)
            {
                Log(LogLevel.Warn, "Cannot set EQ preset: audio module is null");
                return false;
            }

            try
            {
                var result = await _audioModule.InvokeAsync<bool>("setPlaybackEqPreset", presetName);
                Log(LogLevel.Info, $"Playback EQ preset set to: {presetName} (success: {result})");
                return result;
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"Error setting playback EQ preset: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Gets the available playback EQ presets as a JSON string.
        /// </summary>
        public async Task<string?> GetPlaybackEqPresetsAsync()
        {
            if (_audioModule == null)
            {
                Log(LogLevel.Warn, "Cannot get EQ presets: audio module is null");
                return null;
            }

            try
            {
                return await _audioModule.InvokeAsync<string>("getPlaybackEqPresets");
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"Error getting playback EQ presets: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Waits until all queued audio has been played back.
        /// </summary>
        /// <param name="timeout">Maximum time to wait.</param>
        /// <returns>True if playback completed, false if timed out.</returns>
        public async Task<bool> WaitForPlaybackDrainAsync(TimeSpan? timeout = null)
        {
            var maxWait = timeout ?? TimeSpan.FromSeconds(30);
            if (_audioModule == null || maxWait <= TimeSpan.Zero) return false;
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_playbackLock)
            {
                if (!_audioChannel.Writer.TryWrite(new(null, 0, _playbackGeneration, _playbackSequence,
                    completion, (int)Math.Min(int.MaxValue, maxWait.TotalMilliseconds)))) return false;
                _playbackDrains.Add(completion);
            }
            try { return await completion.Task.WaitAsync(maxWait); }
            catch (TimeoutException) { completion.TrySetResult(false); return false; }
            finally { lock (_playbackLock) _playbackDrains.Remove(completion); }
        }

        private async Task CompletePlaybackDrainAsync(PlaybackCommand command, CancellationToken ct)
        {
            try
            {
                var drained = _audioModule != null && await _audioModule.InvokeAsync<bool>(
                    "waitForPlaybackDrain", ct, command.Generation, command.TimeoutMs);
                command.Drain!.TrySetResult(drained && command.Generation == Volatile.Read(ref _playbackGeneration)
                    && command.Generation != Volatile.Read(ref _failedPlaybackGeneration));
            }
            catch (Exception ex)
            {
                Log(LogLevel.Warn, $"Playback drain failed: {ex.Message}");
                command.Drain!.TrySetResult(false);
            }
        }

        async ValueTask IAsyncDisposable.DisposeAsync()
        {
            lock (_playbackLock)
            {
                _audioChannel.Writer.TryComplete();
                foreach (var drain in _playbackDrains) drain.TrySetResult(false);
                _playbackDrains.Clear();
            }
            // Stop the audio processor task
            if (_audioProcessorCts != null)
            {
                _audioProcessorCts.Cancel();

                if (_audioProcessorTask != null)
                {
                    try
                    {
                        await _audioProcessorTask;
                    }
                    catch
                    {
                        // Task cancellation expected
                    }
                }

                _audioProcessorCts.Dispose();
                _audioProcessorCts = null;
                _audioProcessorTask = null;
            }

            // Make sure recording is stopped
            if (_isRecording)
            {
                try
                {
                    await StopRecordingAudio();
                }
                catch (JSDisconnectedException)
                {
                    // Circuit already disconnected, can't stop recording via JS
                    _isRecording = false;
                    _audioDataReceivedHandler = null;
                }
                catch (Exception)
                {
                    // Handle silently
                }
            }

            // Dispose the .NET reference
            if (_dotNetReference != null)
            {
                try
                {
                    _dotNetReference.Dispose();
                }
                catch (Exception ex)
                {
                    Log(LogLevel.Error, $"Error disposing DotNetObjectReference: {ex.Message}");
                }
                finally
                {
                    _dotNetReference = null;
                }
            }

            // Dispose the JS module
            if (_audioModule != null)
            {
                try
                {
                    await _audioModule.DisposeAsync();
                }
                catch (JSDisconnectedException)
                {
                    // Circuit already disconnected, can't dispose via JS
                }
                catch (Exception)
                {
                    // Handle silently
                }
                finally
                {
                    // Ensure the reference is cleared even if disposal fails
                    _audioModule = null;
                    _isAudioInitialized = false;
                    _supportsBatchPlayback = false;
                }
            }
        }
    }
}
