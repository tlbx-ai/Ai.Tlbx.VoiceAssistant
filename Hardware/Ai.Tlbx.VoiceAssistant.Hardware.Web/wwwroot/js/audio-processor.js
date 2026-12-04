// audio-processor.js
// AudioRecorderProcessor: captures at the browser's real AudioWorklet sampleRate,
// applies a light anti-aliasing filter, and resamples to provider PCM16 rate.

class AudioRecorderProcessor extends AudioWorkletProcessor {
    constructor(options) {
        super();

        const requestedTargetRate = Number(options?.processorOptions?.targetSampleRate || 24000);
        this.targetRate = normalizeTargetRate(requestedTargetRate);
        this.sourceRate = sampleRate;
        this.resampleStep = this.sourceRate / this.targetRate;

        console.log(`[AudioProcessor] ${this.sourceRate}Hz -> ${this.targetRate}Hz PCM16 (step ${this.resampleStep.toFixed(6)})`);

        // Keep microphone packets small so realtime providers can process speech
        // without waiting for a media-sized client buffer to fill.
        const targetChunkMs = 20;
        const bufferSize = Math.max(320, Math.round(this.targetRate * targetChunkMs / 1000));
        this.buffer = new Int16Array(bufferSize);
        this.bufferIndex = 0;
        this.isActive = true;

        // 2nd-order Butterworth low-pass anti-aliasing filter (zero heap allocations in process())
        const cutoff = Math.min(this.targetRate * 0.45, this.sourceRate * 0.45);
        const omega = 2 * Math.PI * cutoff / this.sourceRate;
        const sinW = Math.sin(omega);
        const cosW = Math.cos(omega);
        const alpha = sinW / Math.SQRT2; // Q = 1 / sqrt(2) for maximally flat Butterworth response
        const a0 = 1 + alpha;
        this._b0 = ((1 - cosW) * 0.5) / a0;
        this._b1 = (1 - cosW) / a0;
        this._b2 = this._b0;
        this._a1 = (-2 * cosW) / a0;
        this._a2 = (1 - alpha) / a0;
        this._x1 = 0;
        this._x2 = 0;
        this._y1 = 0;
        this._y2 = 0;

        // Pre-allocated sliding buffer for resampling (avoids per-quantum Array.slice GC pauses)
        this._ringCapacity = 2048;
        this._ring = new Float32Array(this._ringCapacity);
        this._ringLength = 0;
        this.sourceCursor = 0;

        this.port.onmessage = (event) => {
            if (event.data?.command === 'stop') {
                console.log("[AudioProcessor] Received stop command");
                // Flush synchronously in the message handler, including the last resampler sample.
                // A suspended context may never run another process() quantum.
                while (this.sourceCursor < this._ringLength) {
                    this.emitPcmSample(this._ring[Math.floor(this.sourceCursor)]);
                    this.sourceCursor += this.resampleStep;
                }
                if (this.bufferIndex > 0) {
                    this.port.postMessage({ audioData: this.buffer.slice(0, this.bufferIndex) });
                    this.bufferIndex = 0;
                }
                this.isActive = false;
                this.port.postMessage({ stopped: true });
            }
        };
    }

    get resampleBuffer() {
        return this._ring.subarray(0, this._ringLength);
    }

    applyAntiAliasingFilter(sample) {
        const y = this._b0 * sample + this._b1 * this._x1 + this._b2 * this._x2
            - this._a1 * this._y1 - this._a2 * this._y2;
        this._x2 = this._x1;
        this._x1 = sample;
        this._y2 = this._y1;
        this._y1 = y;
        return y;
    }

    emitPcmSample(sample) {
        const clamped = Math.max(-1, Math.min(1, sample));
        const pcmValue = clamped < 0 ? clamped * 32768 : clamped * 32767;
        this.buffer[this.bufferIndex++] = Math.round(pcmValue);

        if (this.bufferIndex >= this.buffer.length) {
            this.port.postMessage({
                audioData: this.buffer.slice(0)
            });
            this.bufferIndex = 0;
        }
    }

