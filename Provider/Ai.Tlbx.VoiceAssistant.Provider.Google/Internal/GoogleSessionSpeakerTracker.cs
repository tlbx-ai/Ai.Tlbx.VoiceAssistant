using System;
using System.Collections.Generic;
using System.Linq;
using Ai.Tlbx.VoiceAssistant.Models;

namespace Ai.Tlbx.VoiceAssistant.Provider.Google.Internal
{
    /// <summary>
    /// Computes optional, provider-independent cross-chunk <see cref="TranscriptSegment.SessionSpeakerId"/>
    /// annotations from mono PCM16 audio without ever modifying native provider <see cref="TranscriptSegment.Speaker"/> labels.
    /// </summary>
    internal sealed class GoogleSessionSpeakerTracker
    {
        private const double MinVoicedSeconds = 1.0;
        private const double MinFrameRms = 220.0; // ~-43 dBFS on PCM16
        private const double MatchThreshold = 0.86;
        private const int FeatureCount = 19;

        // 16 Mel-spaced center frequencies from 120 Hz to 3,600 Hz (valid for both 8 kHz and 16 kHz audio).
        private static readonly double[] BandFrequenciesHz =
        {
            120, 185, 260, 345, 445, 560, 690, 845,
            1020, 1225, 1465, 1745, 2075, 2465, 2925, 3470
        };

        private sealed class SpeakerProfile
        {
            public string Id { get; }
            public double[] Centroid { get; }

            public SpeakerProfile(string id, double[] centroid)
            {
                Id = id;
                Centroid = centroid;
            }
        }

        private readonly List<SpeakerProfile> _profiles = new();
        private int _nextSpeakerNumber;

        public string SessionScopeId { get; }

        public GoogleSessionSpeakerTracker(string? sessionScopeId = null)
        {
            SessionScopeId = string.IsNullOrWhiteSpace(sessionScopeId)
                ? "google-session-" + Guid.NewGuid().ToString("N")[..12]
                : sessionScopeId;
        }

        /// <summary>
        /// Evaluates a chunk's segments against its mono PCM16 audio and returns a map of
        /// local provider speaker label -&gt; optional <see cref="TranscriptSegment.SessionSpeakerId"/>.
        /// Short, silent, or overlapping speaker clips are omitted (left unresolved).
        /// </summary>
        public Dictionary<string, string> ResolveChunkSpeakers(
            short[] monoSamples,
            int sampleRate,
            IReadOnlyList<TranscriptSegment> chunkSegments)
        {
            var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
            if (monoSamples.Length == 0 || sampleRate <= 0 || chunkSegments.Count == 0)
                return mapping;

            var localLabels = chunkSegments
                .Select(s => s.Speaker)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.Ordinal)
                .Cast<string>()
                .ToList();

            if (localLabels.Count == 0)
                return mapping;

            var candidateVectors = new Dictionary<string, double[]>(StringComparer.Ordinal);
            foreach (var label in localLabels)
            {
                var intervals = GetCleanIntervalsForSpeaker(label, chunkSegments, monoSamples.Length, sampleRate);
                var vector = ExtractVoiceFeatureVector(monoSamples, sampleRate, intervals);
                if (vector != null)
                {
                    candidateVectors[label] = vector;
                }
            }

            if (candidateVectors.Count == 0)
                return mapping;

            // Greedy best-first 1-to-1 matching against existing session profiles so two distinct
            // local speakers in the same chunk cannot collapse onto the same session identity.
            var assignedProfiles = new HashSet<string>(StringComparer.Ordinal);
            var scoredPairs = new List<(string LocalLabel, SpeakerProfile Profile, double Similarity)>();
            foreach (var kv in candidateVectors)
            {
                foreach (var profile in _profiles)
                {
                    var sim = CosineSimilarity(kv.Value, profile.Centroid);
                    if (sim >= MatchThreshold)
                    {
                        scoredPairs.Add((kv.Key, profile, sim));
                    }
                }
            }

