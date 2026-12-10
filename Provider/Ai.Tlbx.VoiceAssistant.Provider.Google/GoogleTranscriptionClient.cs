using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ai.Tlbx.VoiceAssistant.Models;
using Ai.Tlbx.VoiceAssistant.Provider.Google.Internal;
using Ai.Tlbx.VoiceAssistant.Provider.Google.Models;
using Ai.Tlbx.VoiceAssistant.Provider.Google.Protocol;

namespace Ai.Tlbx.VoiceAssistant.Provider.Google
{
    /// <summary>
    /// HTTP client for batch/prerecorded audio transcription using Google Gemini Transcribe models
    /// such as <see cref="GoogleBatchTranscriptionModel.GeminiTranscribe1"/> (<c>models/gemini-transcribe-1</c>).
    /// Supports inline audio, Gemini Files API uploads (up to 8 hours per request), GCS URIs (Vertex AI),
    /// word-level timestamps, speaker diarization, custom vocabulary biasing, and VERBATIM/SMART modes.
    /// </summary>
    public sealed class GoogleTranscriptionClient : IDisposable
    {
        private readonly string? _apiKey;
        private readonly bool _hasExplicitApiKey;
        private readonly HttpClient _httpClient;
        private readonly bool _ownsHttpClient;
        private readonly Action<LogLevel, string> _logAction;
        private bool _isDisposed;

        /// <summary>
        /// Initializes a new instance of <see cref="GoogleTranscriptionClient"/>.
        /// </summary>
        /// <param name="apiKey">Optional Google API key (AI Studio) or OAuth2 access token (Vertex AI). If null, reads <c>GOOGLE_API_KEY</c> then <c>GEMINI_API_KEY</c>.</param>
        /// <param name="httpClient">Optional caller-owned <see cref="HttpClient"/>.</param>
        /// <param name="logAction">Optional logging callback.</param>
        public GoogleTranscriptionClient(
            string? apiKey = null,
            HttpClient? httpClient = null,
            Action<LogLevel, string>? logAction = null)
        {
            _hasExplicitApiKey = !string.IsNullOrEmpty(apiKey);
            _apiKey = apiKey
                ?? Environment.GetEnvironmentVariable("GOOGLE_API_KEY")
                ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY");
            _ownsHttpClient = httpClient == null;
            _httpClient = httpClient ?? new HttpClient();
            _logAction = logAction ?? ((_, _) => { });
        }

        /// <summary>
        /// Transcribes in-memory audio bytes sent inline via <c>inlineData</c>.
        /// When <see cref="GoogleTranscriptionSettings.Diarization"/> is enabled and a PCM WAV exceeds
        /// <see cref="GoogleTranscriptionSettings.DiarizationChunkDuration"/> (default 14 minutes),
        /// the audio is transparently split into bounded chunks below Google's 15-minute diarization limit
        /// and stitched back into a single <see cref="GoogleTranscriptionResult"/> with session-continuous timestamps
        /// and optional cross-chunk <see cref="TranscriptSegment.SessionSpeakerId"/> annotations.
        /// </summary>
        public Task<GoogleTranscriptionResult> TranscribeAsync(
            ReadOnlyMemory<byte> audioData,
            string mimeType,
            GoogleTranscriptionSettings? settings = null,
            CancellationToken cancellationToken = default)
        {
            if (audioData.IsEmpty)
                throw new ArgumentException("Audio data must not be empty.", nameof(audioData));
            if (string.IsNullOrWhiteSpace(mimeType))
                throw new ArgumentException("MIME type must be provided (e.g. \"audio/wav\", \"audio/mpeg\").", nameof(mimeType));

            var effectiveSettings = settings ?? new GoogleTranscriptionSettings();
            ValidateSettings(effectiveSettings);

            if (effectiveSettings.Diarization &&
                GoogleWavUtilities.TryParsePcmWav(audioData.Span, out var wavInfo) &&
                wavInfo.Duration > effectiveSettings.DiarizationChunkDuration)
            {
                var pcmSlice = audioData.Slice(wavInfo.DataOffset, wavInfo.DataLength);
                return TranscribePcmStreamCoreAsync(
                    new MemoryStream(pcmSlice.ToArray(), writable: false),
                    wavInfo.SampleRate,
                    wavInfo.Channels,
                    effectiveSettings,
                    onChunkCompleted: null,
                    disposeStream: true,
                    cancellationToken);
            }

            var part = new GenerateContentPart
            {
                InlineData = new InlineData
                {
                    MimeType = mimeType.Trim(),
                    Data = Convert.ToBase64String(audioData.Span)
                }
            };

            return SendGenerateContentAsync(part, effectiveSettings, cancellationToken);
        }