    resampleInput(input) {
        const needed = this._ringLength + input.length;
        if (needed > this._ringCapacity) {
            const nextCapacity = Math.max(this._ringCapacity * 2, needed);
            const nextRing = new Float32Array(nextCapacity);
            nextRing.set(this._ring.subarray(0, this._ringLength), 0);
            this._ring = nextRing;
            this._ringCapacity = nextCapacity;
        }
        for (let i = 0; i < input.length; i++) {
            this._ring[this._ringLength++] = this.applyAntiAliasingFilter(input[i]);
        }

        while (this.sourceCursor + 1 < this._ringLength) {
            const index = Math.floor(this.sourceCursor);
            const fraction = this.sourceCursor - index;
            const current = this._ring[index];
            const next = this._ring[index + 1];
            this.emitPcmSample(current + ((next - current) * fraction));
            this.sourceCursor += this.resampleStep;
        }

        const dropCount = Math.max(0, Math.floor(this.sourceCursor) - 1);
        if (dropCount > 0) {
            const remaining = this._ringLength - dropCount;
            if (remaining > 0) {
                this._ring.copyWithin(0, dropCount, this._ringLength);
            }
            this._ringLength = remaining;
            this.sourceCursor -= dropCount;
        }
    }

    process(inputs, outputs) {
        if (!this.isActive) return false;

        const input = inputs[0]?.[0];
        if (!input || input.length === 0) {
            return true;
        }

        this.resampleInput(input);

        return true;
    }
}

function normalizeTargetRate(value) {
    if (value === 16000 || value === 24000 || value === 44100 || value === 48000) {
        return value;
    }

    console.warn(`[AudioProcessor] Unsupported target rate: ${value}Hz. Using 24000Hz.`);
    return 24000;
}

registerProcessor('audio-recorder-processor', AudioRecorderProcessor);

// --- Playback Processor ---
// Receives 24kHz audio, upsamples to 48kHz with linear interpolation

const BUFFER_SIZE = 8640000; // ~180s (3 min) at 48kHz – ~34MB, prevents overflow on very long responses
const TRANSITION_SECONDS = 0.005; // Smooth actual gaps without delaying queued PCM

class PlaybackProcessor extends AudioWorkletProcessor {
    constructor(options) {
        super();
        this._buffer = new Float32Array(BUFFER_SIZE);
        this._writeIndex = 0;
        this._readIndex = 0;
        this._bufferFill = 0; // How many samples are currently in the buffer
        this._prebufferSamples = Math.round(sampleRate * 0.060);
        this._adaptivePrebufferSamples = this._prebufferSamples;
        this._maxPrebufferSamples = Math.round(sampleRate * 0.240);
        this._prebufferStepSamples = Math.round(sampleRate * 0.060);
        this._prebufferRemaining = this._prebufferSamples;
        this._buffering = true;
        this._writtenSamples = 0;
        this._playedSamples = 0;
        this._drains = [];
        this._isStopping = false; // Flag to indicate stop request

        // Upsampling state: linear interpolation from 24kHz to 48kHz
        this._lastInputSample = 0; // Last sample from previous chunk for interpolation

        // Transition state tracks rendered output, never queue emptiness at arrival.
        this._transitionSamples = Math.max(1, Math.round(sampleRate * TRANSITION_SECONDS));
        this._smoothingEnabled = options?.processorOptions?.smoothingEnabled !== false;
        this._lastOutputSample = 0;
        this._inUnderrun = true;
        this._fadeOutRemaining = 0;
        this._fadeInIndex = this._transitionSamples;
        this._transitionStart = 0;

        // Audio enhancement state
        this._prevSample = 0; // For interpolation
        this._eqHistory = new Float32Array(4).fill(0); // For simple EQ
        this._noiseGate = 0.002; // Simple noise gate threshold
        this._enhancementEnabled = false; // Disabled by default for stability

        this.port.onmessage = (event) => {
            if (event.data.command === 'setPlaybackSmoothing') {
                this._smoothingEnabled = !!event.data.enabled;
                if (!this._smoothingEnabled) {
                    this._fadeOutRemaining = 0;
                    this._fadeInIndex = this._transitionSamples;
                }
            } else if (event.data.command === 'drain') {
                this._drains.push({ requestId: event.data.requestId, target: this._writtenSamples });
                // A completion fence also flushes short utterances below the prebuffer threshold.
                this._prebufferRemaining = 0;
                this._notifyDrains();
            } else if (event.data.command === 'stop') {
                console.log('[PlaybackProcessor] Received stop command');
                this._isStopping = true; // Pause immediately until new audio arrives.
            } else if (event.data.command === 'clear') {
                 console.log('[PlaybackProcessor] Received clear command');
                 for (const drain of this._drains) this.port.postMessage({ requestId: drain.requestId, drained: false });
                 this._drains = [];
                 this._writtenSamples = 0;
                 this._playedSamples = 0;
                 this._buffering = true;
                 this._adaptivePrebufferSamples = this._prebufferSamples;
                 this._prebufferRemaining = this._prebufferSamples;
                 this._readIndex = this._writeIndex;
                 this._bufferFill = 0;
                 this._isStopping = false;
                 this._lastOutputSample = 0;
                 this._inUnderrun = true;
                 this._fadeOutRemaining = 0;
                 this._fadeInIndex = this._transitionSamples;
                 this._transitionStart = 0;
                 this._prevSample = 0;
                 this._eqHistory.fill(0);
                 this._lastInputSample = 0; // Reset upsampling state
                 // Resetting fill/read indices makes old PCM unreachable; avoid zeroing 34 MB on the audio thread.
            } else if (event.data.command === 'setEnhancement') {
                this._enhancementEnabled = !!event.data.enabled;
                console.log('[PlaybackProcessor] Audio enhancement:', this._enhancementEnabled ? 'enabled' : 'disabled');
            }
             else if (event.data.audioBatch) {
                for (let i = 0; i < event.data.audioBatch.length; i++) {
                    this._handleAudioData(event.data.audioBatch[i]);
                }
                this._isStopping = false;
            }
             else if (event.data.audioData) {
                this._handleAudioData(event.data.audioData);
                // Start after a small bounded prebuffer; never wait indefinitely for short speech.
                this._isStopping = false; // Resume playing if stopped
            }
        };
    }