            scoredPairs.Sort((a, b) => b.Similarity.CompareTo(a.Similarity));
            foreach (var (localLabel, profile, _) in scoredPairs)
            {
                if (mapping.ContainsKey(localLabel) || assignedProfiles.Contains(profile.Id))
                    continue;

                mapping[localLabel] = profile.Id;
                assignedProfiles.Add(profile.Id);
                UpdateCentroid(profile.Centroid, candidateVectors[localLabel]);
            }

            // Enroll unmatched clean local speakers as new session identities.
            foreach (var label in localLabels)
            {
                if (mapping.ContainsKey(label) || !candidateVectors.TryGetValue(label, out var vec))
                    continue;

                var newId = $"speaker-{++_nextSpeakerNumber}";
                _profiles.Add(new SpeakerProfile(newId, (double[])vec.Clone()));
                mapping[label] = newId;
            }

            return mapping;
        }

        private static List<(int StartSample, int EndSample)> GetCleanIntervalsForSpeaker(
            string targetSpeaker,
            IReadOnlyList<TranscriptSegment> segments,
            int totalSamples,
            int sampleRate)
        {
            var raw = new List<(double Start, double End)>();
            var others = new List<(double Start, double End)>();

            foreach (var seg in segments)
            {
                if (string.IsNullOrWhiteSpace(seg.Speaker))
                    continue;

                double startSec;
                double endSec;
                if (seg.Start.HasValue && seg.End.HasValue && seg.End.Value > seg.Start.Value)
                {
                    startSec = seg.Start.Value.TotalSeconds;
                    endSec = seg.End.Value.TotalSeconds;
                }
                else if (segments.Count == 1)
                {
                    startSec = 0;
                    endSec = (double)totalSamples / sampleRate;
                }
                else
                {
                    continue;
                }

                if (string.Equals(seg.Speaker, targetSpeaker, StringComparison.Ordinal))
                    raw.Add((startSec, endSec));
                else
                    others.Add((startSec, endSec));
            }

            // Subtract any intervals where another speaker overlaps.
            var clean = new List<(int StartSample, int EndSample)>();
            foreach (var interval in raw)
            {
                var pieces = new List<(double Start, double End)> { interval };
                foreach (var other in others)
                {
                    var next = new List<(double Start, double End)>();
                    foreach (var p in pieces)
                    {
                        if (other.End <= p.Start || other.Start >= p.End)
                        {
                            next.Add(p);
                        }
                        else
                        {
                            if (other.Start > p.Start)
                                next.Add((p.Start, other.Start));
                            if (other.End < p.End)
                                next.Add((other.End, p.End));
                        }
                    }
                    pieces = next;
                }

                foreach (var p in pieces)
                {
                    var s = Math.Clamp((int)(p.Start * sampleRate), 0, totalSamples);
                    var e = Math.Clamp((int)(p.End * sampleRate), 0, totalSamples);
                    if (e > s)
                        clean.Add((s, e));
                }
            }

            return clean;
        }

        private static double[]? ExtractVoiceFeatureVector(
            short[] samples,
            int sampleRate,
            List<(int StartSample, int EndSample)> intervals)
        {
            int frameSize = Math.Max(160, sampleRate / 40); // 25 ms
            int hopSize = Math.Max(80, sampleRate / 100);   // 10 ms
            int minVoicedFrames = (int)Math.Ceiling(MinVoicedSeconds / 0.01);

            var window = new double[frameSize];
            for (int i = 0; i < frameSize; i++)
            {
                window[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (frameSize - 1)));
            }

            // Precompute Goertzel coefficients for each band.
            var bandCoeffs = new double[BandFrequenciesHz.Length];
            for (int b = 0; b < BandFrequenciesHz.Length; b++)
            {
                var freq = BandFrequenciesHz[b];
                if (freq < sampleRate * 0.48)
                {
                    var omega = 2.0 * Math.PI * freq / sampleRate;
                    bandCoeffs[b] = 2.0 * Math.Cos(omega);
                }
            }

            var accum = new double[FeatureCount];
            int voicedFrames = 0;
            int minLag = Math.Max(1, sampleRate / 350); // 350 Hz
            int maxLag = Math.Min(frameSize - 1, sampleRate / 70); // 70 Hz

