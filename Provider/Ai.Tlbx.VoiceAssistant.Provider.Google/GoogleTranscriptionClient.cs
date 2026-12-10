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
        /// For files larger than ~15 MB (up to 8 hours), use <see cref="TranscribeFileAsync"/> or <see cref="UploadFileAsync"/> + <see cref="TranscribeFileUriAsync"/>.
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
            var resolvedMimeType = string.IsNullOrWhiteSpace(mimeType)
                ? InferMimeType(filePath)
                : mimeType.Trim();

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

        private static void ValidateSettings(GoogleTranscriptionSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);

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
