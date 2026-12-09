window.addEventListener('load', async () => {
    const results = [];
    const assert = (condition, message) => { if (!condition) throw new Error(message); };
    const test = async (name, run) => {
        try { await run(); results.push({ name, passed: true }); }
        catch (error) { results.push({ name, passed: false, error: error.message }); }
    };
    await test('relay API uses configured origin and an ephemeral browser token', async () => {
        assert(window.__socketArgs[0] === location.origin, 'Socket.IO did not use configured relay origin');
        assert(window.__socketArgs[1].auth.browser_token.length === 64, 'Socket.IO owner token is missing');
        let captured;
        const originalFetch = window.fetch;
        window.fetch = async (url, options) => {
            captured = { url: String(url), options };
            return { ok: true, json: async () => ({ status: 'ok' }) };
        };
        try {
            await apiFetch('/api/opaque/start', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    host_id: 'test-host',
                    invitation_id: 'test-invitation',
                    start_login_request: 'client-opaque-request',
                }),
            });
        } finally {
            window.fetch = originalFetch;
        }
        assert(new URL(captured.url).origin === relayOrigin, 'HTTP API did not use configured relay origin');
        assert(captured.options.credentials === 'omit', 'Cross-origin API must not depend on third-party cookies');
        assert(JSON.parse(captured.options.body).browser_token === window.__socketArgs[1].auth.browser_token,
            'HTTP API owner token did not match the Socket.IO token');
    });
    await test('12-digit PC IDs resolve to temporary host connection details', async () => {
        const originalFetch = window.fetch;
        let requestedUrl = '';
        window.fetch = async url => {
            requestedUrl = String(url);
            return {
                ok: true,
                json: async () => ({
                    relay_code: '012345678901',
                    host_id: 'test-host',
                    host_name: 'Test PC',
                    server_public_key: 'A'.repeat(43),
                }),
            };
        };
        try {
            const invitation = await resolveInvitationInput(' 012345678901 ');
            assert(new URL(requestedUrl).pathname === '/api/relay/lookup/012345678901',
                'PC ID lookup did not preserve leading zeroes');
            assert(invitation.hostId === 'test-host' && invitation.invitationId === '012345678901',
                'PC ID lookup did not create an OPAQUE host target');
            assert(invitation.code === '012345678901' && !invitation.token,
                'Temporary PC ID was confused with a persistent invitation');
        } finally {
            window.fetch = originalFetch;
        }
    });
    await test('account login and registration normalize email addresses', async () => {
        const originalFetch = window.fetch;
        const originalDeriveAccountKeys = deriveAccountKeys;
        const requests = [];
        document.getElementById('accountEmail').value = '  User@Example.COM  ';
        deriveAccountKeys = async () => ({ kdfSalt: 'test-salt', verifier: 'test-verifier', aesKey: null });
        window.fetch = async (url, options) => {
            requests.push({ url: String(url), options });
            return { ok: false, json: async () => ({ error: 'test response' }) };
        };
        try {
            await accountLogin();
            assert(new URL(requests[0].url).searchParams.get('email') === 'user@example.com',
                'Login did not normalize the email before requesting the account salt');
            assert(document.getElementById('accountStatus').textContent === 'test response',
                'Login did not report the account lookup response');

            document.getElementById('accountPassword').value = 'a sufficiently long account password';
            await accountRegister();
            assert(requests.length === 2, 'Registration did not reach the relay');
            assert(JSON.parse(requests[1].options.body).email === 'user@example.com',
                'Registration did not normalize the email before submitting it');
            assert(document.getElementById('accountStatus').textContent === 'test response',
                'Registration did not report the relay response');
        } finally {
            window.fetch = originalFetch;
            deriveAccountKeys = originalDeriveAccountKeys;
        }
    });
    await test('saved PCs sync locally while locked, then unlock and restore from cloud', async () => {
        const originalFetch = window.fetch;
        const originalDeriveAccountKeys = deriveAccountKeys;
        const originalAccountToken = accountToken;
        const originalAccountMasterKey = accountMasterKey;
        const originalAccountTokenStorage = localStorage.getItem(ACCOUNT_TOKEN_KEY);
        const originalSavedInvitations = localStorage.getItem(SAVED_INVITATIONS_KEY);
        const form = document.getElementById('invitationForm');
        const originalRequestSubmit = form.requestSubmit;
        const key = await crypto.subtle.generateKey({ name: 'AES-GCM', length: 256 }, false, ['encrypt', 'decrypt']);
        const stored = [];
        let nextSaveError = '';
        let submittedToken = '';
        const invitationPayload = {
            version: 1, relayOrigin: location.origin, hostId: 'saved-pc', invitationId: 'saved-invite',
            code: 'A'.repeat(43), serverPublicKey: 'B'.repeat(43),
        };
        const token = btoa(String.fromCharCode(...new TextEncoder().encode(JSON.stringify(invitationPayload))))
            .replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/g, '');
        const cloudOnlyPayload = {
            ...invitationPayload, hostId: 'cloud-only-pc', invitationId: 'cloud-only-invite',
        };
        const cloudOnlyToken = btoa(String.fromCharCode(...new TextEncoder().encode(JSON.stringify(cloudOnlyPayload))))
            .replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/g, '');
        const cloudOnlyNonce = crypto.getRandomValues(new Uint8Array(12));
        const cloudOnlyCiphertext = await crypto.subtle.encrypt(
            { name: 'AES-GCM', iv: cloudOnlyNonce }, key, new TextEncoder().encode(cloudOnlyToken));
        stored.push({
            invitation_id: 'cloud-only-invite', host_id: 'cloud-only-pc', host_name: 'Cloud-only PC',
            ciphertext: bytesToBase64Url(new Uint8Array(cloudOnlyCiphertext)),
            nonce: bytesToBase64Url(cloudOnlyNonce),
        });
        deriveAccountKeys = async () => ({ kdfSalt: 'test-salt', verifier: 'test-verifier', aesKey: key });
        accountToken = 'persisted-account-token-12345678901234567890';
        accountMasterKey = null;
        localStorage.setItem(ACCOUNT_TOKEN_KEY, accountToken);
        localStorage.removeItem(SAVED_INVITATIONS_KEY);
        window.fetch = async (url, options = {}) => {
            const parsed = new URL(String(url));
            if (parsed.pathname === '/api/account/me') {
                return { ok: true, json: async () => ({ account: { email: 'user@example.com', kdf_salt: 'test-salt' } }) };
            }
            if (parsed.pathname === '/api/account/kdf-salt') {
                return { ok: true, json: async () => ({ kdf_salt: 'test-salt' }) };
            }
            if (parsed.pathname === '/api/account/login') {
                return { ok: true, json: async () => ({ account_token: 'fresh-account-token-12345678901234567890' }) };
            }
            if (parsed.pathname === '/api/account/invitations' && options.method === 'PUT') {
                if (nextSaveError) {
                    const error = nextSaveError;
                    nextSaveError = '';
                    return { ok: false, json: async () => ({ error }) };
                }
                const item = JSON.parse(options.body);
                stored.unshift({
                    invitation_id: item.invitation_id, host_id: item.host_id, host_name: item.host_name,
                    ciphertext: item.ciphertext, nonce: item.nonce,
                });
                return { ok: true, json: async () => ({ status: 'saved' }) };
            }
            if (parsed.pathname === '/api/account/invitations') {
                return { ok: true, json: async () => ({ invitations: [...stored] }) };
            }
            throw new Error(`Unexpected request: ${parsed.pathname}`);
        };
        try {
            await saveSavedInvitation({
                token, hostId: 'saved-pc', hostName: 'Saved PC', invitationId: 'saved-invite',
            });
            assert(loadSavedInvitations()[0].token === token, 'Invitation was not saved locally while account was locked');
            await accountRefresh();
            assert(!document.getElementById('accountUnlockPanel').hidden, 'Locked account did not show its unlock prompt');
            assert(document.getElementById('cloudInvitationList') === null,
                'Cloud PCs still appear in the account menu');
            const savedList = document.getElementById('savedInvitations');
            assert(savedList.children.length === 2, 'Local and cloud PCs did not share one list');
            assert(savedList.children[0].textContent.includes('Saved locally'),
                'Local PC was not identified as locally saved');
            assert(savedList.children[1].textContent.includes('Saved in cloud'),
                'Cloud-only PC was not identified as cloud saved');
            assert(savedList.children[1].children[0].disabled,
                'Locked cloud-only PC should require account unlock');

            document.getElementById('accountUnlockPassword').value = 'a sufficiently long account password';
            await accountUnlock();
            assert(stored.length === 2, 'Unlock did not sync locally saved PCs to the cloud');
            assert(document.getElementById('accountUnlockPanel').hidden, 'Unlock prompt remained visible after login');
            assert(savedList.children.length === 2, 'Synced PC was duplicated instead of merged');
            assert(savedList.children[0].textContent.includes('Saved in cloud'),
                'Synced local PC was not marked as cloud saved');
            const mainButton = savedList.children[0].children[0];
            assert(!mainButton.disabled, 'Restored cloud PC remained locked');
            form.requestSubmit = () => { submittedToken = document.getElementById('invitationInput').value; };
            mainButton.click();
            await new Promise(resolve => setTimeout(resolve, 0));
            assert(submittedToken === token, 'Synced invitation was not restored to the connect form');
            submittedToken = '';
            savedList.children[1].children[0].click();
            await new Promise(resolve => setTimeout(resolve, 0));
            assert(submittedToken === cloudOnlyToken, 'Cloud-only invitation was not decrypted from the shared list');
            nextSaveError = 'Cloud storage is unavailable.';
            await saveSavedInvitation({
                token, hostId: 'saved-pc', hostName: 'Saved PC', invitationId: 'failed-save',
            });
            assert(document.getElementById('accountStatus').textContent.includes('Cloud storage is unavailable.'),
                'Cloud save failure was hidden from the user');
        } finally {
            window.fetch = originalFetch;
            deriveAccountKeys = originalDeriveAccountKeys;
            accountToken = originalAccountToken;
            accountMasterKey = originalAccountMasterKey;
            if (originalAccountTokenStorage === null) localStorage.removeItem(ACCOUNT_TOKEN_KEY);
            else localStorage.setItem(ACCOUNT_TOKEN_KEY, originalAccountTokenStorage);
            if (originalSavedInvitations === null) localStorage.removeItem(SAVED_INVITATIONS_KEY);
            else localStorage.setItem(SAVED_INVITATIONS_KEY, originalSavedInvitations);
            form.requestSubmit = originalRequestSubmit;
        }
    });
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
    await test('invitation validation and session-key SDP authentication', async () => {
        const payload = {
            version: 1, relayOrigin: location.origin, hostId: 'private-pc', invitationId: 'invite-123',
            code: 'A'.repeat(43), serverPublicKey: 'B'.repeat(43),
        };
        const token = btoa(String.fromCharCode(...new TextEncoder().encode(JSON.stringify(payload))))
            .replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/g, '');
        assert(parseInvitation(token).hostId === 'private-pc', 'Invitation code was not parsed');
        assert(parseInvitation(`${location.origin}/#invite=${token}`).invitationId === 'invite-123',
            'Invitation link was not parsed');
        let incompleteRejected = false;
        try { parseInvitation(btoa(JSON.stringify({ version: 1 }))); }
        catch { incompleteRejected = true; }
        assert(incompleteRejected, 'Incomplete invitation accepted');
        const key = btoa(String.fromCharCode(...new Uint8Array(32).fill(7)))
            .replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/g, '');
        const tag = await createSdpAuthenticationTag('offer', 'test-session', 'offer-sdp', key);
        assert(tag.length === 43, 'Authentication tag has the wrong encoding');
        assert(await verifySdpAuthenticationTag('offer', 'test-session', 'offer-sdp', tag, key),
            'Correct SDP authentication tag was rejected');
        assert(!await verifySdpAuthenticationTag('offer', 'test-session', 'changed-sdp', tag, key),
            'Modified SDP passed authentication');
    });
    await test('invitation code and host password form the OPAQUE credential', () => {
        const code = 'C'.repeat(43);
        const password = 'a sufficiently long host password';
        assert(createOpaqueCredential(code, password) === `${code}:${password}`,
            'OPAQUE credential did not include both the invitation code and host password');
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
