import { normalizeWebRtcAudioOptions, webRtcMicrophoneConstraints, webRtcPeerConfiguration, createWebRtcAudioController } from './webrtc-audio.js';

export function createOpenAiDirectLiveClient(configuration, dotNet) {
    const options = typeof configuration === "string" ? JSON.parse(configuration) : configuration;
    let peer, events, microphone, playback, disconnectTimer, browserAudio;
    const audioOptions = normalizeWebRtcAudioOptions(options.browserAudio);
    let disposed = false, finalized = false;
    let translationEvents = Promise.resolve(), translationClosing = false;
    const abort = new AbortController();
    const timers = new Set();
    const notify = (method, ...args) => { if (dotNet) void dotNet.invokeMethodAsync(method, ...args).catch(() => {}); };
    const bounded = (promise, ms, message) => new Promise((resolve, reject) => {
        const timer = setTimeout(() => reject(new Error(message)), ms);
        timers.add(timer);
        const cancelled = () => reject(new Error("Live browser startup cancelled"));
        abort.signal.addEventListener("abort", cancelled, { once: true });
        if (abort.signal.aborted) cancelled();
        promise.then(resolve, reject).finally(() => {
            clearTimeout(timer); timers.delete(timer);
            abort.signal.removeEventListener("abort", cancelled);
        });
    });
    function dispose() {
        if (disposed) return;
        disposed = true;
        browserAudio?.stop();
        abort.abort();
        for (const timer of timers) clearTimeout(timer);
        timers.clear();
        clearTimeout(disconnectTimer);
        if (events) { events.onclose = null; events.onerror = null; events.close(); }
        if (peer) { peer.onconnectionstatechange = null; peer.close(); }
        microphone?.getTracks().forEach(track => track.stop());
        if (playback) { playback.pause(); playback.srcObject = null; playback.remove(); }
    }
    function fail(message) {
        if (disposed || finalized) return;
        notify("OnLiveBrowserError", message);
        dispose();
    }
    async function start() {
        if (disposed || peer) throw new Error("Create a fresh Live browser client for each session");
        let resolveStarted, rejectStarted;
        const started = new Promise((resolve, reject) => { resolveStarted = resolve; rejectStarted = reject; });
        // Attach the rejection handler before WebRTC can deliver an early error.
        started.catch(() => {});
        try {
            peer = new RTCPeerConnection(webRtcPeerConfiguration(audioOptions));
            browserAudio = createWebRtcAudioController(peer, audioOptions,
                snapshot => dotNet?.invokeMethodAsync('OnWebRtcDiagnosticsReceived', JSON.stringify(snapshot)));
            playback = document.createElement("audio");
            playback.autoplay = true;
            playback.controls = true; // Allows the caller to resume playback if autoplay is blocked.
            playback.setAttribute("aria-label", options.translation ? "Translated audio playback" : "GPT-Live audio playback");
            document.body.appendChild(playback);
            peer.ontrack = event => {
                if (disposed) return;
                browserAudio.remoteTrack(event);
                playback.srcObject = event.streams[0] || new MediaStream([event.track]);
                void playback.play().catch(() => { /* Native playback controls remain available. */ });
            };
            peer.onconnectionstatechange = () => {
                browserAudio.connectionStateChanged();
                clearTimeout(disconnectTimer);
                if (peer.connectionState === "failed") fail("Live WebRTC media connection failed");
                if (peer.connectionState === "disconnected") disconnectTimer = setTimeout(() => fail("Live WebRTC media connection lost"), 5000);
            };
            const capture = navigator.mediaDevices.getUserMedia({ audio: {
                ...webRtcMicrophoneConstraints(audioOptions),
                ...(options.microphoneId ? { deviceId: { exact: options.microphoneId } } : {})
            } });
            // getUserMedia cannot be cancelled; stop a stream that arrives after disposal.
            capture.then(stream => { if (disposed) stream.getTracks().forEach(track => track.stop()); }, () => {});
            microphone = await bounded(capture, options.timeoutMs || 20000, "Microphone permission timed out");
            if (disposed) throw new Error("Live browser startup cancelled");
            for (const track of microphone.getTracks()) peer.addTrack(track, microphone);
            events = peer.createDataChannel("oai-events");
            events.onmessage = ({ data }) => {
                let event;
                try { event = JSON.parse(data); } catch { fail("Invalid Live data-channel event"); return; }
                if (event.type === "session.started" || (options.translation && event.type === "session.created")) resolveStarted();
                if (options.translation && event.type !== 'session.output_audio.delta') {
                    translationEvents = translationEvents.then(() => dotNet.invokeMethodAsync('OnTranslationEvent', JSON.stringify(event)));
                    translationEvents.catch(() => {});
                }
                if (event.type === "error" && !finalized) {
                    // Server sideband owns detailed error reporting and backend commands.
                    rejectStarted(new Error(event.error?.message || "Live startup rejected"));
                }
                if (event.type === "session.closed") {
                    finalized = true;
                    rejectStarted(new Error("Live session ended during startup"));
                    notify("OnLiveBrowserClosed");
                    if (!options.translation) dispose();
                    else if (!translationClosing) void translationEvents.finally(dispose).catch(() => {});
                }
            };
            events.onerror = () => { rejectStarted(new Error("Live data channel failed")); fail("Live data channel failed"); };
            events.onclose = () => { if (!finalized) fail("Live data channel closed without final usage"); };
            await peer.setLocalDescription(await peer.createOffer());
            if (peer.iceGatheringState !== "complete") {
                // Avoid 3-5 s stalls on multi-NIC hosts (WSL/Hyper-V/VPN/IPv6): proceed once
                // gathering completes, 250 ms after the first candidate arrives, or at most 1500 ms.
                await bounded(new Promise(resolve => {
                    let done = false, settleTimer = null;
                    const finish = () => {
                        if (done) return;
                        done = true;
                        clearTimeout(settleTimer);
                        clearTimeout(maxTimer);
                        peer.removeEventListener("icegatheringstatechange", changed);
                        peer.removeEventListener("icecandidate", onCandidate);
                        resolve();
                    };
                    const changed = () => { if (peer.iceGatheringState === "complete") finish(); };
                    const onCandidate = event => {
                        if (!event.candidate) { finish(); return; }
                        if (!settleTimer) settleTimer = setTimeout(finish, 250);
                    };
                    const maxTimer = setTimeout(finish, 1500);
                    peer.addEventListener("icegatheringstatechange", changed);
                    peer.addEventListener("icecandidate", onCandidate);
                    changed();
                }), 2000, "Live ICE gathering timed out");
            }
            const response = await bounded(fetch(options.sessionUrl, {
                method: "POST", credentials: "same-origin", signal: abort.signal,
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ preparedSessionId: options.preparedSessionId, sdp: peer.localDescription.sdp })
            }), options.timeoutMs || 20000, "Live session creation timed out");
            if (!response.ok) throw new Error(`Live session creation failed (${response.status})`);
            const result = await response.json();
            if (!result.session?.id || !result.transport?.sdp) throw new Error("Invalid Live session response");
            await peer.setRemoteDescription({ type: "answer", sdp: result.transport.sdp });
            await bounded(started, options.timeoutMs || 20000, "Live session.started timed out");
            // HTTP started this session. Never send session.start or microphone JSON on the data channel.
            if (disposed) throw new Error("Live session closed before startup completed");
        } catch (error) {
            dispose();
            throw error;
        }
    }
    function setMicrophoneEnabled(enabled) { microphone?.getAudioTracks().forEach(track => { track.enabled = !!enabled; }); }
    function setPlaybackMuted(muted) { if (playback) playback.muted = !!muted; }
    async function stopTranslation() {
        if (!options.translation) throw new Error('Only translation sessions use this close flow');
        if (disposed) { if (!finalized) throw new Error('Translation ended without session.closed'); return; }
        if (events?.readyState !== 'open') { dispose(); throw new Error('Translation data channel unavailable'); }
        translationClosing = true;
        setMicrophoneEnabled(false);
        try {
            await bounded(new Promise((resolve, reject) => {
                const terminal = ({ data }) => {
                    const event = JSON.parse(data);
                    if (event.type === 'session.closed') { events.removeEventListener('message', terminal); resolve(); }
                    if (event.type === 'error') { events.removeEventListener('message', terminal); reject(new Error(event.error?.message || 'Translation close rejected')); }
                };
                events.addEventListener('message', terminal);
                events.send(JSON.stringify({ type: 'session.close' }));
            }), options.closeTimeoutMs || 15000, 'Translation session.closed timed out');
            await bounded(translationEvents, options.closeTimeoutMs || 15000, 'Translation final callbacks timed out');
        } finally { dispose(); }
    }
    return { start, dispose, setMicrophoneEnabled, setPlaybackMuted, stopTranslation };
}

export function createOpenAiDirectTranslationClient(configuration, dotNet) {
    const options = typeof configuration === 'string' ? JSON.parse(configuration) : configuration;
    return createOpenAiDirectLiveClient({ ...options, translation: true }, dotNet);
}
