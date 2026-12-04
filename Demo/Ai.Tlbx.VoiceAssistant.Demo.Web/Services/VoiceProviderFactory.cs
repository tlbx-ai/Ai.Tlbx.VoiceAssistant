using System;
using Ai.Tlbx.VoiceAssistant.Interfaces;
using Ai.Tlbx.VoiceAssistant.Models;
using Ai.Tlbx.VoiceAssistant.Provider.OpenAi;
using Ai.Tlbx.VoiceAssistant.Provider.OpenAi.AspNetCore;
using Ai.Tlbx.VoiceAssistant.Provider.Google;
using Ai.Tlbx.VoiceAssistant.Provider.XAi;
using Microsoft.Extensions.DependencyInjection;

namespace Ai.Tlbx.VoiceAssistant.Demo.Web.Services
{
    public enum VoiceProviderType
    {
        OpenAI,
        OpenAiLive,
        Google,
        XAi,
        OpenAiTranscription,
        XAiTranscription,
        Mistral,
        MistralRealtimeTranscription
    }

    public interface IVoiceProviderFactory
    {
        IVoiceProvider CreateProvider(VoiceProviderType providerType, bool serverAudio = false);
    }

    public class VoiceProviderFactory : IVoiceProviderFactory
    {
        private readonly IServiceProvider _serviceProvider;

        public VoiceProviderFactory(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
        }

        public IVoiceProvider CreateProvider(VoiceProviderType providerType, bool serverAudio = false)
        {
            var logAction = _serviceProvider.GetService<Action<LogLevel, string>>();

            return providerType switch
            {
                VoiceProviderType.OpenAI when serverAudio => new OpenAiVoiceProvider(
                    _serviceProvider.GetRequiredService<DemoOpenAiCredentials>().ApiKey, logAction: logAction),
                VoiceProviderType.OpenAiLive when serverAudio => new OpenAiLiveProvider(
                    _serviceProvider.GetRequiredService<DemoOpenAiCredentials>().ApiKey, logAction),
                VoiceProviderType.OpenAI => _serviceProvider.GetRequiredService<OpenAiDirectRealtimeVoiceProvider>(),
                VoiceProviderType.OpenAiLive => _serviceProvider.GetRequiredService<OpenAiDirectLiveVoiceProvider>(),
                VoiceProviderType.Google => new GoogleVoiceProvider(
                    Environment.GetEnvironmentVariable("GEMINI_API_KEY") ?? Environment.GetEnvironmentVariable("GOOGLE_API_KEY"), logAction),
                VoiceProviderType.XAi => new XaiVoiceProvider(
                    Environment.GetEnvironmentVariable("XAI_API_KEY"), logAction),
                VoiceProviderType.OpenAiTranscription => new OpenAiTranscriptionProvider(
                    _serviceProvider.GetRequiredService<DemoOpenAiCredentials>().ApiKey, logAction: logAction),
                VoiceProviderType.XAiTranscription => new XaiTranscriptionProvider(
                    Environment.GetEnvironmentVariable("XAI_API_KEY"), logAction),
                VoiceProviderType.Mistral => new Provider.Mistral.MistralVoiceProvider(
                    _serviceProvider.GetRequiredService<Provider.Mistral.MistralAudioClient>(), (level, message) => {
                        logAction?.Invoke(level, message);
                        if (level == LogLevel.Error) Console.Error.WriteLine(message);
                    }),
                VoiceProviderType.MistralRealtimeTranscription => new Provider.Mistral.MistralRealtimeTranscriptionProvider(
                    Environment.GetEnvironmentVariable("MISTRAL_API_KEY"), logAction),
                _ => throw new ArgumentException($"Unknown provider type: {providerType}", nameof(providerType))
            };
        }
    }
}
