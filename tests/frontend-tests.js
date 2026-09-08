window.addEventListener('load', async () => {
    const results = [];
    const assert = (condition, message) => { if (!condition) throw new Error(message); };
    const test = async (name, run) => {
        try { await run(); results.push({ name, passed: true }); }
        catch (error) { results.push({ name, passed: false, error: error.message }); }
    };
    await test('letterbox coordinates, zoom and edge clamping', () => {
        const rect = RemoteCore.videoContentRect({ left: 10, top: 20, width: 1000, height: 1000 }, 1920, 1080);
        assert(rect.top === 238.75 && rect.height === 562.5, 'Letterbox inset is wrong');
        const point = RemoteCore.remotePoint(rect, 510, 520, 1920, 1080);
        assert(point.screenX === 960 && point.screenY === 540, 'Center must map to remote center');
        const edge = RemoteCore.remotePoint(rect, 5000, -100, 1920, 1080);
        assert(edge.screenX === 1919 && edge.screenY === 0, 'Outside release must clamp to desktop');
        const zoomed = RemoteCore.videoContentRect({ left: -200, top: -100, width: 2000, height: 1000 }, 1920, 1080);
        const zoomCenter = RemoteCore.remotePoint(zoomed, 800, 400, 1920, 1080);
        assert(zoomCenter.screenX === 960 && zoomCenter.screenY === 540, 'Zoom and pan center wrong');
    });
    await test('latest pointer only, stale drop, backpressure and sequence watermark', () => {
        const sent = [];
        let now = 0;
        let callback;
        const channel = { readyState: 'open', bufferedAmount: 0, send: value => sent.push(JSON.parse(value)) };
        const sender = RemoteCore.createPointerSender(() => channel, () => now, fn => { callback = fn; return 1; }, () => { callback = null; });
        for (let x = 0; x < 1000; x++) sender.send({ type: 'mouse_move', x });
        callback();
        assert(sent.length === 1 && sent[0].x === 999 && sent[0].seq === 1, 'Moves were queued');
        channel.bufferedAmount = 100000;
        sender.send({ x: 1000 }); callback();
        channel.bufferedAmount = 0;
        sender.send({ x: 1001 }); now = 81; callback();
        assert(sent.length === 1, 'Congested or stale move sent');
        sender.send({ x: 1002 });
        const watermark = sender.watermark();
        assert(callback === null && watermark > sent[0].seq, 'Button barrier must cancel old moves');
        sender.send({ x: 1003 }); callback();
        assert(sent[1].seq > watermark, 'New pointer sequence must exceed button watermark');
    });
    await test('measured statistics, packet recovery and TURN detection', () => {
        const inbound = { id: 'video', type: 'inbound-rtp', kind: 'video', timestamp: 1000, bytesReceived: 1000,
            framesDecoded: 10, packetsReceived: 90, packetsLost: 10, jitter: .005, jitterBufferDelay: 1, jitterBufferEmittedCount: 100 };
        const fixture = stat => new Map([
            ['video', stat], ['transport', { type: 'transport', selectedCandidatePairId: 'pair' }],
            ['pair', { type: 'candidate-pair', currentRoundTripTime: .04, localCandidateId: 'local', remoteCandidateId: 'remote' }],
            ['local', { candidateType: 'host' }], ['remote', { candidateType: 'relay' }],
        ]);
        const first = RemoteCore.summarizeStats(fixture(inbound), null);
        assert(first.metrics.fps === null && first.metrics.mbps === null && first.metrics.loss === null, 'First sample must not invent measurements');
        const next = { ...inbound, timestamp: 2000, bytesReceived: 126000, framesDecoded: 40,
            packetsReceived: 180, packetsLost: 20, jitterBufferDelay: 1.6, jitterBufferEmittedCount: 130 };
        const sample = RemoteCore.summarizeStats(fixture(next), first.snapshot).metrics;
        assert(sample.fps === 30 && sample.mbps === 1 && sample.loss === .1, 'Rate calculation wrong');
        assert(Math.abs(sample.jitterDelayMs - 20) < .001 && sample.rttMs === 40 && sample.route === 'TURN', 'Network statistics wrong');
        const recovered = RemoteCore.summarizeStats(fixture({ ...next, timestamp: 3000, packetsReceived: 280, packetsLost: 19 }), next);
        assert(recovered.metrics.loss === 0, 'Recovered packets cannot make negative loss');
        assert(RemoteCore.summarizeStats(new Map(), null).metrics.rttMs === null, 'Missing RTT must stay unknown');
    });
    await test('RTC config, H264 negotiation and separate channels', async () => {
        window.fetch = async () => ({ ok: true, json: async () => ({ iceServers: [{ urls: 'stun:example.invalid' }] }) });
        class Peer {
            constructor(config) { this.config = config; this.channels = []; this.connectionState = 'connected'; }
            createDataChannel(label, options) {
                const channel = { label, options, readyState: 'open', bufferedAmount: 0, messages: [],
                    send(value) { this.messages.push(JSON.parse(value)); }, close() { this.readyState = 'closed'; } };
                this.channels.push(channel); return channel;
            }
            addTransceiver(kind, options) { const transceiver = { kind, options, setCodecPreferences: codecs => { this.codecs = codecs; } }; if (kind === 'video') this.transceiver = transceiver; else this.audioTransceiver = transceiver; return transceiver; }
            async createOffer() { return { type: 'offer', sdp: 'test' }; }
            async setLocalDescription(value) { this.localDescription = { ...value, toJSON: () => value }; }
            async getStats() { return new Map(); }
            close() { this.connectionState = 'closed'; }
        }
        window.RTCPeerConnection = Peer;
        selectedHost = 'test-host'; activeSessionId = 'test-session';
        await startWebRTCSession();
        assert(webrtcPeer.config.iceServers[0].urls === 'stun:example.invalid', 'RTC config was not used');
        assert(webrtcPeer.channels[0].options.ordered === true, 'Control must be reliable ordered');
        assert(webrtcPeer.channels[1].options.ordered === false && webrtcPeer.channels[1].options.maxRetransmits === 0, 'Pointer must be unordered without retransmits');
        assert(webrtcPeer.transceiver.kind === 'video' && webrtcPeer.transceiver.options.direction === 'recvonly', 'Video must be receive only');
        assert(webrtcPeer.audioTransceiver.kind === 'audio' && webrtcPeer.audioTransceiver.options.direction === 'recvonly', 'Audio must be receive only');
        if (webrtcPeer.codecs?.length) assert(webrtcPeer.codecs[0].mimeType.toLowerCase() === 'video/h264', 'H264 must be preferred');
        assert(window.__emitted.some(([event, data]) => event === 'webrtc_offer' && data.session_id === 'test-session'), 'Offer must carry nonce');
        webrtcChannel.onopen();
    });
    await test('physical keys, held modifiers, pointer barrier and blur releases', () => {
        const video = document.getElementById('remoteVideo');
        const channel = webrtcChannel;
        video.focus();
        video.dispatchEvent(new KeyboardEvent('keydown', { bubbles: true, key: 'Control', code: 'ControlLeft' }));
        video.dispatchEvent(new KeyboardEvent('keydown', { bubbles: true, key: 'a', code: 'KeyA', ctrlKey: true }));
        video.dispatchEvent(new KeyboardEvent('keyup', { bubbles: true, key: 'a', code: 'KeyA' }));
        assert(channel.messages.some(message => message.type === 'key_down' && message.code === 'ControlLeft'), 'Modifier not held');
        assert(channel.messages.some(message => message.type === 'key_up' && message.code === 'KeyA'), 'Physical key release missing');
        sendCommand({ type: 'mouse_move', x: .3, y: .2, normalized: true });
        sendCommand({ type: 'mouse_down', x: .3, y: .2, button: 'left', normalized: true });
        assert(Number.isInteger(channel.messages.at(-1).seq), 'Button watermark missing');
        window.dispatchEvent(new Event('blur'));
        assert(channel.messages.at(-1).type === 'release_all' && pressedKeys.size === 0 && pressedButtons.size === 0, 'Blur did not release input');
    });
    await test('recent history removes saved passwords and escapes host labels', () => {
        localStorage.setItem('remoteControl.recentHosts', JSON.stringify([{ address: 'x', password: 'secret', label: '<img src=x onerror=alert(1)>' }]));
        renderRecentHosts();
        assert(!localStorage.getItem('remoteControl.recentHosts').includes('secret'), 'Saved password retained');
        assert(!document.getElementById('recentList').querySelector('img'), 'Host label interpreted as HTML');
    });
    await test('disconnect removes media, timers and session identity', async () => {
        await closeWebRTCConnection();
        assert(webrtcPeer === null && pointerChannel === null && activeSessionId === null && statsTimer === null, 'Session cleanup incomplete');
        assert(document.getElementById('remoteVideo').srcObject === null, 'Video track retained');
    });
    const output = document.createElement('pre');
    output.id = 'test-results';
    output.textContent = JSON.stringify(results);
    document.body.append(output);
});