    _handleAudioData(audioData) {
        const inputData = audioData instanceof ArrayBuffer ? new Float32Array(audioData) : new Float32Array(audioData.buffer, audioData.byteOffset, audioData.byteLength / Float32Array.BYTES_PER_ELEMENT);
        if (inputData.length === 0) return;

        // Upsample 24kHz → 48kHz (2:1) with linear interpolation
        // Each input sample produces 2 output samples
        const upsampledLength = inputData.length * 2;

        if (this._bufferFill + upsampledLength > BUFFER_SIZE) {
            console.warn('[PlaybackProcessor] Buffer overflow, dropping new data.');
            return; // skip this chunk to preserve already queued audio
        }

        // Upsample with linear interpolation and copy into ring buffer
        // For each input sample at index i:
        //   - Output[2i] = original sample
        //   - Output[2i+1] = interpolated midpoint to next sample
        for (let i = 0; i < inputData.length; i++) {
            const curr = inputData[i];
            const prev = (i === 0) ? this._lastInputSample : inputData[i - 1];

            // Interpolated sample (midpoint between previous and current)
            const interpolated = (prev + curr) * 0.5;

            // Write interpolated sample first, then original
            this._buffer[this._writeIndex] = interpolated;
            this._writeIndex = (this._writeIndex + 1) % BUFFER_SIZE;

            this._buffer[this._writeIndex] = curr;
            this._writeIndex = (this._writeIndex + 1) % BUFFER_SIZE;
        }

        // Save last sample for interpolation with next chunk
        this._lastInputSample = inputData[inputData.length - 1];
        if (this._bufferFill === 0 && this._inUnderrun) {
            this._buffering = true;
            const targetPrebuffer = this._prebufferSamples === 0 ? 0 : this._adaptivePrebufferSamples;
            this._prebufferRemaining = targetPrebuffer;
        }
        this._bufferFill += upsampledLength;
        this._writtenSamples += upsampledLength;
    }

    _notifyDrains() {
        if (this._drains.length === 0) return;
        this._drains = this._drains.filter(drain => {
            if (this._playedSamples < drain.target || this._fadeOutRemaining > 0 ||
                (this._bufferFill === 0 && this._lastOutputSample !== 0)) return true;
            this.port.postMessage({ requestId: drain.requestId, drained: true });
            return false;
        });
    }