            var frame = new double[frameSize];
            foreach (var (start, end) in intervals)
            {
                for (int pos = start; pos + frameSize <= end; pos += hopSize)
                {
                    double sumSq = 0;
                    int zeroCrossings = 0;
                    double prev = samples[pos];
                    for (int i = 0; i < frameSize; i++)
                    {
                        double s = samples[pos + i];
                        sumSq += s * s;
                        if (i > 0 && ((prev >= 0 && s < 0) || (prev < 0 && s >= 0)))
                            zeroCrossings++;
                        prev = s;
                        frame[i] = s * window[i];
                    }

                    double rms = Math.Sqrt(sumSq / frameSize);
                    if (rms < MinFrameRms)
                        continue;

                    voicedFrames++;

                    // 16 Mel-band log energies + spectral centroid.
                    double totalBandEnergy = 0;
                    double weightedFreqSum = 0;
                    for (int b = 0; b < BandFrequenciesHz.Length; b++)
                    {
                        double coeff = bandCoeffs[b];
                        if (coeff == 0) continue;

                        double s0 = 0, s1 = 0, s2 = 0;
                        for (int i = 0; i < frameSize; i++)
                        {
                            s0 = frame[i] + coeff * s1 - s2;
                            s2 = s1;
                            s1 = s0;
                        }
                        double power = Math.Max(1e-6, s1 * s1 + s2 * s2 - coeff * s1 * s2);
                        double logEnergy = Math.Log10(power);
                        accum[b] += logEnergy;
                        totalBandEnergy += power;
                        weightedFreqSum += power * BandFrequenciesHz[b];
                    }

                    // Fundamental pitch (F0) via autocorrelation.
                    double bestCorr = 0;
                    int bestLag = minLag;
                    double energy0 = 0;
                    for (int i = 0; i < frameSize; i++)
                        energy0 += frame[i] * frame[i];

                    if (energy0 > 1e-6)
                    {
                        for (int lag = minLag; lag <= maxLag; lag++)
                        {
                            double corr = 0;
                            for (int i = 0; i < frameSize - lag; i++)
                                corr += frame[i] * frame[i + lag];
                            double normCorr = corr / energy0;
                            if (normCorr > bestCorr)
                            {
                                bestCorr = normCorr;
                                bestLag = lag;
                            }
                        }
                    }

                    double f0 = bestCorr > 0.25 ? (double)sampleRate / bestLag : 150.0;
                    // Amplify pitch and spectral centroid modestly so distinct voices separate cleanly.
                    accum[16] += Math.Log2(f0 / 100.0) * 8.0;
                    double centroidHz = totalBandEnergy > 0 ? weightedFreqSum / totalBandEnergy : 1000.0;
                    accum[17] += (centroidHz / 1000.0) * 4.0;
                    accum[18] += ((double)zeroCrossings / frameSize) * 10.0;
                }
            }

            if (voicedFrames < minVoicedFrames)
                return null;

            for (int i = 0; i < FeatureCount; i++)
                accum[i] /= voicedFrames;

            // Mean-center the 16 log-energy bands to make the vector gain-invariant across volume changes.
            double bandMean = 0;
            for (int b = 0; b < 16; b++)
                bandMean += accum[b];
            bandMean /= 16.0;
            for (int b = 0; b < 16; b++)
                accum[b] -= bandMean;

            return Normalize(accum);
        }

        private static double[] Normalize(double[] v)
        {
            double norm = 0;
            for (int i = 0; i < v.Length; i++)
                norm += v[i] * v[i];
            norm = Math.Sqrt(norm);
            if (norm > 1e-12)
            {
                for (int i = 0; i < v.Length; i++)
                    v[i] /= norm;
            }
            return v;
        }

        private static double CosineSimilarity(double[] a, double[] b)
        {
            double dot = 0;
            for (int i = 0; i < a.Length; i++)
                dot += a[i] * b[i];
            return dot;
        }

        private static void UpdateCentroid(double[] centroid, double[] observation)
        {
            for (int i = 0; i < centroid.Length; i++)
                centroid[i] = 0.75 * centroid[i] + 0.25 * observation[i];
            Normalize(centroid);
        }
    }
}