        /// <summary>
        /// Streams arbitrarily long raw 16-bit PCM audio (for example 2–3+ hour recordings) in bounded windows
        /// below Google's 15-minute diarization limit, stitching all chunks into a single <see cref="GoogleTranscriptionResult"/>
        /// while preserving native provider speaker labels and attaching optional cross-chunk <see cref="TranscriptSegment.SessionSpeakerId"/> annotations.
        /// </summary>
        public Task<GoogleTranscriptionResult> TranscribePcmStreamAsync(
            Stream pcm16Stream,
            int sampleRate,
            int channels = 1,
            GoogleTranscriptionSettings? settings = null,
            Action<StructuredTranscript>? onChunkCompleted = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(pcm16Stream);
            if (sampleRate <= 0)
                throw new ArgumentOutOfRangeException(nameof(sampleRate), "Sample rate must be positive.");
            if (channels is < 1 or > 2)
                throw new ArgumentOutOfRangeException(nameof(channels), "Only mono (1) or stereo (2) PCM16 streams are supported.");

            var effectiveSettings = settings ?? new GoogleTranscriptionSettings();
            ValidateSettings(effectiveSettings);

            return TranscribePcmStreamCoreAsync(
                pcm16Stream,
                sampleRate,
                channels,
                effectiveSettings,
                onChunkCompleted,
                disposeStream: false,
                cancellationToken);
        }

        /// <summary>
        /// Transcribes an audio file referenced by a Gemini Files API URI or Vertex AI Cloud Storage URI (<c>gs://...</c>).
        /// </summary>
        public Task<GoogleTranscriptionResult> TranscribeFileUriAsync(
            string fileUri,
            string mimeType,
            GoogleTranscriptionSettings? settings = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(fileUri))
                throw new ArgumentException("File URI must be provided.", nameof(fileUri));
            if (string.IsNullOrWhiteSpace(mimeType))
                throw new ArgumentException("MIME type must be provided (e.g. \"audio/wav\", \"audio/mpeg\").", nameof(mimeType));

            var effectiveSettings = settings ?? new GoogleTranscriptionSettings();
            var part = new GenerateContentPart
            {
                FileData = new GenerateContentFileData
                {
                    FileUri = fileUri.Trim(),
                    MimeType = mimeType.Trim()
                }
            };

            return SendGenerateContentAsync(part, effectiveSettings, cancellationToken);
        }