    // Audio enhancement: Simple interpolation for smoother playback
    _interpolate(currentSample) {
        // Linear interpolation between samples
        const interpolated = (this._prevSample + currentSample) * 0.5;
        this._prevSample = currentSample;
        return interpolated;
    }
    
    // Audio enhancement: Simple voice EQ (boosts mid frequencies for clarity)
    _applyVoiceEQ(sample) {
        // Simplified one-pole filter for voice enhancement
        // This is more stable and compatible
        const alpha = 0.15; // Filter coefficient
        const boost = 1.1; // Slight boost factor
        
        // Apply simple high-pass to remove DC and boost mids
        const filtered = sample - this._eqHistory[0];
        this._eqHistory[0] = this._eqHistory[0] + alpha * filtered;
        
        return sample + (filtered * boost * 0.3);
    }
    
    // Audio enhancement: Simple de-emphasis filter to reduce harshness
    _applyDeEmphasis(sample) {
        // Gentle high-frequency roll-off
        const alpha = 0.85;
        return sample * (1 - alpha) + this._prevSample * alpha;
    }
    
    // Audio enhancement: Process sample through enhancement chain
    _enhanceAudio(sample) {
        // Apply noise gate
        if (Math.abs(sample) < this._noiseGate) {
            sample = 0;
        }
        
        // Apply voice EQ for clarity
        sample = this._applyVoiceEQ(sample);
        
        // Apply de-emphasis to reduce harshness
        sample = this._applyDeEmphasis(sample);
        
        // Simple clipping protection
        if (sample > 1.0) {
            sample = 1.0;
        } else if (sample < -1.0) {
            sample = -1.0;
        }
        
        return sample;
    }


    process(inputs, outputs, parameters) {
        const channel = outputs[0]?.[0];
        if (!channel) return true;
        if (this._isStopping) {
            channel.fill(0);
            return true;
        }

        const targetPrebuffer = this._prebufferSamples === 0 ? 0 : this._adaptivePrebufferSamples;
        for (let i = 0; i < channel.length; i++) {
            let sample;
            const waiting = this._buffering && this._bufferFill > 0 &&
                this._bufferFill < targetPrebuffer && this._prebufferRemaining > 0 && this._drains.length === 0;
            if (waiting) this._prebufferRemaining--;
            if (this._bufferFill > 0 && !waiting) {
                this._buffering = false;
                if (this._inUnderrun) {
                    // Resume immediately, including during the tail of a short gap.
                    this._transitionStart = this._lastOutputSample;
                    this._fadeInIndex = this._smoothingEnabled ? 0 : this._transitionSamples;
                    this._fadeOutRemaining = 0;
                    this._inUnderrun = false;
                }
                sample = this._buffer[this._readIndex];
                this._readIndex = (this._readIndex + 1) % BUFFER_SIZE;
                this._bufferFill--;
                this._playedSamples++;
                if (this._enhancementEnabled) sample = this._enhanceAudio(sample);
                if (this._fadeInIndex < this._transitionSamples) {
                    const gain = ++this._fadeInIndex / this._transitionSamples;
                    sample = this._transitionStart * (1 - gain) + sample * gain;
                }
            } else {
                // A gap exists only when a render sample actually has no PCM.
                if (!this._inUnderrun) {
                    this._inUnderrun = true;
                    this._buffering = true;
                    // Adaptively grow the jitter buffer after a real mid-stream underrun so
                    // sustained transport/SignalR jitter stops causing repeated crackles.
                    if (this._prebufferSamples > 0 && this._playedSamples > 0 && this._drains.length === 0) {
                        this._adaptivePrebufferSamples = Math.min(
                            this._maxPrebufferSamples,
                            this._adaptivePrebufferSamples + this._prebufferStepSamples);
                    }
                    this._prebufferRemaining = this._prebufferSamples === 0 ? 0 : this._adaptivePrebufferSamples;
                    this._transitionStart = this._lastOutputSample;
                    this._fadeOutRemaining = this._smoothingEnabled ? this._transitionSamples : 0;
                }
                sample = this._fadeOutRemaining > 0
                    ? this._transitionStart * (--this._fadeOutRemaining / this._transitionSamples)
                    : 0;
            }
            channel[i] = sample;
            this._lastOutputSample = channel[i];
        }
        this._notifyDrains();
        return true;
    }
}

registerProcessor('playback-processor', PlaybackProcessor);
