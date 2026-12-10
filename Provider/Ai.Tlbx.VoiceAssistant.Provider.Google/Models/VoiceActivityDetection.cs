namespace Ai.Tlbx.VoiceAssistant.Provider.Google.Models
{
    /// <summary>
    /// Voice Activity Detection configuration for turn detection and interruption handling.
    /// </summary>
    public class VoiceActivityDetection
    {
        /// <summary>
        /// Start-of-speech detection sensitivity. HIGH for reliable detection, LOW to reduce false positives.
        /// For barge-in/interruption, HIGH is recommended to detect user speech quickly.
        /// </summary>
        public SpeechSensitivity StartOfSpeechSensitivity { get; set; } = SpeechSensitivity.MEDIUM;

        /// <summary>
        /// End-of-speech detection sensitivity. LOW requires longer pause to detect end (more tolerant).
        /// HIGH detects end-of-speech faster (shorter pause triggers it).
        /// </summary>
        public SpeechSensitivity EndOfSpeechSensitivity { get; set; } = SpeechSensitivity.LOW;

        /// <summary>
        /// Audio buffering duration before confirming speech start (milliseconds).
        /// Lower values = faster speech detection but more false positives.
        /// </summary>
        public int PrefixPaddingMs { get; set; } = 250;

        /// <summary>
        /// Required silence duration before ending speech detection (milliseconds).
        /// Lower values = faster turn-taking but may cut off speech.
        /// </summary>
        public int SilenceDurationMs { get; set; } = 500;

        /// <summary>
        /// How user activity affects ongoing AI generation (interruption behavior).
        /// START_OF_ACTIVITY_INTERRUPTS enables barge-in (user can interrupt AI).
        /// </summary>
        public ActivityHandling ActivityHandling { get; set; } = ActivityHandling.START_OF_ACTIVITY_INTERRUPTS;

        /// <summary>
        /// Enable automatic VAD.
        /// The current Google provider implementation requires this to remain true.
        /// </summary>
        public bool AutomaticDetection { get; set; } = true;

        /// <summary>
        /// Controls which input is included in a user turn.
        /// When null (default), the provider chooses an endpoint-compatible default:
        /// <c>TURN_INCLUDES_AUDIO_ACTIVITY_AND_ALL_VIDEO</c> on AI Studio for Gemini 3.8/4 Live models,
        /// and <c>TURN_INCLUDES_ALL_INPUT</c> on Vertex AI and other models.
        /// Set to <see cref="Models.TurnCoverage.TURN_COVERAGE_UNSPECIFIED"/> to omit <c>turnCoverage</c> from the setup payload.
        /// </summary>
        public TurnCoverage? TurnCoverage { get; set; }
    }

    public enum TurnCoverage
    {
        /// <summary>
        /// Omit <c>turnCoverage</c> from the setup payload so the server uses its default.
        /// </summary>
        TURN_COVERAGE_UNSPECIFIED,

        /// <summary>
        /// The turn includes only activity detected by voice activity detection.
        /// </summary>
        TURN_INCLUDES_ONLY_ACTIVITY,

        /// <summary>
        /// The turn includes all input since the last turn.
        /// </summary>
        TURN_INCLUDES_ALL_INPUT,

        /// <summary>
        /// The turn includes audio activity and all video (AI Studio / Gemini Developer API only; not supported on Vertex AI v1beta1).
        /// </summary>
        TURN_INCLUDES_AUDIO_ACTIVITY_AND_ALL_VIDEO
    }

    public enum SpeechSensitivity
    {
        HIGH,
        MEDIUM,
        LOW
    }

    public enum ActivityHandling
    {
        /// <summary>
        /// Enable barge-in: user can interrupt AI responses.
        /// </summary>
        START_OF_ACTIVITY_INTERRUPTS,

        /// <summary>
        /// Disable barge-in: AI completes responses without interruption.
        /// </summary>
        NO_INTERRUPTION
    }

    public static class VoiceActivityDetectionExtensions
    {
        public static string ToApiString(this SpeechSensitivity sensitivity, bool isStartOfSpeech)
        {
            var prefix = isStartOfSpeech ? "START" : "END";
            return sensitivity switch
            {
                SpeechSensitivity.HIGH => $"{prefix}_SENSITIVITY_HIGH",
                SpeechSensitivity.LOW => $"{prefix}_SENSITIVITY_LOW",
                // Google's StartSensitivity/EndSensitivity enums only define UNSPECIFIED, HIGH, and LOW.
                SpeechSensitivity.MEDIUM => $"{prefix}_SENSITIVITY_UNSPECIFIED",
                _ => $"{prefix}_SENSITIVITY_UNSPECIFIED"
            };
        }

        public static string ToApiString(this ActivityHandling handling)
        {
            return handling.ToString();
        }

        public static string? ToApiString(this TurnCoverage turnCoverage)
        {
            return turnCoverage == TurnCoverage.TURN_COVERAGE_UNSPECIFIED
                ? null
                : turnCoverage.ToString();
        }
    }
}