        /// <summary>
        /// Transcribes a local audio file. Small files (up to <see cref="GoogleTranscriptionSettings.InlineAudioThresholdBytes"/>)
        /// are sent inline; larger files on AI Studio are automatically uploaded via the Gemini Files API and optionally deleted afterward.
        /// </summary>
        public async Task<GoogleTranscriptionResult> TranscribeFileAsync(
            string filePath,
            string? mimeType = null,
            GoogleTranscriptionSettings? settings = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("File path must be provided.", nameof(filePath));
            if (!File.Exists(filePath))
                throw new FileNotFoundException("Audio file not found.", filePath);

            var effectiveSettings = settings ?? new GoogleTranscriptionSettings();
            ValidateSettings(effectiveSettings);
            var resolvedMimeType = string.IsNullOrWhiteSpace(mimeType)
                ? InferMimeType(filePath)
                : mimeType.Trim();

            // Stream long PCM WAV files directly in bounded <15 min windows when diarization is enabled,
            // avoiding both Google's 15-minute diarization limit and loading multi-hour WAVs into memory.
            if (effectiveSettings.Diarization &&
                string.Equals(resolvedMimeType, "audio/wav", StringComparison.OrdinalIgnoreCase))
            {
                var headerProbe = new byte[Math.Min(4096, (int)new FileInfo(filePath).Length)];
                await using (var probeStream = File.OpenRead(filePath))
                {
                    var read = await probeStream.ReadAsync(headerProbe, cancellationToken).ConfigureAwait(false);
                    if (GoogleWavUtilities.TryParsePcmWav(headerProbe.AsSpan(0, read), out var wavInfo))
                    {
                        var actualDataLen = Math.Max(0L, new FileInfo(filePath).Length - wavInfo.DataOffset);
                        var totalDuration = wavInfo.BytesPerSecond > 0
                            ? TimeSpan.FromSeconds((double)actualDataLen / wavInfo.BytesPerSecond)
                            : TimeSpan.Zero;

                        if (totalDuration > effectiveSettings.DiarizationChunkDuration)
                        {
                            await using var fs = File.OpenRead(filePath);
                            fs.Seek(wavInfo.DataOffset, SeekOrigin.Begin);
                            return await TranscribePcmStreamCoreAsync(
                                fs,
                                wavInfo.SampleRate,
                                wavInfo.Channels,
                                effectiveSettings,
                                onChunkCompleted: null,
                                disposeStream: false,
                                cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
            }

            var fileInfo = new FileInfo(filePath);
            if (fileInfo.Length <= effectiveSettings.InlineAudioThresholdBytes)
            {
                var bytes = await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
                return await TranscribeAsync(bytes, resolvedMimeType, effectiveSettings, cancellationToken).ConfigureAwait(false);
            }

            if (effectiveSettings.IsVertexAiTarget())
            {
                throw new InvalidOperationException(
                    $"Audio file size ({fileInfo.Length} bytes) exceeds InlineAudioThresholdBytes ({effectiveSettings.InlineAudioThresholdBytes} bytes). " +
                    "For large Vertex AI files, upload to Google Cloud Storage and call TranscribeFileUriAsync(\"gs://...\", mimeType, settings).");
            }

            GoogleUploadedFile uploaded;
            await using (var stream = File.OpenRead(filePath))
            {
                uploaded = await UploadFileAsync(stream, resolvedMimeType, Path.GetFileName(filePath), effectiveSettings, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                return await TranscribeFileUriAsync(uploaded.Uri, uploaded.MimeType, effectiveSettings, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (effectiveSettings.DeleteUploadedFileAfterTranscription && !string.IsNullOrWhiteSpace(uploaded.Name))
                {
                    try
                    {
                        await DeleteFileAsync(uploaded.Name, effectiveSettings, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logAction(LogLevel.Warn, $"Failed to delete temporary Gemini file '{uploaded.Name}': {ex.Message}");
                    }
                }
            }
        }

        /// <summary>
        /// Uploads an audio stream to the Google AI Studio Gemini Files API using the resumable upload protocol
        /// (supports recordings up to 8 hours / 2 GB).
        /// </summary>
        public async Task<GoogleUploadedFile> UploadFileAsync(
            Stream audioStream,
            string mimeType,
            string? displayName = null,
            GoogleTranscriptionSettings? settings = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(audioStream);
            if (string.IsNullOrWhiteSpace(mimeType))
                throw new ArgumentException("MIME type must be provided.", nameof(mimeType));

            var effectiveSettings = settings ?? new GoogleTranscriptionSettings();
            if (effectiveSettings.IsVertexAiTarget())
                throw new NotSupportedException("Gemini Files API upload is only supported for AI Studio endpoints. Use a gs:// URI with TranscribeFileUriAsync for Vertex AI.");

            var fallbackCredential = ResolveFallbackCredential(effectiveSettings);
            ValidateCredentials(effectiveSettings, fallbackCredential);

            if (!audioStream.CanSeek)
            {
                var buffer = new MemoryStream();
                await audioStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
                buffer.Position = 0;
                audioStream = buffer;
            }

            var contentLength = audioStream.Length - audioStream.Position;
            var uploadStartEndpoint = ResolveUploadEndpoint(effectiveSettings);
            var startUri = new ProviderEndpointOptions(uploadStartEndpoint)
            {
                ApiKey = effectiveSettings.Connection.ApiKey,
                ApiKeyQueryParameter = effectiveSettings.Connection.ApiKeyQueryParameter
            }.BuildUri(fallbackApiKey: fallbackCredential);

            string? uploadUrl;
            using (var startRequest = new HttpRequestMessage(HttpMethod.Post, startUri))
            {
                effectiveSettings.Connection.Apply(startRequest, fallbackCredential ?? string.Empty);
                startRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Protocol", "resumable");
                startRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Command", "start");
                startRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Header-Content-Length", contentLength.ToString());
                startRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Header-Content-Type", mimeType.Trim());

                var metadataJson = JsonSerializer.Serialize(
                    new FileUploadStartRequest { File = new FileUploadMetadata { DisplayName = displayName } },
                    GoogleJsonContext.Default.FileUploadStartRequest);
                startRequest.Content = new StringContent(metadataJson, Encoding.UTF8, "application/json");

                using var startResponse = await _httpClient.SendAsync(startRequest, cancellationToken).ConfigureAwait(false);
                await EnsureSuccessAsync(startResponse, "Gemini Files upload initiation", cancellationToken).ConfigureAwait(false);

                uploadUrl = startResponse.Headers.TryGetValues("X-Goog-Upload-URL", out var values)
                    ? values.FirstOrDefault()
                    : null;
                if (string.IsNullOrWhiteSpace(uploadUrl))
                    throw new InvalidOperationException("Gemini Files upload initiation did not return an X-Goog-Upload-URL header.");
            }

            using var uploadRequest = new HttpRequestMessage(HttpMethod.Post, uploadUrl);
            uploadRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Offset", "0");
            uploadRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Command", "upload, finalize");
            uploadRequest.Content = new StreamContent(audioStream);
            uploadRequest.Content.Headers.TryAddWithoutValidation("Content-Type", mimeType.Trim());
            uploadRequest.Content.Headers.ContentLength = contentLength;

            using var uploadResponse = await _httpClient.SendAsync(uploadRequest, cancellationToken).ConfigureAwait(false);
            await EnsureSuccessAsync(uploadResponse, "Gemini Files upload", cancellationToken).ConfigureAwait(false);

            var responseBody = await uploadResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(responseBody);
            var fileElement = doc.RootElement.TryGetProperty("file", out var nested) ? nested : doc.RootElement;
            var name = fileElement.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? string.Empty : string.Empty;
            var uri = fileElement.TryGetProperty("uri", out var uriProp) ? uriProp.GetString() ?? string.Empty : string.Empty;
            var returnedMime = fileElement.TryGetProperty("mimeType", out var mimeProp) ? mimeProp.GetString() ?? mimeType.Trim() : mimeType.Trim();

            if (string.IsNullOrWhiteSpace(uri))
                throw new InvalidOperationException("Gemini Files upload response did not include a file URI.");

            _logAction(LogLevel.Info, $"Uploaded audio file to Gemini Files API: {name}");
            return new GoogleUploadedFile(name, uri, returnedMime);
        }

        /// <summary>
        /// Deletes a previously uploaded file from the Google AI Studio Gemini Files API.
        /// </summary>
        public async Task DeleteFileAsync(
            string fileNameOrUri,
            GoogleTranscriptionSettings? settings = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(fileNameOrUri))
                throw new ArgumentException("File name or URI must be provided.", nameof(fileNameOrUri));

            var effectiveSettings = settings ?? new GoogleTranscriptionSettings();
            var fallbackCredential = ResolveFallbackCredential(effectiveSettings);
            ValidateCredentials(effectiveSettings, fallbackCredential);

            string deleteUrl;
            if (Uri.TryCreate(fileNameOrUri, UriKind.Absolute, out _))
            {
                deleteUrl = fileNameOrUri;
            }
            else
            {
                var trimmedBase = effectiveSettings.Connection.Endpoint.TrimEnd('/');
                var trimmedName = fileNameOrUri.TrimStart('/');
                if (!trimmedName.StartsWith("files/", StringComparison.OrdinalIgnoreCase))
                    trimmedName = "files/" + trimmedName;
                deleteUrl = $"{trimmedBase}/{trimmedName}";
            }

            var uri = new ProviderEndpointOptions(deleteUrl)
            {
                ApiKey = effectiveSettings.Connection.ApiKey,
                ApiKeyQueryParameter = effectiveSettings.Connection.ApiKeyQueryParameter
            }.BuildUri(fallbackApiKey: fallbackCredential);

            using var request = new HttpRequestMessage(HttpMethod.Delete, uri);
            effectiveSettings.Connection.Apply(request, fallbackCredential ?? string.Empty);

            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            await EnsureSuccessAsync(response, "Gemini Files delete", cancellationToken).ConfigureAwait(false);
        }

        internal static GenerateContentRequest BuildGenerateContentRequest(
            GenerateContentPart audioPart,
            GoogleTranscriptionSettings settings)
        {
            ValidateSettings(settings);

            var transcriptionConfig = new InputAudioTranscriptionConfig
            {
                LanguageCodes = settings.LanguageCodes is { Count: > 0 } codes ? codes : null,
                CustomVocabulary = settings.CustomVocabulary is { Count: > 0 } vocab ? vocab : null,
                Mode = settings.Mode?.ToApiString(),
                SourceText = string.IsNullOrEmpty(settings.SourceText) ? null : settings.SourceText,
                WordTimestamp = settings.WordTimestamps ? true : null,
                Diarization = settings.Diarization ? true : null
            };

            return new GenerateContentRequest
            {
                Contents = new List<GenerateContentContent>
                {
                    new()
                    {
                        Parts = new List<GenerateContentPart> { audioPart }
                    }
                },
                GenerationConfig = new GenerateContentGenerationConfig
                {
                    AudioTranscriptionConfig = transcriptionConfig
                }
            };
        }

        internal static Uri BuildGenerateContentUri(GoogleTranscriptionSettings settings, string? fallbackCredential)
        {
            var baseEndpoint = settings.Connection.Endpoint.Trim();
            string requestEndpoint;
            if (baseEndpoint.Contains(":generateContent", StringComparison.OrdinalIgnoreCase))
            {
                requestEndpoint = baseEndpoint;
            }
            else
            {
                var modelId = settings.GetModelId().Trim().TrimStart('/');
                if (!settings.IsVertexAiTarget() &&
                    !modelId.StartsWith("models/", StringComparison.OrdinalIgnoreCase) &&
                    !modelId.StartsWith("projects/", StringComparison.OrdinalIgnoreCase))
                {
                    modelId = "models/" + modelId;
                }

                var queryIndex = baseEndpoint.IndexOf('?');
                if (queryIndex >= 0)
                {
                    var pathPart = baseEndpoint[..queryIndex].TrimEnd('/');
                    var queryPart = baseEndpoint[queryIndex..];
                    requestEndpoint = $"{pathPart}/{modelId}:generateContent{queryPart}";
                }
                else
                {
                    requestEndpoint = $"{baseEndpoint.TrimEnd('/')}/{modelId}:generateContent";
                }
            }

            return new ProviderEndpointOptions(requestEndpoint)
            {
                ApiKey = settings.Connection.ApiKey,
                ApiKeyQueryParameter = settings.Connection.ApiKeyQueryParameter
            }.BuildUri(fallbackApiKey: fallbackCredential);
        }

        internal static GoogleTranscriptionResult ParseGenerateContentResponse(
            string responseJson,
            string? requestedModelId)
        {
            using var document = JsonDocument.Parse(responseJson);
            var root = document.RootElement;

            var modelVersion = TryGetString(root, "modelVersion");
            var responseId = TryGetString(root, "responseId");
            var effectiveModelId = !string.IsNullOrWhiteSpace(modelVersion)
                ? modelVersion
                : requestedModelId;

            string? finishReason = null;
            string? detectedLanguage = null;
            var segments = new List<TranscriptSegment>();
            var textBuilder = new StringBuilder();
            TimeSpan? maxEnd = null;

            if (root.TryGetProperty("candidates", out var candidates) &&
                candidates.ValueKind == JsonValueKind.Array &&
                candidates.GetArrayLength() > 0)
            {
                var candidate = candidates[0];
                finishReason = TryGetString(candidate, "finishReason");

                if (candidate.TryGetProperty("content", out var content) &&
                    content.TryGetProperty("parts", out var parts) &&
                    parts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in parts.EnumerateArray())
                    {
                        if (part.TryGetProperty("audioTranscription", out var transcription) &&
                            transcription.ValueKind == JsonValueKind.Object)
                        {
                            var partText = TryGetString(transcription, "text") ?? TryGetString(part, "text") ?? string.Empty;
                            var speakerLabel = TryGetString(transcription, "speakerLabel");
                            var languageCode = TryGetString(transcription, "languageCode");
                            if (detectedLanguage == null && !string.IsNullOrWhiteSpace(languageCode))
                            {
                                detectedLanguage = languageCode;
                            }

                            var words = new List<TranscriptWord>();
                            if (transcription.TryGetProperty("words", out var wordsProp) &&
                                wordsProp.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var wordElement in wordsProp.EnumerateArray())
                                {
                                    var wordText = TryGetString(wordElement, "word") ?? TryGetString(wordElement, "text") ?? string.Empty;
                                    var wordSpeaker = TryGetString(wordElement, "speakerLabel") ?? speakerLabel;
                                    var start = GoogleVoiceProvider.ParseProtobufDuration(TryGetString(wordElement, "startOffset"));
                                    var end = GoogleVoiceProvider.ParseProtobufDuration(TryGetString(wordElement, "endOffset"));

                                    if (end.HasValue && (!maxEnd.HasValue || end.Value > maxEnd.Value))
                                    {
                                        maxEnd = end.Value;
                                    }

                                    words.Add(new TranscriptWord
                                    {
                                        Text = wordText,
                                        Speaker = wordSpeaker,
                                        LocalSpeaker = wordSpeaker,
                                        SpeakerScope = string.IsNullOrWhiteSpace(wordSpeaker)
                                            ? TranscriptSpeakerScope.Unspecified
                                            : TranscriptSpeakerScope.Request,
                                        SpeakerScopeId = responseId,
                                        Start = start,
                                        End = end
                                    });
                                }
                            }

                            TimeSpan? segmentStart = words.Count > 0 ? words[0].Start : null;
                            TimeSpan? segmentEnd = words.Count > 0 ? words[^1].End : null;

                            if (!string.IsNullOrEmpty(partText) || words.Count > 0)
                            {
                                if (textBuilder.Length > 0 && !string.IsNullOrEmpty(partText))
                                {
                                    textBuilder.Append(' ');
                                }
                                textBuilder.Append(partText);

                                segments.Add(new TranscriptSegment
                                {
                                    Text = partText,
                                    Speaker = speakerLabel,
                                    LocalSpeaker = speakerLabel,
                                    SpeakerScope = string.IsNullOrWhiteSpace(speakerLabel)
                                        ? TranscriptSpeakerScope.Unspecified
                                        : TranscriptSpeakerScope.Request,
                                    SpeakerScopeId = responseId,
                                    Start = segmentStart,
                                    End = segmentEnd,
                                    Words = words
                                });
                            }
                        }
                        else if (part.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
                        {
                            var plainText = textProp.GetString();
                            if (!string.IsNullOrEmpty(plainText))
                            {
                                if (textBuilder.Length > 0)
                                {
                                    textBuilder.Append(' ');
                                }
                                textBuilder.Append(plainText);
                                segments.Add(new TranscriptSegment { Text = plainText });
                            }
                        }
                    }
                }
            }

            UsageReport? usage = null;
            if (root.TryGetProperty("usageMetadata", out var usageMetadata) &&
                usageMetadata.ValueKind == JsonValueKind.Object)
            {
                var mapped = GoogleLiveUsageMapper.CreateUsageReport(
                    usageMetadata,
                    effectiveModelId,
                    UsageOperationType.Transcription);
                if (mapped.HasUsage)
                {
                    usage = mapped;
                }
            }

            var transcript = new StructuredTranscript
            {
                ProviderId = "google",
                ModelId = effectiveModelId,
                Text = textBuilder.ToString(),
                Language = detectedLanguage,
                Duration = maxEnd,
                IsFinal = true,
                IsSpeechFinal = true,
                IsSnapshotComplete = true,
                IsSessionFinal = true,
                AudioStart = segments.Count > 0 ? segments[0].Start : null,
                AudioEnd = maxEnd,
                Segments = segments
            };

            return new GoogleTranscriptionResult
            {
                Transcript = transcript,
                Usage = usage,
                ModelVersion = modelVersion,
                ResponseId = responseId,
                FinishReason = finishReason,
                RawResponseJson = responseJson
            };
        }

        private async Task<GoogleTranscriptionResult> SendGenerateContentAsync(
            GenerateContentPart audioPart,
            GoogleTranscriptionSettings settings,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);

            var requestPayload = BuildGenerateContentRequest(audioPart, settings);
            var fallbackCredential = ResolveFallbackCredential(settings);
            ValidateCredentials(settings, fallbackCredential);

            var uri = BuildGenerateContentUri(settings, fallbackCredential);
            var json = JsonSerializer.Serialize(requestPayload, GoogleJsonContext.Default.GenerateContentRequest);

            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            settings.Connection.Apply(request, fallbackCredential ?? string.Empty);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");

            _logAction(LogLevel.Info, $"Sending Google batch transcription request for model {settings.GetModelId()}");
            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            await EnsureSuccessAsync(response, "Google batch transcription", cancellationToken).ConfigureAwait(false);

            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseGenerateContentResponse(responseBody, settings.GetModelId());
        }

        private string? ResolveFallbackCredential(GoogleTranscriptionSettings settings)
        {
            var isVertexAi = settings.IsVertexAiTarget();
            var usesApiKeyQuery = !string.IsNullOrEmpty(settings.Connection.ApiKeyQueryParameter);
            return isVertexAi && !usesApiKeyQuery
                ? (_hasExplicitApiKey ? _apiKey : null)
                : _apiKey;
        }

        private async Task<GoogleTranscriptionResult> TranscribePcmStreamCoreAsync(
            Stream pcm16Stream,
            int sampleRate,
            int channels,
            GoogleTranscriptionSettings settings,
            Action<StructuredTranscript>? onChunkCompleted,
            bool disposeStream,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);

            var frameBytes = channels * 2;
            var bytesPerSecond = sampleRate * frameBytes;
            var maxChunkDuration = settings.Diarization
                ? settings.DiarizationChunkDuration
                : TimeSpan.FromMinutes(14);
            var chunkTargetBytes = Math.Max(frameBytes, (int)Math.Round(maxChunkDuration.TotalSeconds * bytesPerSecond));
            chunkTargetBytes -= chunkTargetBytes % frameBytes;

            var tracker = settings.Diarization && settings.EnableSessionSpeakerAnnotations
                ? new GoogleSessionSpeakerTracker()
                : null;
            var sessionScopeId = tracker?.SessionScopeId ?? ("google-batch-" + Guid.NewGuid().ToString("N")[..12]);

            var allSegments = new List<TranscriptSegment>();
            var combinedText = new StringBuilder();
            string? primaryLanguage = null;
            string? modelVersion = null;
            string? lastResponseId = null;
            string? lastFinishReason = null;

            int totalInputTokens = 0;
            int totalInputAudioTokens = 0;
            int totalOutputTokens = 0;
            int totalReportedInput = 0;
            int totalReportedOutput = 0;
            int totalReportedTokens = 0;
            bool hasUsage = false;
            string? serviceTier = null;

            long processedBytes = 0;
            int chunkIndex = 0;
            var buffer = new byte[chunkTargetBytes];

            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int bytesRead = 0;
                    while (bytesRead < chunkTargetBytes)
                    {
                        var n = await pcm16Stream.ReadAsync(buffer.AsMemory(bytesRead, chunkTargetBytes - bytesRead), cancellationToken).ConfigureAwait(false);
                        if (n == 0)
                            break;
                        bytesRead += n;
                    }

                    bytesRead -= bytesRead % frameBytes;
                    if (bytesRead <= 0)
                        break;

                    chunkIndex++;
                    var chunkOffset = TimeSpan.FromSeconds((double)processedBytes / bytesPerSecond);
                    var chunkDuration = TimeSpan.FromSeconds((double)bytesRead / bytesPerSecond);
                    var chunkWav = GoogleWavUtilities.EncodePcm16ToWav(buffer.AsSpan(0, bytesRead), sampleRate, channels);

                    var part = new GenerateContentPart
                    {
                        InlineData = new InlineData
                        {
                            MimeType = "audio/wav",
                            Data = Convert.ToBase64String(chunkWav)
                        }
                    };

                    var chunkResult = await SendGenerateContentAsync(part, settings, cancellationToken).ConfigureAwait(false);
                    processedBytes += bytesRead;

                    modelVersion ??= chunkResult.ModelVersion;
                    lastResponseId = chunkResult.ResponseId ?? lastResponseId;
                    lastFinishReason = chunkResult.FinishReason ?? lastFinishReason;
                    if (primaryLanguage == null && !string.IsNullOrWhiteSpace(chunkResult.Language))
                        primaryLanguage = chunkResult.Language;

                    Dictionary<string, string>? speakerMap = null;
                    if (tracker != null && chunkResult.Transcript.Segments.Count > 0)
                    {
                        var monoSamples = GoogleWavUtilities.ExtractMonoPcm16Samples(buffer.AsSpan(0, bytesRead), channels);
                        speakerMap = tracker.ResolveChunkSpeakers(monoSamples, sampleRate, chunkResult.Transcript.Segments);
                    }

                    var requestScopeId = $"{sessionScopeId}/{chunkIndex}";
                    var shiftedChunkSegments = ShiftAndAnnotateSegments(
                        chunkResult.Transcript.Segments,
                        chunkOffset,
                        requestScopeId,
                        tracker?.SessionScopeId,
                        speakerMap);

                    allSegments.AddRange(shiftedChunkSegments);
                    if (!string.IsNullOrWhiteSpace(chunkResult.Text))
                    {
                        if (combinedText.Length > 0)
                            combinedText.Append(' ');
                        combinedText.Append(chunkResult.Text);
                    }

                    if (chunkResult.Usage is { HasUsage: true } u)
                    {
                        hasUsage = true;
                        totalInputTokens += u.InputTokens ?? 0;
                        totalInputAudioTokens += u.InputAudioTokens ?? 0;
                        totalOutputTokens += u.OutputTokens ?? 0;
                        totalReportedInput += u.ReportedInputTokens ?? u.TotalInputTokens;
                        totalReportedOutput += u.ReportedOutputTokens ?? u.TotalOutputTokens;
                        totalReportedTokens += u.ReportedTotalTokens ?? u.TotalTokens;
                        serviceTier ??= u.ServiceTier;
                    }

                    if (onChunkCompleted != null)
                    {
                        onChunkCompleted(new StructuredTranscript
                        {
                            ProviderId = "google",
                            ModelId = modelVersion ?? settings.GetModelId(),
                            Text = chunkResult.Text,
                            Language = chunkResult.Language ?? primaryLanguage,
                            Duration = chunkDuration,
                            IsFinal = true,
                            IsSpeechFinal = true,
                            SnapshotRevision = chunkIndex,
                            IsSnapshotComplete = true,
                            IsSessionFinal = false,
                            AudioStart = chunkOffset,
                            AudioEnd = chunkOffset + chunkDuration,
                            Segments = shiftedChunkSegments
                        });
                    }
                }
            }
            finally
            {
                if (disposeStream)
                {
                    await pcm16Stream.DisposeAsync().ConfigureAwait(false);
                }
            }

            var totalAudioDuration = TimeSpan.FromSeconds((double)processedBytes / bytesPerSecond);
            var mergedUsage = hasUsage
                ? new UsageReport
                {
                    ProviderId = "google",
                    ModelId = modelVersion ?? settings.GetModelId(),
                    ServiceTier = serviceTier,
                    OperationType = UsageOperationType.Transcription,
                    MeasurementSource = UsageMeasurementSource.ProviderReported,
                    InputTokens = totalInputTokens > 0 ? totalInputTokens : null,
                    InputAudioTokens = totalInputAudioTokens > 0 ? totalInputAudioTokens : null,
                    OutputTokens = totalOutputTokens > 0 ? totalOutputTokens : null,
                    ReportedInputTokens = totalReportedInput,
                    ReportedOutputTokens = totalReportedOutput,
                    ReportedTotalTokens = totalReportedTokens,
                    InputAudioDuration = totalAudioDuration,
                    IsFinal = true
                }
                : null;

            var mergedTranscript = new StructuredTranscript
            {
                ProviderId = "google",
                ModelId = modelVersion ?? settings.GetModelId(),
                Text = combinedText.ToString(),
                Language = primaryLanguage,
                Duration = totalAudioDuration,
                IsFinal = true,
                IsSpeechFinal = true,
                SnapshotRevision = chunkIndex,
                IsSnapshotComplete = true,
                IsSessionFinal = true,
                AudioStart = TimeSpan.Zero,
                AudioEnd = totalAudioDuration,
                Segments = allSegments
            };

            return new GoogleTranscriptionResult
            {
                Transcript = mergedTranscript,
                Usage = mergedUsage,
                ModelVersion = modelVersion,
                ResponseId = lastResponseId,
                FinishReason = lastFinishReason
            };
        }

        internal static List<TranscriptSegment> ShiftAndAnnotateSegments(
            IReadOnlyList<TranscriptSegment> segments,
            TimeSpan offset,
            string requestScopeId,
            string? sessionScopeId,
            Dictionary<string, string>? speakerMap)
        {
            var result = new List<TranscriptSegment>(segments.Count);
            foreach (var seg in segments)
            {
                string? sessionSpeakerId = null;
                if (speakerMap != null && !string.IsNullOrWhiteSpace(seg.Speaker))
                {
                    speakerMap.TryGetValue(seg.Speaker, out sessionSpeakerId);
                }

                var hasNativeSpeaker = !string.IsNullOrWhiteSpace(seg.Speaker);
                var shiftedWords = new List<TranscriptWord>(seg.Words.Count);
                foreach (var w in seg.Words)
                {
                    string? wordSessionSpeaker = null;
                    if (speakerMap != null && !string.IsNullOrWhiteSpace(w.Speaker))
                    {
                        speakerMap.TryGetValue(w.Speaker, out wordSessionSpeaker);
                    }

                    var hasNativeWordSpeaker = !string.IsNullOrWhiteSpace(w.Speaker);
                    shiftedWords.Add(new TranscriptWord
                    {
                        Text = w.Text,
                        Speaker = w.Speaker,
                        LocalSpeaker = w.LocalSpeaker ?? w.Speaker,
                        SessionSpeakerId = wordSessionSpeaker,
                        SessionSpeakerScopeId = wordSessionSpeaker != null ? sessionScopeId : null,
                        SpeakerScope = hasNativeWordSpeaker ? TranscriptSpeakerScope.Request : TranscriptSpeakerScope.Unspecified,
                        SpeakerScopeId = hasNativeWordSpeaker ? requestScopeId : null,
                        Start = w.Start.HasValue ? w.Start.Value + offset : null,
                        End = w.End.HasValue ? w.End.Value + offset : null
                    });
                }

                result.Add(new TranscriptSegment
                {
                    Id = seg.Id,
                    Text = seg.Text,
                    Speaker = seg.Speaker,
                    LocalSpeaker = seg.LocalSpeaker ?? seg.Speaker,
                    SessionSpeakerId = sessionSpeakerId,
                    SessionSpeakerScopeId = sessionSpeakerId != null ? sessionScopeId : null,
                    SpeakerScope = hasNativeSpeaker ? TranscriptSpeakerScope.Request : TranscriptSpeakerScope.Unspecified,
                    SpeakerScopeId = hasNativeSpeaker ? requestScopeId : null,
                    ChannelIndex = seg.ChannelIndex,
                    Start = seg.Start.HasValue ? seg.Start.Value + offset : null,
                    End = seg.End.HasValue ? seg.End.Value + offset : null,
                    Words = shiftedWords
                });
            }

            return result;
        }

        private static void ValidateSettings(GoogleTranscriptionSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);

            if (settings.Mode == GoogleTranscriptionMode.Smart && settings.Diarization)
            {
                throw new ArgumentException(
                    "Google SMART transcription mode is incompatible with speaker diarization. Set Mode to Verbatim (or null) when Diarization is enabled.");
            }

            if (settings.Mode == GoogleTranscriptionMode.Smart && settings.WordTimestamps)
            {
                throw new ArgumentException(
                    "Google SMART transcription mode is incompatible with word timestamps. Set WordTimestamps to false or use Verbatim mode.");
            }

            if (settings.Diarization &&
                (settings.DiarizationChunkDuration <= TimeSpan.Zero || settings.DiarizationChunkDuration > TimeSpan.FromMinutes(15)))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(settings),
                    "DiarizationChunkDuration must be greater than zero and at most 15 minutes (Google's per-request diarization limit).");
            }

            if (settings.CustomVocabulary is { Count: > AudioTranscriptionConfig.MaxCustomVocabularyTerms })
            {
                throw new ArgumentException(
                    $"CustomVocabulary supports at most {AudioTranscriptionConfig.MaxCustomVocabularyTerms} terms.");
            }

            if (!string.IsNullOrEmpty(settings.SourceText) &&
                Encoding.UTF8.GetByteCount(settings.SourceText) > 65536)
            {
                throw new ArgumentException("SourceText must not exceed 64 KB.");
            }
        }

        private static void ValidateCredentials(GoogleTranscriptionSettings settings, string? fallbackCredential)
        {
            var connection = settings.Connection;
            var isVertexAi = settings.IsVertexAiTarget();
            var effectiveCredential = !string.IsNullOrEmpty(connection.ApiKey) ? connection.ApiKey : fallbackCredential;

            if (!string.IsNullOrEmpty(connection.ApiKeyQueryParameter) && string.IsNullOrEmpty(effectiveCredential))
            {
                throw new InvalidOperationException(
                    "Google API key is not set. Provide an API key via constructor, settings.Connection.ApiKey, or GOOGLE_API_KEY / GEMINI_API_KEY.");
            }

            if (!string.IsNullOrEmpty(connection.AuthenticationHeaderName))
            {
                var hasExplicitHeader = connection.Headers.ContainsKey(connection.AuthenticationHeaderName);
                var hasDynamicCallback = connection.ConfigureHttpRequest != null;
                if (string.IsNullOrEmpty(effectiveCredential) && !hasExplicitHeader && !hasDynamicCallback)
                {
                    throw new InvalidOperationException(isVertexAi
                        ? "Google Vertex AI requires an OAuth2 access token via settings.Connection.ApiKey, an Authorization header, ConfigureHttpRequest, or the client constructor."
                        : "Google API key is not set. Provide an API key via constructor, settings.Connection.ApiKey, headers, ConfigureHttpRequest, or GOOGLE_API_KEY / GEMINI_API_KEY.");
                }
            }
        }

        private static string ResolveUploadEndpoint(GoogleTranscriptionSettings settings)
        {
            if (Uri.TryCreate(settings.Connection.Endpoint, UriKind.Absolute, out var uri) &&
                uri.Host.Equals("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase))
            {
                return GoogleTranscriptionSettings.AiStudioUploadEndpoint;
            }

            var trimmed = settings.Connection.Endpoint.TrimEnd('/');
            var idx = trimmed.IndexOf("/v1", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var root = trimmed[..idx];
                var versionPart = trimmed[idx..];
                return $"{root}/upload{versionPart}/files";
            }

            return $"{trimmed}/upload/v1beta/files";
        }

        private static string InferMimeType(string filePath) =>
            Path.GetExtension(filePath).ToLowerInvariant() switch
            {
                ".wav" => "audio/wav",
                ".mp3" => "audio/mpeg",
                ".flac" => "audio/flac",
                ".ogg" => "audio/ogg",
                ".opus" => "audio/opus",
                ".m4a" => "audio/mp4",
                ".mp4" => "audio/mp4",
                ".aac" => "audio/aac",
                ".webm" => "audio/webm",
                ".aiff" or ".aif" => "audio/aiff",
                _ => "application/octet-stream"
            };

        private static string? TryGetString(JsonElement element, string propertyName) =>
            element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var prop) &&
            prop.ValueKind == JsonValueKind.String
                ? prop.GetString()
                : null;

        private static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, CancellationToken ct)
        {
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new HttpRequestException(
                    $"{operation} failed with HTTP {(int)response.StatusCode}: {body}",
                    null,
                    response.StatusCode);
            }
        }

        public void Dispose()
        {
            if (_isDisposed)
                return;

            if (_ownsHttpClient)
            {
                _httpClient.Dispose();
            }

            _isDisposed = true;
        }
    }
}
