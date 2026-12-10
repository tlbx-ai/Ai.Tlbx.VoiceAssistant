using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Ai.Tlbx.VoiceAssistant.Provider.Google.Protocol
{
    public sealed class GenerateContentRequest
    {
        [JsonPropertyName("contents")]
        public List<GenerateContentContent> Contents { get; set; } = new();

        [JsonPropertyName("generationConfig")]
        public GenerateContentGenerationConfig? GenerationConfig { get; set; }
    }

    public sealed class GenerateContentContent
    {
        [JsonPropertyName("parts")]
        public List<GenerateContentPart> Parts { get; set; } = new();
    }

    public sealed class GenerateContentPart
    {
        [JsonPropertyName("text")]
        public string? Text { get; set; }

        [JsonPropertyName("inlineData")]
        public InlineData? InlineData { get; set; }

        [JsonPropertyName("fileData")]
        public GenerateContentFileData? FileData { get; set; }
    }

    public sealed class GenerateContentFileData
    {
        [JsonPropertyName("fileUri")]
        public string FileUri { get; set; } = string.Empty;

        [JsonPropertyName("mimeType")]
        public string MimeType { get; set; } = string.Empty;
    }

    public sealed class GenerateContentGenerationConfig
    {
        [JsonPropertyName("audioTranscriptionConfig")]
        public InputAudioTranscriptionConfig? AudioTranscriptionConfig { get; set; }
    }

    public sealed class FileUploadStartRequest
    {
        [JsonPropertyName("file")]
        public FileUploadMetadata File { get; set; } = new();
    }

    public sealed class FileUploadMetadata
    {
        [JsonPropertyName("displayName")]
        public string? DisplayName { get; set; }
    }
}
