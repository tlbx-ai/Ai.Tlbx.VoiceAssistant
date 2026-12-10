using System;
using System.IO;
using System.Text;

namespace Ai.Tlbx.VoiceAssistant.Provider.Google.Internal
{
    internal readonly record struct WavPcmInfo(
        int SampleRate,
        int Channels,
        int BitsPerSample,
        int DataOffset,
        int DataLength)
    {
        public int BytesPerSecond => SampleRate * Channels * (BitsPerSample / 8);
        public TimeSpan Duration => BytesPerSecond > 0
            ? TimeSpan.FromSeconds((double)DataLength / BytesPerSecond)
            : TimeSpan.Zero;
    }

    internal static class GoogleWavUtilities
    {
        public static bool TryParsePcmWav(ReadOnlySpan<byte> data, out WavPcmInfo info)
        {
            info = default;
            if (data.Length < 44)
                return false;

            if (data[0] != (byte)'R' || data[1] != (byte)'I' || data[2] != (byte)'F' || data[3] != (byte)'F' ||
                data[8] != (byte)'W' || data[9] != (byte)'A' || data[10] != (byte)'V' || data[11] != (byte)'E')
            {
                return false;
            }

            int audioFormat = 0;
            int channels = 0;
            int sampleRate = 0;
            int bitsPerSample = 0;
            int dataOffset = -1;
            int dataLength = 0;

            int offset = 12;
            while (offset + 8 <= data.Length)
            {
                var chunkId = Encoding.ASCII.GetString(data.Slice(offset, 4));
                var chunkSize = BitConverter.ToInt32(data.Slice(offset + 4, 4));
                if (chunkSize < 0)
                    return false;

                var payloadStart = offset + 8;
                var available = Math.Min(chunkSize, data.Length - payloadStart);

                if (chunkId == "fmt " && available >= 16)
                {
                    audioFormat = BitConverter.ToInt16(data.Slice(payloadStart, 2));
                    channels = BitConverter.ToInt16(data.Slice(payloadStart + 2, 2));
                    sampleRate = BitConverter.ToInt32(data.Slice(payloadStart + 4, 4));
                    bitsPerSample = BitConverter.ToInt16(data.Slice(payloadStart + 14, 2));
                }
                else if (chunkId == "data")
                {
                    dataOffset = payloadStart;
                    dataLength = available;
                    break;
                }

                // RIFF chunks are 2-byte aligned.
                offset = payloadStart + chunkSize + (chunkSize & 1);
            }

            // Only standard uncompressed PCM (format 1), 16-bit, 1 or 2 channels.
            if (audioFormat != 1 || bitsPerSample != 16 || channels is < 1 or > 2 || sampleRate <= 0 || dataOffset < 0 || dataLength <= 0)
            {
                return false;
            }

            info = new WavPcmInfo(sampleRate, channels, bitsPerSample, dataOffset, dataLength);
            return true;
        }

        public static short[] ExtractMonoPcm16Samples(ReadOnlySpan<byte> pcmBytes, int channels)
        {
            if (channels <= 1)
            {
                var sampleCount = pcmBytes.Length / 2;
                var samples = new short[sampleCount];
                for (int i = 0; i < sampleCount; i++)
                {
                    samples[i] = BitConverter.ToInt16(pcmBytes.Slice(i * 2, 2));
                }
                return samples;
            }
            else
            {
                var frameBytes = channels * 2;
                var frameCount = pcmBytes.Length / frameBytes;
                var samples = new short[frameCount];
                for (int i = 0; i < frameCount; i++)
                {
                    int sum = 0;
                    for (int ch = 0; ch < channels; ch++)
                    {
                        sum += BitConverter.ToInt16(pcmBytes.Slice(i * frameBytes + ch * 2, 2));
                    }
                    samples[i] = (short)(sum / channels);
                }
                return samples;
            }
        }

        public static byte[] EncodePcm16ToWav(ReadOnlySpan<byte> pcmData, int sampleRate, int channels = 1)
        {
            var result = new byte[44 + pcmData.Length];
            using var ms = new MemoryStream(result);
            using var writer = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

            var blockAlign = (short)(channels * 2);
            var byteRate = sampleRate * blockAlign;

            writer.Write("RIFF"u8);
            writer.Write(36 + pcmData.Length);
            writer.Write("WAVE"u8);
            writer.Write("fmt "u8);
            writer.Write(16);
            writer.Write((short)1); // PCM
            writer.Write((short)channels);
            writer.Write(sampleRate);
            writer.Write(byteRate);
            writer.Write(blockAlign);
            writer.Write((short)16); // bits per sample
            writer.Write("data"u8);
            writer.Write(pcmData.Length);
            writer.Write(pcmData);
            writer.Flush();

            return result;
        }
    }
}
