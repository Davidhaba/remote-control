document.addEventListener('gesturestart', event => event.preventDefault(), { passive: false });
document.addEventListener('gesturechange', event => event.preventDefault(), { passive: false });
document.addEventListener('gestureend', event => event.preventDefault(), { passive: false });
const socket = io();
socket.on('connect_error', (err) => {
    console.error('Socket connect error', err);
});

let isConnected = false;
let selectedHost = null;
let selectedHostName = null;
let tabSwitchTimer = null;
let viewSwitchTimer = null;
let keyboardTabSwitchTimer = null;
let activeSessionId = null;
let rtcSetupGeneration = 0;
let pointerChannel = null;
let statsTimer = null;
let statsPrevious = null;
let latestHostInfo = null;
const pendingPings = new Map();
const pressedKeys = new Set();
const pressedButtons = new Set();
const pointerSender = RemoteCore.createPointerSender(() => pointerChannel, () => performance.now(), requestAnimationFrame, cancelAnimationFrame);
let webrtcPeer = null;
let webrtcChannel = null;
let webrtcReady = false;
let remoteMediaStream = null;
let pendingRemoteCandidates = [];
let remoteDescriptionSet = false;

let lastMouseX = 0, lastMouseY = 0;
let mouseSetupDone = false;
const TAP_MAX_MS = 250;
const TAP_MOVE_THRESHOLD = 10;
const TOUCHPAD_DRAG_THRESHOLD = 4;
const TOUCHPAD_SENSITIVITY = 1.6;

const __hostItems = [];
const __recentItems = [];

let noticeTimer = null;
let noticeHideTimer = null;

function showNotice(message, type = 'info') {
    const notice = document.getElementById('appNotice');
    if (!notice) return;
    clearTimeout(noticeTimer);
    clearTimeout(noticeHideTimer);
    if (!message) {
        notice.className = 'app-notice';
        noticeHideTimer = setTimeout(() => {
            notice.textContent = '';
        }, 180);
        return;
    }
    notice.className = `app-notice ${type}`;
    notice.textContent = message;
    if (type !== 'loading') {
        noticeTimer = setTimeout(() => {
            notice.className = 'app-notice';
            noticeHideTimer = setTimeout(() => {
                notice.textContent = '';
            }, 180);
        }, 3200);
    }
}

function getStatusElement() {
    const state = { _className: '', _textContent: '' };
    Object.defineProperties(state, {
        className: {
            set(value) { state._className = value || ''; },
            get() { return state._className; }
        },
        textContent: {
            set(value) {
                state._textContent = value || '';
                const type = state._className.includes('error') ? 'error'
                    : state._className.includes('loading') ? 'loading' : 'info';
                if (type !== 'info') {
                    showNotice(state._textContent, type);
                }
            },
            get() { return state._textContent; }
        }
    });
    return state;
}

function escapeHtml(value) {
    return String(value ?? '').replace(/[&<>"']/g, character => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[character]);
}

function setListMessage(listId, message, type = 'info') {
    const list = document.getElementById(listId);
    if (!list) return;
    const messageElement = document.getElementById(`${listId}Message`);
    if (!messageElement) return;
    messageElement.className = `list-message-overlay ${type}`;
    messageElement.innerHTML = `<i class="fa ${type === 'loading' ? 'fa-spinner fa-spin' : type === 'error' ? 'fa-exclamation-circle' : 'fa-info-circle'}"></i><span>${escapeHtml(message)}</span>`;
}

function clearListMessage(listId) {
    const messageElement = document.getElementById(`${listId}Message`);
    if (!messageElement) return;
    messageElement.className = 'list-message-overlay';
    messageElement.textContent = '';
}

let isMobileBrowser = detectMobileBrowser();
let isMobileTouchSession = () => isMobileBrowser;
let retryPassword = '';
let retryHostId = null;
let suppressConnectionOverlay = false;
let retryInProgress = false;
let webrtcConnectionTimer = null;
let connectAttemptTimer = null;
let connectAttemptId = 0;
let hostDataSendingEnabled = true;
let clientDataSendingEnabled = true;
let touchInputMode = 'touchpad';
let touchGesture = null;
let touchpadHold = null;
let screenZoom = 1;
let screenOffsetX = 0;
let screenOffsetY = 0;
let pinchGesture = null;
let ignoreMouseUntil = 0;
const STREAM_SETTINGS_STORAGE_KEY = 'remoteControl.streamSettings';
const QUALITY_PROFILES = ['low', 'medium', 'high'];
const CLIENT_CONNECT_TIMEOUT = 30000;
const WEBRTC_CONNECTION_TIMEOUT = 20000;

const headerDragState = {
    active: false,
    startX: 0,
    startScrollLeft: 0,
    trackWidth: 0,
    maxScroll: 0
};

function detectMobileBrowser() {
    const userAgentData = navigator.userAgentData;
    const userAgent = navigator.userAgent || '';
    const mobileUserAgent = /android|iphone|ipod|mobile/i.test(userAgent.toLowerCase());
    const mobileUserAgentData = userAgentData && userAgentData.mobile === true;
    return mobileUserAgentData || mobileUserAgent || navigator.maxTouchPoints > 1;
}

function updateHeaderScrollbar() {
    const headerEl = document.getElementById('headerEl');
    const headerScrollbar = document.querySelector('.header-scrollbar');
    const thumb = document.querySelector('.header-scrollbar-thumb');
    const track = document.querySelector('.header-scrollbar-track');
    if (!headerScrollbar || !headerEl || !thumb || !track) {
        return;
    }

    const maxScroll = headerEl.scrollWidth - headerEl.clientWidth;
    const trackWidth = track.getBoundingClientRect().width || 1;
    if (maxScroll <= 1) {
        thumb.style.width = '0px';
        thumb.style.left = '0px';
        headerScrollbar.style.display = 'none';
        return;
    }

    const ratio = Math.max(0.18, headerEl.clientWidth / headerEl.scrollWidth);
    const thumbWidth = Math.max(24, ratio * trackWidth);
    const progress = headerEl.scrollLeft / maxScroll;
    const left = progress * Math.max(0, trackWidth - thumbWidth);

    headerScrollbar.style.display = 'block';
    thumb.style.width = thumbWidth + 'px';
    thumb.style.left = left + 'px';
    headerDragState.trackWidth = trackWidth;
    headerDragState.maxScroll = maxScroll;
}

function startHeaderDrag(event) {
    const headerEl = document.getElementById('headerEl');
    const thumb = document.querySelector('.header-scrollbar-thumb');
    const track = document.querySelector('.header-scrollbar-track');
    if (!headerEl || !thumb || !track) {
        return;
    }

    if (event.pointerType === 'mouse' && event.button !== 0) {
        return;
    }

    event.preventDefault();
    event.stopPropagation();
    headerDragState.active = true;
    headerDragState.startX = event.clientX;
    headerDragState.startScrollLeft = headerEl.scrollLeft;
    headerDragState.trackWidth = track.getBoundingClientRect().width || 1;
    headerDragState.maxScroll = headerEl.scrollWidth - headerEl.clientWidth;
    thumb.setPointerCapture?.(event.pointerId);
}

function moveHeaderDrag(event) {
    const headerEl = document.getElementById('headerEl');
    const thumb = document.querySelector('.header-scrollbar-thumb');
    if (!headerEl || !thumb || !headerDragState.active || headerDragState.maxScroll <= 1) {
        return;
    }

    const delta = event.clientX - headerDragState.startX;
    const thumbWidth = thumb.getBoundingClientRect().width || 24;
    const trackWidth = headerDragState.trackWidth || 1;
    const usableTrack = Math.max(1, trackWidth - thumbWidth);
    const scrollDelta = (delta / usableTrack) * headerDragState.maxScroll;
    headerEl.scrollLeft = Math.max(0, Math.min(headerDragState.maxScroll, headerDragState.startScrollLeft + scrollDelta));
    updateHeaderScrollbar();
}

function endHeaderDrag() {
    headerDragState.active = false;
}

window.addEventListener('load', () => {
    setTouchInputMode(getStoredTouchInputMode());
    setupMouseEvents();
    const bottomPanel = document.getElementById('bottomPanel');
    if (bottomPanel) {
        bottomPanel.classList.remove('is-open');
        bottomPanel.setAttribute('aria-hidden', 'true');
    }
    const rightPanel = document.getElementById('rightPanel');
    if (rightPanel && !rightPanel.classList.contains('collapsed')) {
        rightPanel.classList.add('collapsed');
    }
    const headerEl = document.getElementById('headerEl');
    const thumb = document.querySelector('.header-scrollbar-thumb');
    const track = document.querySelector('.header-scrollbar-track');
    let _headerResizeTimeout = null;
    const _scheduleHeaderUpdate = () => {
        if (_headerResizeTimeout) clearTimeout(_headerResizeTimeout);
        _headerResizeTimeout = setTimeout(updateHeaderScrollbar, 30);
    };
    if (headerEl) {
        headerEl.addEventListener('scroll', updateHeaderScrollbar);
        try {
            const ro = new ResizeObserver(_scheduleHeaderUpdate);
            ro.observe(headerEl);
        } catch (e) {
        }
        try {
            const mo = new MutationObserver(_scheduleHeaderUpdate);
            mo.observe(headerEl, { childList: true, subtree: true, attributes: true });
        } catch (e) {
        }
    }
    if (thumb) {
        thumb.addEventListener('pointerdown', startHeaderDrag);
        thumb.addEventListener('pointermove', moveHeaderDrag);
        thumb.addEventListener('pointerup', endHeaderDrag);
        thumb.addEventListener('pointercancel', endHeaderDrag);
        thumb.addEventListener('lostpointercapture', endHeaderDrag);
    }
    if (track) {
        track.addEventListener('pointerdown', (event) => {
            const headerEl = document.getElementById('headerEl');
            const thumb = document.querySelector('.header-scrollbar-thumb');
            if (!headerEl || !thumb) {
                return;
            }

            if (event.pointerType === 'mouse' && event.button !== 0) {
                return;
            }

            event.preventDefault();
            const thumbRect = thumb.getBoundingClientRect();
            const clickX = event.clientX;
            const maxScroll = headerEl.scrollWidth - headerEl.clientWidth;
            if (maxScroll <= 1) {
                return;
            }
            const ratio = Math.max(0, Math.min(1, (clickX - track.getBoundingClientRect().left) / track.getBoundingClientRect().width));
            headerEl.scrollLeft = ratio * maxScroll;
            updateHeaderScrollbar();
        });
    }
    window.addEventListener('pointermove', moveHeaderDrag);
    window.addEventListener('pointerup', endHeaderDrag);
    window.addEventListener('resize', () => {
        updateHeaderWidth();
        updateTabIndicator(document.querySelector('.tab-btn.active'));
    });
    discoverHosts();
    updateHeaderWidth();
    updateTabIndicator(document.querySelector('.tab-btn.active'));
});

function switchTab(tab, event) {
    const activeButton = event && event.currentTarget ? event.currentTarget : document.querySelector(`.tab-btn[data-tab="${tab}"]`);
    const targetTab = document.getElementById('tab-' + tab);
    const currentTab = document.querySelector('.tab-content.active');

    if (!activeButton || !targetTab || targetTab === currentTab) {
        updateTabIndicator(activeButton);
        return;
    }

    clearTimeout(tabSwitchTimer);
    document.querySelectorAll('.tab-btn').forEach(btn => btn.classList.toggle('active', btn === activeButton));
    if (currentTab) {
        currentTab.classList.remove('active');
    }
    updateTabIndicator(activeButton);

    const allTabs = document.querySelectorAll('.tab-btn');
    allTabs.forEach(btn => {
        const selected = btn === activeButton;
        btn.setAttribute('aria-selected', String(selected));
        btn.tabIndex = selected ? 0 : -1;
    });

    document.querySelectorAll('.tab-content').forEach(content => {
        content.setAttribute('aria-hidden', String(content !== targetTab));
    });

    tabSwitchTimer = setTimeout(() => {
        targetTab.classList.add('active');
        if (tab === 'recent') renderRecentHosts();
    }, 120);
}

function updateTabIndicator(activeButton) {
    const tabs = document.querySelector('.tabs');
    const indicator = document.querySelector('.tab-indicator');
    if (!tabs || !indicator || !activeButton) return;

    indicator.style.width = `${activeButton.offsetWidth}px`;
    indicator.style.transform = `translate3d(${activeButton.offsetLeft}px, 0, 0)`;
}

function discoverHosts() {
    setListMessage('hostList', 'Searching for hosts...', 'loading');

    fetch('/api/discover-hosts')
        .then(res => res.json())
        .then(data => {
            const hostList = document.getElementById('hostList');
            hostList.innerHTML = '';
            clearListMessage('hostList');
            __hostItems.length = 0;
            if (!data.hosts || data.hosts.length === 0) {
                setListMessage('hostList', 'No hosts found');
                return;
            }
            data.hosts.forEach(host => {
                const item = document.createElement('div');
                item.className = 'host-item';
                const hostName = host.name || host.hostname || 'Unknown';
                const hostId = host.host_id || host.address || 'Unknown';
                item.innerHTML = `<div><span>${escapeHtml(hostName)}</span><span class="muted-text small-font">ID: ${escapeHtml(hostId)}</span></div>`;
                item.onclick = () => showPasswordModal(hostId, item, hostName);
                hostList.appendChild(item);
                __hostItems.push({ element: item, text: `${hostName} ${hostId} ${host.hostname || ''} ${host.address || ''}`.toLowerCase() });
            });
            if (document.getElementById('hostSearch')?.value?.trim()) {
                filterHosts();
            }
        })
        .catch(() => {
            const statusDiv = getStatusElement();
            statusDiv.className = 'status error';
            statusDiv.textContent = 'Search failed';
            const hostList = document.getElementById('hostList');
            if (__hostItems.length === 0) setListMessage('hostList', 'Search failed', 'error');
            else clearListMessage('hostList');
        });
}

function getRecentHosts() {
    try {
        const stored = JSON.parse(localStorage.getItem('remoteControl.recentHosts') || '[]');
        if (!Array.isArray(stored)) return [];
        const recent = stored.filter(host => host && typeof host.address === 'string').slice(0, 20)
            .map(({ address, label, lastConnected }) => ({ address, label, lastConnected }));
        // Migrate older history without retaining host passwords in browser storage.
        localStorage.setItem('remoteControl.recentHosts', JSON.stringify(recent));
        return recent;
    } catch (_) { return []; }
}

function saveRecentHost(address = null, password = null, label = null) {
    if (!address) return;
    const recent = getRecentHosts().filter(host => host.address !== address);
    recent.unshift({ address, label, lastConnected: Date.now() });
    try { localStorage.setItem('remoteControl.recentHosts', JSON.stringify(recent.slice(0, 20))); } catch (_) {}
}

function renderRecentHosts() {
    const recentList = document.getElementById('recentList');
    if (!recentList) return;
    recentList.innerHTML = '';
    clearListMessage('recentList');
    __recentItems.length = 0;
    const recent = getRecentHosts();
    if (!recent.length) {
        setListMessage('recentList', 'No recent computers');
        return;
    }
    recent.forEach(host => {
        const item = document.createElement('div');
        item.className = 'host-item';
        item.innerHTML = `<div><span>${escapeHtml(host.label || 'Unknown')}</span><span class="muted-text small-font">ID: ${escapeHtml(host.address)}</span></div><button type="button" class="recent-delete" title="Remove from history" aria-label="Remove ${escapeHtml(host.label || host.address)} from history"><i class="fa fa-trash"></i></button>`;
        item.onclick = () => reconnectRecentHost(host, item);
        item.querySelector('.recent-delete').onclick = (event) => deleteRecentHost(host.address, event);
        recentList.appendChild(item);
        __recentItems.push({ element: item, text: `${host.label || 'Unknown'} ${host.address}`.toLowerCase() });
    });
    if (document.getElementById('recentSearch')?.value?.trim()) {
        filterRecentHosts();
    }
}

function deleteRecentHost(address, event) {
    event?.stopPropagation();
    const recent = getRecentHosts().filter(host => host.address && host.address !== null && host.address !== address);
    try {
        localStorage.setItem('remoteControl.recentHosts', JSON.stringify(recent));
    } catch { }
    renderRecentHosts();
}

function reconnectRecentHost(host, element) {
    showPasswordModal(host.address, element, host.label || null);
}

function filterHosts() {
    const q = document.getElementById('hostSearch').value.trim().toLowerCase();
    __hostItems.forEach(it => {
        it.element.style.display = (!q || q === '' || it.text.includes(q)) ? '' : 'none';
    });
    const visibleItems = __hostItems.filter(it => it.element.style.display !== 'none');
    const hostList = document.getElementById('hostList');
    if (hostList) {
        clearListMessage('hostList');
        if (visibleItems.length === 0 && q.length > 0) {
            setListMessage('hostList', 'No matches found');
        }
    }
}

function filterRecentHosts() {
    const q = document.getElementById('recentSearch').value.trim().toLowerCase();
    __recentItems.forEach(it => {
        it.element.style.display = (!q || q === '' || it.text.includes(q)) ? '' : 'none';
    });
    const visibleItems = __recentItems.filter(it => it.element.style.display !== 'none');
    const recentList = document.getElementById('recentList');
    if (recentList) {
        clearListMessage('recentList');
        if (visibleItems.length === 0 && q.length > 0) {
            setListMessage('recentList', 'No matches found');
        }
    }
}

function showPasswordModal(targetAddress, element, hostName = null) {
    setPasswordModalPending(false);
    document.querySelectorAll('.host-item').forEach(el => el.classList.remove('selected'));
    if (element) element.classList.add('selected');
    selectedHost = targetAddress;
    selectedHostName = hostName;
    const modalInfo = document.getElementById('modalHostInfo');
    modalInfo.textContent = `Connecting to ${hostName || targetAddress}`;
    const passwordError = document.getElementById('passwordError');
    if (passwordError) passwordError.textContent = '';
    document.getElementById('passwordInput').value = '';
    document.getElementById('passwordModal').classList.add('active');
    document.getElementById('passwordInput').focus();
}

function setPasswordModalPending(pending) {
    const modal = document.getElementById('passwordModal');
    const input = document.getElementById('passwordInput');
    const cancelButton = document.getElementById('passwordCancelButton');
    const connectButton = document.getElementById('passwordConnectButton');
    if (!modal || !input || !cancelButton || !connectButton) return;

    modal.classList.toggle('is-pending', pending);
    input.disabled = pending;
    cancelButton.disabled = pending;
    connectButton.disabled = pending;
    connectButton.innerHTML = pending
        ? '<i class="fa fa-spinner fa-spin"></i> Connecting...'
        : 'Connect';
}

function showAuthenticationError() {
    const passwordInput = document.getElementById('passwordInput');
    const passwordError = document.getElementById('passwordError');
    showNotice('', 'info');
    setPasswordModalPending(false);
    if (passwordError) passwordError.textContent = 'Authentication failed. Enter the correct host password.';
    if (passwordInput) {
        passwordInput.focus();
        passwordInput.select();
    }
    document.getElementById('passwordModal')?.classList.add('active');
}

function showSetupModal() {
    document.getElementById('setupModal').classList.add('active');
}

function hideSetupModal(event) {
    if (event && event.target !== event.currentTarget) return;
    document.getElementById('setupModal').classList.remove('active');
}

function hidePasswordModal(event) {
    if (event && event.target !== event.currentTarget) return;
    if (document.getElementById('passwordModal')?.classList.contains('is-pending')) return;
    document.getElementById('passwordModal').classList.remove('active');
}

function cancelPasswordModal() {
    if (document.getElementById('passwordModal')?.classList.contains('is-pending')) return;
    hidePasswordModal();
    selectedHost = null;
}

function submitPasswordModal(event) {
    event.preventDefault();
    const passwordInput = document.getElementById('passwordInput');
    const password = passwordInput.value || '';
    if (!password.trim()) {
        passwordInput.focus();
        return;
    }
    setPasswordModalPending(true);
    connectToHost(selectedHost, password, selectedHostName);
}

function clearConnectAttemptTimer() {
    if (connectAttemptTimer) {
        clearTimeout(connectAttemptTimer);
        connectAttemptTimer = null;
    }
}

function clearWebRTCConnectionTimer() {
    if (webrtcConnectionTimer) {
        clearTimeout(webrtcConnectionTimer);
        webrtcConnectionTimer = null;
    }
}

function startWebRTCConnectionTimer(peer) {
    clearWebRTCConnectionTimer();
    webrtcConnectionTimer = setTimeout(async () => {
        if (peer !== webrtcPeer || webrtcReady) return;
        webrtcConnectionTimer = null;
        await failWebRTCConnection('WebRTC connection timed out.', 'The WebRTC connection could not be established. Retry to try again.');
    }, WEBRTC_CONNECTION_TIMEOUT);
}

function startConnectAttemptTimer(address, attemptId) {
    clearConnectAttemptTimer();
    connectAttemptTimer = setTimeout(() => {
        if (attemptId !== connectAttemptId || selectedHost !== address) return;
        connectAttemptTimer = null;
        connectAttemptId++;
        setPasswordModalPending(false);
        const statusDiv = getStatusElement();
        statusDiv.className = 'status error';
        statusDiv.textContent = 'Connection timed out. The host did not respond.';
        fetch('/api/disconnect', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ socket_id: socket.id })
        }).catch(() => { });
    }, CLIENT_CONNECT_TIMEOUT);
}

function connectToHost(address, password, hostName = null) {
    const statusDiv = getStatusElement();
    if (!address) {
        setPasswordModalPending(false);
        statusDiv.className = 'status error';
        statusDiv.textContent = 'No host selected';
        return;
    }

    hideConnectionOverlay();
    retryPassword = password;
    retryHostId = address;
    const attemptId = ++connectAttemptId;
    startConnectAttemptTimer(address, attemptId);

    fetch('/api/connect', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
            host_id: address,
            socket_id: socket.id,
            password: password
        })
    })
        .then(res => res.json())
        .then(data => {
            if (attemptId !== connectAttemptId) return;
            if (window.RC_VERBOSE) console.log('[browser] connect response', data);
            if (data.status === 'connected') {
                saveRecentHost(address, password, hostName);
                renderRecentHosts();
            } else {
                clearConnectAttemptTimer();
                setPasswordModalPending(false);
                statusDiv.className = 'status error';
                statusDiv.textContent = data.error || 'Connection failed';
            }
        })
        .catch((err) => {
            if (attemptId !== connectAttemptId) return;
            console.error('[browser] connect request failed', err);
            clearConnectAttemptTimer();
            setPasswordModalPending(false);
            statusDiv.className = 'status error';
            statusDiv.textContent = 'Connection error';
        });
}

function showConnectionOverlay(title, message) {
    const overlay = document.getElementById('connectionOverlay');
    const titleEl = document.getElementById('connectionOverlayTitle');
    const textEl = document.getElementById('connectionOverlayText');
    if (!overlay || !titleEl || !textEl) return;
    titleEl.textContent = title || 'Connection lost';
    textEl.textContent = message || 'The remote session was interrupted. Retry to reconnect.';
    overlay.style.display = 'flex';
}

function hideConnectionOverlay() {
    const overlay = document.getElementById('connectionOverlay');
    if (overlay) {
        overlay.style.display = 'none';
    }
}

async function failWebRTCConnection(statusMessage, overlayMessage) {
    if (retryInProgress || suppressConnectionOverlay) return;
    const endedSessionId = activeSessionId;
    suppressConnectionOverlay = true;
    await closeWebRTCConnection();
    suppressConnectionOverlay = false;
    const statusDiv = getStatusElement();
    statusDiv.className = 'status error';
    statusDiv.textContent = statusMessage;
    showConnectionOverlay('Connection failed', overlayMessage);
    fetch('/api/disconnect', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ socket_id: socket.id, session_id: endedSessionId })
    }).catch(() => { });
}

async function retryConnection() {
    if (retryInProgress) {
        return;
    }

    retryInProgress = true;
    hideConnectionOverlay();
    if (!retryHostId || !retryPassword) {
        retryInProgress = false;
        disconnectAndBack();
        return;
    }

    suppressConnectionOverlay = true;
    selectedHost = retryHostId;
    const endedSessionId = activeSessionId;
    await closeWebRTCConnection();
    hideConnectionOverlay();

    const statusDiv = getStatusElement();
    if (statusDiv) {
        statusDiv.className = 'status loading';
        statusDiv.textContent = 'Reconnecting...';
    }

    try {
        if (endedSessionId) await fetch('/api/disconnect', {
            method: 'POST', headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ socket_id: socket.id, session_id: endedSessionId })
        });
        const res = await fetch('/api/connect', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                host_id: retryHostId,
                socket_id: socket.id,
                password: retryPassword
            })
        });
        const data = await res.json();
        if (window.RC_VERBOSE) console.log('[browser] retry response', data);
        if (data.status === 'connected') {
            suppressConnectionOverlay = false;
            if (statusDiv) {
                statusDiv.className = 'status loading';
                statusDiv.textContent = 'Waiting for host authorization...';
            }
        } else {
            suppressConnectionOverlay = false;
            if (statusDiv) {
                statusDiv.className = 'status error';
                statusDiv.textContent = data.error || 'Retry failed';
            }
            showConnectionOverlay('Retry failed', data.error || 'Connection could not be restored.');
        }
    } catch (err) {
        console.error('[browser] retry request failed', err);
        suppressConnectionOverlay = false;
        if (statusDiv) {
            statusDiv.className = 'status error';
            statusDiv.textContent = 'Retry failed';
        }
        showConnectionOverlay('Retry failed', 'The relay could not be reached. Please try again.');
    } finally {
        retryInProgress = false;
    }
}

async function closeWebRTCConnection() {
    releaseAllInputs();
    rtcSetupGeneration++;
    activeSessionId = null;
    clearWebRTCConnectionTimer();
    clearInterval(statsTimer);
    statsTimer = null;
    statsPrevious = null;
    latestHostInfo = null;
    pendingPings.clear();
    renderConnectionStats();
    document.getElementById('hostStreamInfo').textContent = 'Waiting for host details';
    isConnected = false;
    screenZoom = 1;
    screenOffsetX = 0;
    screenOffsetY = 0;
    const screenContent = document.getElementById('screenContent');
    if (screenContent) {
        screenContent.style.transform = 'scale(1)';
        screenContent.style.transformOrigin = '0 0';
    }
    const channel = webrtcChannel;
    const pointer = pointerChannel;
    const peer = webrtcPeer;
    webrtcChannel = null;
    pointerChannel = null;
    webrtcPeer = null;
    webrtcReady = false;
    remoteDescriptionSet = false;
    pendingRemoteCandidates = [];
    if (channel) { try { channel.close(); } catch (_) {} }
    if (pointer) { try { pointer.close(); } catch (_) {} }
    if (peer) { try { peer.close(); } catch (_) {} }
    const remoteVideo = document.getElementById('remoteVideo');
    if (remoteVideo) {
        remoteVideo.pause();
        remoteVideo.srcObject = null;
    }
    const remoteAudio = document.getElementById('remoteAudio');
    remoteAudio.pause();
    remoteAudio.srcObject = null;
    remoteAudio.muted = true;
    updateTransmissionToggle('audioToggle', 'System audio', false);
    remoteMediaStream = null;
    document.getElementById('remoteCursorCircle').style.display = 'none';
    const keyboardInput = document.getElementById('keyboardInput');
    if (keyboardInput) keyboardInput.value = '';
    resetControlPanels();
}

function resetControlPanels() {
    clearTimeout(keyboardTabSwitchTimer);
    hostDataSendingEnabled = true;
    clientDataSendingEnabled = true;
    updateTransmissionToggle('hostDataToggle', 'Host data', true);
    updateTransmissionToggle('clientDataToggle', 'Client commands', true);
    const bottomPanel = document.getElementById('bottomPanel');
    if (bottomPanel) {
        bottomPanel.classList.remove('is-open');
        bottomPanel.setAttribute('aria-hidden', 'true');
    }
    const tab = document.querySelector('.panel-toolbar button.active');
    if (tab) tab.classList.remove('active');
    const buttons = document.querySelectorAll('.panel-toolbar button');
    buttons.forEach(btn => btn.classList.remove('active'));
    const tabs = document.querySelectorAll('.panel-tab');
    tabs.forEach(el => el.classList.remove('active'));
    const defaultButton = document.querySelector('.panel-toolbar button[data-tab="mouse"]');
    const defaultTab = document.getElementById('panel-mouse');
    if (defaultButton) defaultButton.classList.add('active');
    if (defaultTab) defaultTab.classList.add('active');
    setTouchInputMode(getStoredTouchInputMode());
}

function getStoredTouchInputMode() {
    try {
        return localStorage.getItem('remoteControl.touchInputMode') === 'touch' ? 'touch' : 'touchpad';
    } catch (error) {
        return 'touchpad';
    }
}

function setTouchInputMode(mode) {
    touchInputMode = mode === 'touchpad' ? 'touchpad' : 'touch';
    try {
        localStorage.setItem('remoteControl.touchInputMode', touchInputMode);
    } catch (error) {
    }
    document.querySelectorAll('.mode-option').forEach(button => {
        button.classList.toggle('active', button.dataset.mode === touchInputMode);
    });
    const description = document.getElementById('touchModeDescription');
    if (description) {
        description.textContent = touchInputMode === 'touchpad'
            ? 'Slide to move the cursor; tap to click at the cursor.'
            : 'Press to hold the mouse button; release to finish the drag.';
    }
}

function getStoredStreamSettings() {
    try {
        const stored = JSON.parse(localStorage.getItem(STREAM_SETTINGS_STORAGE_KEY) || '{}');
        const quality = QUALITY_PROFILES.includes(stored.quality) ? stored.quality : 'high';
        const fps = [15, 30, 60].includes(Number(stored.fps)) ? Number(stored.fps) : 60;
        const bitrateKbps = [1000, 2500, 5000, 10000, 20000].includes(Number(stored.bitrateKbps)) ? Number(stored.bitrateKbps) : 0;
        return { quality, fps, bitrateKbps };
    } catch (error) {
        return { quality: 'high', fps: 60 };
    }
}

function saveStreamSettings(settings) {
    try {
        localStorage.setItem(STREAM_SETTINGS_STORAGE_KEY, JSON.stringify(settings));
    } catch (error) {
    }
}

function applyStoredStreamSettings() {
    const settings = getStoredStreamSettings();
    const fpsSelect = document.getElementById('fpsSelect');
    if (fpsSelect && [15, 30, 60].includes(settings.fps)) fpsSelect.value = String(settings.fps);
    document.getElementById('bitrateSelect').value = String(settings.bitrateKbps || 0);
    document.querySelectorAll('[data-quality]').forEach(button => {
        button.classList.toggle('active', button.dataset.quality === settings.quality);
    });
    return settings;
}

function renderConnectionStats(metrics = {}) {
    const show = (id, value, suffix, digits = 0) => {
        document.getElementById(id).textContent = Number.isFinite(value) ? `${value.toFixed(digits)} ${suffix}` : '\u2014';
    };
    show('statFps', metrics.fps, 'FPS', 1);
    show('statMbps', metrics.mbps, 'Mbps', 2);
    show('statRtt', metrics.rttMs, 'ms');
    show('statLoss', Number.isFinite(metrics.loss) ? metrics.loss * 100 : null, '%', 1);
    show('statJitter', metrics.jitterMs, 'ms', 1);
    show('statJitterDelay', metrics.jitterDelayMs, 'ms', 1);
    document.getElementById('statRoute').textContent = metrics.route || 'Waiting';
}

function startConnectionStats(pc) {
    clearInterval(statsTimer);
    statsPrevious = null;
    let collecting = false;
    statsTimer = setInterval(async () => {
        if (pc !== webrtcPeer) return;
        const now = performance.now();
        for (const [id, sent] of pendingPings) if (now - sent > 10000) pendingPings.delete(id);
        const id = `${activeSessionId}:${Math.round(now)}`;
        if (sendCommand({ type: 'ping', id }, { allowWhenDisabled: true })) pendingPings.set(id, now);
        if (collecting) return;
        collecting = true;
        try {
            const report = await pc.getStats();
            if (pc !== webrtcPeer) return;
            const { metrics, snapshot } = RemoteCore.summarizeStats(report, statsPrevious);
            statsPrevious = snapshot;
            renderConnectionStats(metrics);
            // Report only measured fields. Loss is a fraction, RTT and jitter are milliseconds.
            const receiverReport = { type: 'receiver_report' };
            for (const key of ['loss', 'rttMs', 'jitterMs']) {
                if (Number.isFinite(metrics[key])) receiverReport[key] = metrics[key];
            }
            if (Object.keys(receiverReport).length > 1) sendCommand(receiverReport, { allowWhenDisabled: true });

        } catch (error) {
            if (window.RC_VERBOSE) console.warn('Connection statistics unavailable', error);
        } finally { collecting = false; }
    }, 1000);
}

async function startWebRTCSession() {
    if (webrtcPeer) return;
    if (!selectedHost || !activeSessionId) throw new Error('No authorized host session');
    const generation = ++rtcSetupGeneration;
    const sessionId = activeSessionId;
    const response = await fetch('/api/rtc-config', { cache: 'no-store' });
    if (!response.ok) throw new Error('Could not load connection configuration');
    const config = await response.json();
    if (!Array.isArray(config.iceServers)) throw new Error('Invalid connection configuration');
    if (generation !== rtcSetupGeneration || sessionId !== activeSessionId) return;
    const pc = new RTCPeerConnection({ iceServers: config.iceServers });
    webrtcPeer = pc;
    webrtcReady = false;
    startWebRTCConnectionTimer(pc);
    const streamSettings = applyStoredStreamSettings();
    const channel = pc.createDataChannel('control', { ordered: true });
    const pointer = pc.createDataChannel('pointer', { ordered: false, maxRetransmits: 0 });
    webrtcChannel = channel;
    pointerChannel = pointer;
    const transceiver = pc.addTransceiver('video', { direction: 'recvonly' });
    const codecs = window.RTCRtpReceiver?.getCapabilities?.('video')?.codecs || [];
    const h264 = codecs.filter(codec => codec.mimeType.toLowerCase() === 'video/h264');
    if (h264.length && transceiver.setCodecPreferences) {
        transceiver.setCodecPreferences([...h264, ...codecs.filter(codec => codec.mimeType.toLowerCase() !== 'video/h264')]);
    }
    pc.addTransceiver('audio', { direction: 'recvonly' });
    const remoteVideo = document.getElementById('remoteVideo');
    const updateVideoSize = () => {
        if (!latestHostInfo) {
            screenWidth = remoteVideo.videoWidth || screenWidth;
            screenHeight = remoteVideo.videoHeight || screenHeight;
        }
        window.dispatchEvent(new Event('resize'));
    };
    remoteVideo.onloadedmetadata = updateVideoSize;
    remoteVideo.onresize = updateVideoSize;
    pc.ontrack = event => {
        if (pc !== webrtcPeer) return;
        if (event.track.kind === 'audio') {
            const audio = document.getElementById('remoteAudio');
            audio.srcObject = new MediaStream([event.track]);
            audio.play().catch(() => showNotice('Enable system audio in Controls to start playback.'));
            return;
        }
        if (event.track.kind === 'video') {
            try { if ('jitterBufferTarget' in event.receiver) event.receiver.jitterBufferTarget = 0; } catch (_) {}
            try { if ('playoutDelayHint' in event.receiver) event.receiver.playoutDelayHint = 0; } catch (_) {}
        }
        if (!remoteMediaStream) remoteMediaStream = new MediaStream();
        if (!remoteMediaStream.getTracks().some(track => track.id === event.track.id)) remoteMediaStream.addTrack(event.track);
        remoteVideo.srcObject = remoteMediaStream;
        remoteVideo.play().catch(() => showNotice('Tap the remote screen to start video.'));
    };
    channel.onopen = () => {
        if (pc !== webrtcPeer) return;
        webrtcReady = true;
        clearWebRTCConnectionTimer();
        showNotice('');
        showScreenView();
        releaseAllInputs();
        sendCommand({ type: 'set_quality_profile', profile: streamSettings.quality });
        sendCommand({ type: 'set_stream_setting', setting: 'fps', value: streamSettings.fps });
        if (streamSettings.bitrateKbps) sendCommand({ type: 'set_bitrate', bitrateKbps: streamSettings.bitrateKbps });
        startConnectionStats(pc);
    };
    channel.onmessage = event => {
        if (pc !== webrtcPeer || typeof event.data !== 'string' || event.data.length > 65536) return;
        try {
            const payload = JSON.parse(event.data);
            if (payload.type === 'screen_info' && payload.width > 0 && payload.height > 0) {
                screenWidth = payload.width;
                screenHeight = payload.height;
                latestHostInfo = payload;
                const details = [`${payload.width} \u00d7 ${payload.height}`, payload.encoder];
                if (Number.isFinite(payload.fps)) details.push(`target ${payload.fps} FPS`);
                if (Number.isFinite(payload.bitrateKbps)) details.push(`target ${(payload.bitrateKbps / 1000).toFixed(1)} Mbps`);
                document.getElementById('hostStreamInfo').textContent = details.filter(Boolean).join(' \u00b7 ');
                updateVideoSize();
            } else if (payload.type === 'pong') {
                pendingPings.delete(payload.id);
            } else if (payload.type === 'error') {
                showNotice(String(payload.message || 'The host reported an error.'), 'error');
            }
        } catch (error) {
            if (window.RC_VERBOSE) console.warn('Invalid host message', error);
        }
    };
    channel.onclose = () => {
        if (pc !== webrtcPeer) return;
        releaseAllInputs();
        webrtcReady = false;
        clearInterval(statsTimer);
        if (!retryInProgress && !suppressConnectionOverlay) {
            failWebRTCConnection('Control connection closed.', 'The remote session was interrupted. Retry to reconnect.');
        }
    };
    pointer.onclose = () => {
        pointerSender.clear();
        if (pc === webrtcPeer && webrtcReady && !suppressConnectionOverlay) {
            failWebRTCConnection('Pointer connection closed.', 'The remote session was interrupted. Retry to reconnect.');
        }
    };
    channel.onerror = pointer.onerror = error => {
        if (window.RC_VERBOSE) console.warn('Remote input channel error', error);
    };
    pc.onicecandidate = event => {
        if (pc === webrtcPeer && event.candidate) socket.emit('webrtc_candidate', {
            browser_sid: socket.id, session_id: sessionId, target: 'host', candidate: event.candidate.toJSON(),
        });
    };
    pc.onconnectionstatechange = () => {
        if (pc !== webrtcPeer) return;
        if (pc.connectionState === 'connected') {
            hideConnectionOverlay();
            suppressConnectionOverlay = false;
        } else if (pc.connectionState === 'disconnected') {
            releaseAllInputs();
            showConnectionOverlay('Connection interrupted', 'Waiting for the connection to recover. You can also retry.');
        } else if (pc.connectionState === 'failed') {
            failWebRTCConnection('Connection failed.', 'The connection could not be established. Retry to try again.');
        }
    };
    await pc.setLocalDescription(await pc.createOffer());
    if (pc !== webrtcPeer) return;
    socket.emit('webrtc_offer', { browser_sid: socket.id, session_id: sessionId, offer: pc.localDescription.toJSON() });
}

socket.on('webrtc_answer', async data => {
    const pc = webrtcPeer;
    if (!pc || !data || data.browser_sid !== socket.id || data.session_id !== activeSessionId) return;
    try {
        await pc.setRemoteDescription(data.answer);
        if (pc !== webrtcPeer) return;
        remoteDescriptionSet = true;
        const candidates = pendingRemoteCandidates;
        pendingRemoteCandidates = [];
        for (const candidate of candidates) {
            if (pc !== webrtcPeer) return;
            await pc.addIceCandidate(candidate).catch(error => {
                if (window.RC_VERBOSE) console.warn('Could not use queued connection candidate', error);
            });
        }
    } catch (error) {
        if (pc === webrtcPeer) failWebRTCConnection('Connection negotiation failed.', error.message || 'The host could not start the video session. Retry to reconnect.');
    }
});

socket.on('webrtc_candidate', data => {
    const pc = webrtcPeer;
    if (!pc || !data || data.browser_sid !== socket.id || data.session_id !== activeSessionId || !data.candidate) return;
    if (!remoteDescriptionSet) {
        if (pendingRemoteCandidates.length < 128) pendingRemoteCandidates.push(data.candidate);
        return;
    }
    pc.addIceCandidate(data.candidate).catch(error => {
        if (window.RC_VERBOSE) console.warn('Could not use connection candidate', error);
    });
});

let screenWidth = 1280, screenHeight = 720;

socket.on('session_ready', async (data) => {
    const statusDiv = getStatusElement();
    try {
        if (data && data.browser_sid === socket.id && data.session_id && selectedHost && data.host_id === selectedHost) {
            if (activeSessionId === data.session_id) return;
            if (webrtcPeer) await closeWebRTCConnection();
            activeSessionId = data.session_id;
            clearConnectAttemptTimer();
            setPasswordModalPending(false);
            hidePasswordModal();
            statusDiv.className = 'status loading';
            statusDiv.textContent = 'Connecting via WebRTC...';
            await startWebRTCSession();
        } else {
            throw new Error('Host ID mismatch');
        }
    } catch (e) {
        if (statusDiv) {
            statusDiv.className = 'status error';
            statusDiv.textContent = e.message || 'Error starting WebRTC session';
        }
        await failWebRTCConnection('Could not start the connection.', e.message || 'Retry to reconnect.');
    }
});

socket.on('session_denied', (data) => {
    try {
        const isThisBrowser = data && data.browser_sid === socket.id;
        const isThisHost = data && data.host_id && selectedHost && data.host_id === selectedHost;
        if (isThisBrowser || isThisHost) {
            clearConnectAttemptTimer();
            showAuthenticationError();
        }
    } catch (e) {
        console.error(e);
    }
});

socket.on('session_ended', async (data) => {
    if (!data || !selectedHost || data.host_id !== selectedHost || data.session_id !== activeSessionId) return;
    await closeWebRTCConnection();
    isConnected = false;
    if (data.reason === 'webrtc_failed') {
        const statusDiv = getStatusElement();
        statusDiv.className = 'status error';
        statusDiv.textContent = 'WebRTC connection failed.';
        showConnectionOverlay('Connection failed', 'The connection could not be established. Retry to try again.');
    } else {
        showConnectionOverlay('Host connection lost', 'The connection to the host has been lost. Please retry.');
    }
});

function updateCursorDisplay() {
    if (!isConnected) return;
    const rect = getVideoContentRect();
    if (!rect.width || !rect.height) return;
    const content = document.getElementById('screenContent').getBoundingClientRect();
    const x = (rect.left + lastMouseX * rect.width / screenWidth - content.left) / screenZoom;
    const y = (rect.top + lastMouseY * rect.height / screenHeight - content.top) / screenZoom;
    const circle = document.getElementById('remoteCursorCircle');
    const size = 12 / screenZoom;
    circle.style.width = `${size}px`;
    circle.style.height = `${size}px`;
    circle.style.left = `${x - size / 2}px`;
    circle.style.top = `${y - size / 2}px`;
    circle.style.borderWidth = `${1.5 / screenZoom}px`;
    circle.style.display = 'block';
}

function getVideoContentRect() {
    const video = document.getElementById('remoteVideo');
    if (!video) return { left: 0, top: 0, width: 0, height: 0, right: 0, bottom: 0 };
    return RemoteCore.videoContentRect(video.getBoundingClientRect(), video.videoWidth || screenWidth, video.videoHeight || screenHeight);
}

function setupMouseEvents() {
    if (mouseSetupDone) return;
    const remoteVideo = document.getElementById('remoteVideo');
    if (!remoteVideo) return;
    mouseSetupDone = true;

    let cachedRect = getVideoContentRect();

    function coordsFromClient(clientX, clientY) {
        return RemoteCore.remotePoint(cachedRect, clientX, clientY, screenWidth, screenHeight);
    }

    function isInsideVideo(clientX, clientY) {
        return clientX >= cachedRect.left && clientX <= cachedRect.right
            && clientY >= cachedRect.top && clientY <= cachedRect.bottom;
    }

    remoteVideo.addEventListener('mouseenter', () => {
        cachedRect = getVideoContentRect();
    });

    remoteVideo.addEventListener('mousemove', (e) => {
        if (!isConnected || Date.now() < ignoreMouseUntil) return;
        cachedRect = getVideoContentRect();
        cachedRect.right = cachedRect.left + cachedRect.width;
        cachedRect.bottom = cachedRect.top + cachedRect.height;
        if (!cachedRect.width || !cachedRect.height || !isInsideVideo(e.clientX, e.clientY)) return;
        const coords = coordsFromClient(e.clientX, e.clientY);
        lastMouseX = coords.screenX;
        lastMouseY = coords.screenY;
        updateCursorDisplay();


        sendCommand({ type: 'mouse_move', x: coords.screenX / screenWidth, y: coords.screenY / screenHeight, normalized: true });
    });

    remoteVideo.addEventListener('mousedown', (e) => {
        if (!isConnected || Date.now() < ignoreMouseUntil) return;
        remoteVideo.focus({ preventScroll: true });
        if (remoteVideo.paused) remoteVideo.play().catch(() => {});
        e.preventDefault();
        cachedRect = getVideoContentRect();
        cachedRect.right = cachedRect.left + cachedRect.width;
        cachedRect.bottom = cachedRect.top + cachedRect.height;
        if (!cachedRect.width || !cachedRect.height || !isInsideVideo(e.clientX, e.clientY)) return;
        const coords = coordsFromClient(e.clientX, e.clientY);
        lastMouseX = coords.screenX;
        lastMouseY = coords.screenY;
        updateCursorDisplay();

        const button = e.button === 0 ? 'left' : e.button === 2 ? 'right' : 'middle';
        sendCommand({ type: 'mouse_down', button, x: coords.screenX / screenWidth, y: coords.screenY / screenHeight, normalized: true });
    });

    window.addEventListener('mouseup', (e) => {
        const releasedButton = e.button === 0 ? 'left' : e.button === 2 ? 'right' : 'middle';
        if (!isConnected || Date.now() < ignoreMouseUntil || !pressedButtons.has(releasedButton)) return;
        e.preventDefault();
        cachedRect = getVideoContentRect();
        cachedRect.right = cachedRect.left + cachedRect.width;
        cachedRect.bottom = cachedRect.top + cachedRect.height;
        if (!cachedRect.width || !cachedRect.height) { releaseAllInputs(); return; }
        const coords = coordsFromClient(e.clientX, e.clientY);
        lastMouseX = coords.screenX;
        lastMouseY = coords.screenY;
        updateCursorDisplay();

        const button = e.button === 0 ? 'left' : e.button === 2 ? 'right' : 'middle';
        sendCommand({ type: 'mouse_up', button, x: coords.screenX / screenWidth, y: coords.screenY / screenHeight, normalized: true });
    });

    remoteVideo.addEventListener('wheel', (e) => {
        e.preventDefault();
        cachedRect = getVideoContentRect();
        cachedRect.right = cachedRect.left + cachedRect.width;
        cachedRect.bottom = cachedRect.top + cachedRect.height;
        if (!isInsideVideo(e.clientX, e.clientY)) return;
        const clicks = e.deltaY > 0 ? -1 : 1;
        sendCommand({ type: 'mouse_scroll', clicks });
    }, { passive: false });

    remoteVideo.addEventListener('contextmenu', (e) => e.preventDefault());

    const screenArea = document.querySelector('.screen-area');
    const screenContent = document.getElementById('screenContent');
    const getMediaLayout = () => {
        if (!screenArea) return null;
        const areaRect = screenArea.getBoundingClientRect();
        const video = document.getElementById('remoteVideo');
        const videoWidth = video?.videoWidth || screenWidth;
        const videoHeight = video?.videoHeight || screenHeight;
        const areaWidth = screenArea.clientWidth || areaRect.width;
        const areaHeight = screenArea.clientHeight || areaRect.height;
        if (!areaWidth || !areaHeight || !videoWidth || !videoHeight) return null;
        const scale = Math.min(areaWidth / videoWidth, areaHeight / videoHeight);
        return {
            width: videoWidth * scale,
            height: videoHeight * scale,
            left: (areaWidth - videoWidth * scale) / 2,
            top: (areaHeight - videoHeight * scale) / 2,
            areaWidth,
            areaHeight
        };
    };
    const applyScreenTransform = () => {
        if (!screenContent) return;
        const media = getMediaLayout();
        if (!media) return;
        const scaledWidth = media.width * screenZoom;
        const scaledHeight = media.height * screenZoom;
        const centeredOffsetX = (media.areaWidth - scaledWidth) / 2 - media.left * screenZoom;
        const centeredOffsetY = (media.areaHeight - scaledHeight) / 2 - media.top * screenZoom;
        if (scaledWidth <= media.areaWidth) {
            screenOffsetX = centeredOffsetX;
        } else {
            const minOffsetX = media.areaWidth - (media.left + media.width) * screenZoom;
            const maxOffsetX = -media.left * screenZoom;
            screenOffsetX = Math.max(minOffsetX, Math.min(maxOffsetX, screenOffsetX));
        }
        if (scaledHeight <= media.areaHeight) {
            screenOffsetY = centeredOffsetY;
        } else {
            const minOffsetY = media.areaHeight - (media.top + media.height) * screenZoom;
            const maxOffsetY = -media.top * screenZoom;
            screenOffsetY = Math.max(minOffsetY, Math.min(maxOffsetY, screenOffsetY));
        }
        screenContent.style.transformOrigin = '0 0';
        screenContent.style.transform = `translate3d(${screenOffsetX}px, ${screenOffsetY}px, 0) scale(${screenZoom})`;
    };
    const ensureCursorVisible = () => {
        const media = getMediaLayout();
        if (!media) return;
        const video = document.getElementById('remoteVideo');
        const contentWidth = video?.videoWidth || screenWidth;
        const contentHeight = video?.videoHeight || screenHeight;
        screenOffsetX = media.areaWidth / 2
            - (media.left + lastMouseX * media.width / Math.max(1, contentWidth)) * screenZoom;
        screenOffsetY = media.areaHeight / 2
            - (media.top + lastMouseY * media.height / Math.max(1, contentHeight)) * screenZoom;
        applyScreenTransform();
    };
    window.addEventListener('resize', () => {
        applyScreenTransform();
        if (touchInputMode === 'touchpad') ensureCursorVisible();
        updateCursorDisplay();
    });
    if (window.visualViewport) {
        visualViewport.addEventListener('resize', () => {
            applyScreenTransform();
            if (touchInputMode === 'touchpad') ensureCursorVisible();
            updateCursorDisplay();
        });
    }
    const pinchDistance = (touches) => {
        const first = touches[0];
        const second = touches[1];
        return Math.hypot(second.clientX - first.clientX, second.clientY - first.clientY);
    };
    const updatePinchZoom = (event) => {
        if (!pinchGesture || event.touches.length < 2 || !screenContent) return;
        const first = event.touches[0];
        const second = event.touches[1];
        const midpointX = (first.clientX + second.clientX) / 2;
        const midpointY = (first.clientY + second.clientY) / 2;
        const areaRect = screenArea.getBoundingClientRect();
        const nextZoom = Math.max(1, Math.min(20, pinchGesture.startZoom * pinchDistance(event.touches) / pinchGesture.startDistance));
        const localX = (pinchGesture.startMidpointX - areaRect.left - pinchGesture.startOffsetX) / pinchGesture.startZoom;
        const localY = (pinchGesture.startMidpointY - areaRect.top - pinchGesture.startOffsetY) / pinchGesture.startZoom;
        screenZoom = nextZoom;
        screenOffsetX = pinchGesture.startOffsetX + (midpointX - pinchGesture.startMidpointX) - localX * (screenZoom - pinchGesture.startZoom);
        screenOffsetY = pinchGesture.startOffsetY + (midpointY - pinchGesture.startMidpointY) - localY * (screenZoom - pinchGesture.startZoom);
        pinchGesture.moved = pinchGesture.moved
            || Math.abs(pinchDistance(event.touches) - pinchGesture.startDistance) > TAP_MOVE_THRESHOLD
            || Math.hypot(
                midpointX - pinchGesture.startMidpointX,
                midpointY - pinchGesture.startMidpointY
            ) > TAP_MOVE_THRESHOLD;
        applyScreenTransform();
        updateCursorDisplay();
        if (touchInputMode === 'touchpad') ensureCursorVisible();
    };
    const releaseTouchpadHold = (sendClick) => {
        if (!touchpadHold) return;
        if (touchpadHold.timer) clearTimeout(touchpadHold.timer);
        const hold = touchpadHold;
        touchpadHold = null;
        sendCommand({ type: 'mouse_up', button: 'left', x: lastMouseX / screenWidth, y: lastMouseY / screenHeight, normalized: true });
        if (sendClick) {
            sendCommand({ type: 'mouse_click', button: 'left', x: lastMouseX / screenWidth, y: lastMouseY / screenHeight, normalized: true });
        }
    };
    const finishTouchGesture = (event) => {
        if (!isMobileTouchSession() || !touchGesture) return;
        event?.preventDefault();
        const gesture = touchGesture;
        touchGesture = null;
        if (gesture.button === 'right' && event?.touches?.length) {
            touchGesture = gesture;
            return;
        }
        if (gesture.buttonDown) {
            if (gesture.touchpadSecondTap && !gesture.moved) {
                releaseTouchpadHold(true);
                return;
            }
            sendCommand({ type: 'mouse_up', button: gesture.button, x: lastMouseX / screenWidth, y: lastMouseY / screenHeight, normalized: true });
            return;
        }
        if (touchInputMode !== 'touchpad' || gesture.moved) return;
        const elapsed = performance.now() - gesture.startedAt;
        if (elapsed > TAP_MAX_MS) return;
        const holdX = lastMouseX;
        const holdY = lastMouseY;
        sendCommand({ type: 'mouse_down', button: 'left', x: holdX / screenWidth, y: holdY / screenHeight, normalized: true });
        touchpadHold = {
            x: holdX,
            y: holdY,
            timer: setTimeout(() => releaseTouchpadHold(false), 250)
        };
    };

    if (screenArea) screenArea.addEventListener('touchstart', (event) => {
        if (!isConnected || !isMobileTouchSession() || event.touches.length < 1) return;
        event.preventDefault();
        if (event.touches.length >= 2) {
            if (touchpadHold) releaseTouchpadHold(false);
            if (touchGesture?.buttonDown) {
                sendCommand({ type: 'mouse_up', button: touchGesture.button, x: lastMouseX / screenWidth, y: lastMouseY / screenHeight, normalized: true });
            }
            touchGesture = null;
            pinchGesture = {
                startDistance: Math.max(1, pinchDistance(event.touches)),
                startedAt: performance.now(),
                moved: false,
                twoFingerTap: true,
                startZoom: screenZoom,
                startOffsetX: screenOffsetX,
                startOffsetY: screenOffsetY,
                startMidpointX: (event.touches[0].clientX + event.touches[1].clientX) / 2,
                startMidpointY: (event.touches[0].clientY + event.touches[1].clientY) / 2,
            };
            return;
        }
        if (pinchGesture) return;
        const touch = event.touches[0];
        const touchpad = touchInputMode === 'touchpad';
        cachedRect = getVideoContentRect();
        cachedRect.right = cachedRect.left + cachedRect.width;
        cachedRect.bottom = cachedRect.top + cachedRect.height;
        if (!touchpad && !isInsideVideo(touch.clientX, touch.clientY)) return;
        const coords = touchpad
            ? { screenX: touch.clientX, screenY: touch.clientY }
            : coordsFromClient(touch.clientX, touch.clientY);
        let button = 'left';
        let buttonDown = false;
        const isSecondTouchpadTap = touchpad && touchpadHold;
        if (isSecondTouchpadTap) {
            if (touchpadHold.timer) clearTimeout(touchpadHold.timer);
            touchpadHold.timer = null;
            buttonDown = true;
        } else if (event.touches.length >= 2) {
            sendCommand({ type: 'mouse_down', button: 'right', x: lastMouseX / screenWidth, y: lastMouseY / screenHeight, normalized: true });
            button = 'right';
            buttonDown = true;
        }
        if (isSecondTouchpadTap) {
            touchGesture = { startX: coords.screenX, startY: coords.screenY, lastX: coords.screenX, lastY: coords.screenY, startedAt: performance.now(), moved: false, buttonDown: true, touchpadSecondTap: true, button: 'left' };
        } else {
            touchGesture = { startX: coords.screenX, startY: coords.screenY, lastX: coords.screenX, lastY: coords.screenY, startedAt: performance.now(), moved: false, buttonDown, touchpadSecondTap: false, button };
        }
        ignoreMouseUntil = Date.now() + 500;
        if (!touchpad) {
            lastMouseX = coords.screenX;
            lastMouseY = coords.screenY;
            updateCursorDisplay();
            sendCommand({ type: 'mouse_move', x: coords.screenX / screenWidth, y: coords.screenY / screenHeight, normalized: true });
            sendCommand({ type: 'mouse_down', button: 'left', x: coords.screenX / screenWidth, y: coords.screenY / screenHeight, normalized: true });
            touchGesture.buttonDown = true;
        }
    }, { passive: false });

    if (screenArea) screenArea.addEventListener('touchmove', (event) => {
        if (!isConnected || !isMobileTouchSession() || event.touches.length < 1) return;
        event.preventDefault();
        if (pinchGesture) {
            updatePinchZoom(event);
            return;
        }
        if (!touchGesture) return;
        const touch = event.touches[0];
        const point = touchInputMode === 'touchpad' ? { screenX: touch.clientX, screenY: touch.clientY } : coordsFromClient(touch.clientX, touch.clientY);
        const deltaX = point.screenX - touchGesture.lastX;
        const deltaY = point.screenY - touchGesture.lastY;
        const moveDistance = Math.hypot(deltaX, deltaY);
        const moveThreshold = touchInputMode === 'touchpad' ? TOUCHPAD_DRAG_THRESHOLD : TAP_MOVE_THRESHOLD;
        touchGesture.pendingX = (touchGesture.pendingX || 0) + deltaX;
        touchGesture.pendingY = (touchGesture.pendingY || 0) + deltaY;
        touchGesture.moved = touchGesture.moved || moveDistance > moveThreshold;
        touchGesture.lastX = point.screenX;
        touchGesture.lastY = point.screenY;
        if (touchInputMode === 'touchpad') {
            const areaRect = screenArea.getBoundingClientRect();
            const remoteDiagonal = Math.hypot(screenWidth, screenHeight);
            const touchDiagonal = Math.max(1, Math.hypot(areaRect.width, areaRect.height));
            const scale = (remoteDiagonal / touchDiagonal) * TOUCHPAD_SENSITIVITY / Math.max(1, screenZoom);
            const dragDistance = Math.hypot(touchGesture.pendingX, touchGesture.pendingY);
            if (!touchGesture.moved && dragDistance > 0) {
                touchGesture.moved = true;
            }
            if (touchGesture.moved) {
                lastMouseX = Math.max(0, Math.min(screenWidth - 1, lastMouseX + touchGesture.pendingX * scale));
                lastMouseY = Math.max(0, Math.min(screenHeight - 1, lastMouseY + touchGesture.pendingY * scale));
                touchGesture.pendingX = 0;
                touchGesture.pendingY = 0;
            }
        } else {
            lastMouseX = point.screenX;
            lastMouseY = point.screenY;
        }
        sendCommand({ type: 'mouse_move', x: lastMouseX / screenWidth, y: lastMouseY / screenHeight, normalized: true });
        updateCursorDisplay();
        if (touchInputMode === 'touchpad') ensureCursorVisible();
    }, { passive: false });

    if (screenArea) screenArea.addEventListener('touchend', (event) => {
        if (pinchGesture) {
            event.preventDefault();
            if (event.touches.length === 0) {
                const gesture = pinchGesture;
                pinchGesture = null;
                if (gesture.twoFingerTap
                    && !gesture.moved
                    && performance.now() - gesture.startedAt <= TAP_MAX_MS) {
                    sendCommand({
                        type: 'mouse_click',
                        button: 'right',
                        x: lastMouseX / Math.max(1, screenWidth),
                        y: lastMouseY / Math.max(1, screenHeight),
                        normalized: true
                    });
                }
            }
            return;
        }
        finishTouchGesture(event);
    }, { passive: false });
    if (screenArea) screenArea.addEventListener('touchcancel', (event) => {
        if (pinchGesture) {
            event.preventDefault();
            pinchGesture = null;
            return;
        }
        finishTouchGesture(event);
    }, { passive: false });
    document.addEventListener('visibilitychange', () => {
        if (document.hidden && touchGesture) finishTouchGesture(null);
    });
    window.addEventListener('pagehide', () => {
        if (touchGesture) finishTouchGesture(null);
    });
}

function setupKeyboardInput() {
    setupDesktopKeyboard();
}

function setupDesktopKeyboard() {
    const input = document.getElementById('keyboardInput');
    if (!input || input.dataset.setup) return;
    input.dataset.setup = 'true';
    const isRemoteTarget = target => target === input || target === document.getElementById('remoteVideo');
    document.addEventListener('keydown', event => {
        if (!isConnected || !isRemoteTarget(event.target) || event.isComposing) return;
        // Virtual keyboards use input/composition events; physical keys retain their position and modifiers.
        if (!event.code || event.code === 'Unidentified') {
            if (event.key === 'Backspace' || event.key === 'Enter') {
                event.preventDefault();
                sendKey(event.key === 'Enter' ? 'return' : 'backspace');
            }
            return;
        }
        // Let a paste reach the local text field, then send its complete text once.
        if (event.target === input && event.code === 'KeyV' && (event.ctrlKey || event.metaKey)) return;
        event.preventDefault();
        if (!pressedKeys.has(event.code) && sendCommand({ type: 'key_down', code: event.code })) pressedKeys.add(event.code);
    });
    document.addEventListener('keyup', event => {
        if (!pressedKeys.has(event.code)) return;
        event.preventDefault();
        sendCommand({ type: 'key_up', code: event.code }, { allowWhenDisabled: true });
        pressedKeys.delete(event.code);
    });
    input.addEventListener('input', event => {
        if (event.isComposing) return;
        if (input.value) sendCommand({ type: 'write', text: input.value });
        input.value = '';
    });
    input.addEventListener('compositionend', () => {
        if (input.value) sendCommand({ type: 'write', text: input.value });
        input.value = '';
    });
    input.addEventListener('paste', event => {
        event.preventDefault();
        releaseAllInputs();
        const text = (event.clipboardData || window.clipboardData)?.getData('text');
        if (text) sendCommand({ type: 'write', text });
        input.value = '';
    });
    document.addEventListener('focusin', event => {
        if (!isRemoteTarget(event.target) && pressedKeys.size) releaseAllInputs();
    });
}

function releaseAllInputs() {
    pointerSender.clear();
    pressedKeys.clear();
    pressedButtons.clear();
    if (touchpadHold?.timer) clearTimeout(touchpadHold.timer);
    touchpadHold = null;
    touchGesture = null;
    pinchGesture = null;
    const channel = webrtcChannel;
    if (channel?.readyState === 'open') {
        try {
            if (channel.bufferedAmount > 65536) { webrtcPeer?.close(); return; }
            channel.send(JSON.stringify({ type: 'release_all' }));
        } catch (_) { webrtcPeer?.close(); }
    }
}

window.addEventListener('blur', releaseAllInputs);
window.addEventListener('pagehide', releaseAllInputs);
document.addEventListener('visibilitychange', () => { if (document.hidden) releaseAllInputs(); });
socket.on('disconnect', () => {
    const hadSession = Boolean(activeSessionId || webrtcPeer);
    closeWebRTCConnection();
    if (hadSession && !suppressConnectionOverlay) showConnectionOverlay('Relay connection lost', 'Reconnect to the relay, then retry your remote session.');
});

function sendKey(key) { sendCommand({ type: 'key_press', key }); }

function updateTransmissionToggle(id, label, enabled) {
    const button = document.getElementById(id);
    if (!button) return;
    button.classList.toggle('active', enabled);
    button.setAttribute('aria-pressed', String(enabled));
    button.textContent = `${label}: ${enabled ? 'On' : 'Off'}`;
}

function toggleHostDataSending() {
    hostDataSendingEnabled = !hostDataSendingEnabled;
    updateTransmissionToggle('hostDataToggle', 'Host data', hostDataSendingEnabled);
    sendCommand({ type: 'set_host_data_sending', enabled: hostDataSendingEnabled }, { allowWhenDisabled: true });
}

function toggleClientDataSending() {
    if (clientDataSendingEnabled) releaseAllInputs();
    clientDataSendingEnabled = !clientDataSendingEnabled;
    updateTransmissionToggle('clientDataToggle', 'Client commands', clientDataSendingEnabled);
}

function toggleAudio() {
    const audio = document.getElementById('remoteAudio');
    audio.muted = !audio.muted;
    updateTransmissionToggle('audioToggle', 'System audio', !audio.muted);
    audio.play().catch(() => showNotice('Tap System audio again to enable playback.'));
}

function sendCommand(cmd, options = {}) {
    if (!clientDataSendingEnabled && !options.allowWhenDisabled) return false;
    if (!webrtcReady) return false;
    if (cmd.type === 'mouse_move') return pointerSender.send(cmd);
    const channel = webrtcChannel;
    if (!channel || channel.readyState !== 'open') return false;
    if (['mouse_down', 'mouse_up', 'mouse_click'].includes(cmd.type)) cmd = { ...cmd, seq: pointerSender.watermark() };
    const message = JSON.stringify(cmd);
    if (message.length > 16384) {
        showNotice('Send text in smaller chunks (up to 16 KB).', 'error');
        return false;
    }
    if (channel.bufferedAmount + message.length > 65536) {
        pointerSender.clear();
        releaseAllInputs();
        failWebRTCConnection('Remote input is congested.', 'The session was stopped to release held keys and buttons. Retry to reconnect.');
        return false;
    }
    try {
        channel.send(message);
        if (cmd.type === 'mouse_down') pressedButtons.add(cmd.button);
        if (cmd.type === 'mouse_up') pressedButtons.delete(cmd.button);
        return true;
    } catch (_) {
        releaseAllInputs();
        return false;
    }
}

function setQualityProfile(profile) {
    const settings = getStoredStreamSettings();
    settings.quality = QUALITY_PROFILES.includes(profile) ? profile : 'medium';
    settings.bitrateKbps = 0;
    document.getElementById('bitrateSelect').value = '0';
    saveStreamSettings(settings);
    document.querySelectorAll('[data-quality]').forEach(button => {
        button.classList.toggle('active', button.dataset.quality === settings.quality);
    });
    sendCommand({ type: 'set_quality_profile', profile: settings.quality });
}

function setStreamSetting(setting, value) {
    const settings = getStoredStreamSettings();
    if (setting === 'fps') {
        settings.fps = [15, 30, 60].includes(Number(value)) ? Number(value) : 30;
        value = settings.fps;
        saveStreamSettings(settings);
    }
    sendCommand({ type: 'set_stream_setting', setting, value });
}

function setBitrate(value) {
    const settings = getStoredStreamSettings();
    settings.bitrateKbps = [1000, 2500, 5000, 10000, 20000].includes(Number(value)) ? Number(value) : 0;
    saveStreamSettings(settings);
    if (settings.bitrateKbps) sendCommand({ type: 'set_bitrate', bitrateKbps: settings.bitrateKbps });
    else sendCommand({ type: 'set_quality_profile', profile: settings.quality });
}

window.addEventListener('resize', updateCursorDisplay);

function showScreenView() {
    isConnected = true;
    switchMainView('screen');
    resetControlPanels();
    lastMouseX = Math.round(screenWidth / 2);
    lastMouseY = Math.round(screenHeight / 2);
    updateCursorDisplay();

    const qualitySection = document.getElementById('qualitySection');
    if (qualitySection) qualitySection.style.display = 'block';
    const mobileControlModeEl = document.getElementById('mobileControlMode');
    if (mobileControlModeEl) {
        mobileControlModeEl.hidden = !isMobileTouchSession();
        mobileControlModeEl.style.display = isMobileTouchSession() ? 'block' : 'none';
    }

    const rp = document.getElementById('rightPanel');
    if (rp) rp.classList.add('collapsed');
    const bottomPanel = document.getElementById('bottomPanel');
    if (bottomPanel && isMobileTouchSession()) {
        bottomPanel.classList.remove('is-open');
        bottomPanel.setAttribute('aria-hidden', 'true');
    }
    updateHeaderWidth();
    setupKeyboardInput();
}

function disconnectAndBack() {
    const endedSessionId = activeSessionId;
    closeWebRTCConnection();
    try {
        fetch('/api/disconnect', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ socket_id: socket.id, session_id: endedSessionId })
        }).catch(() => { });
    } catch (e) { }
    isConnected = false;
    retryPassword = '';
    retryHostId = null;
    hideConnectionOverlay();
    switchMainView('connect');
    showNotice('', 'info');
}

function switchMainView(targetView) {
    const connectView = document.getElementById('view-connect');
    const screenView = document.getElementById('view-screen');
    const connectHeader = document.querySelector('.connect-header');
    const screenHeader = document.getElementById('screenHeader');
    const incomingView = targetView === 'screen' ? screenView : connectView;
    const outgoingView = targetView === 'screen' ? connectView : screenView;
    if (!incomingView || !outgoingView || incomingView === outgoingView) return;

    document.body.classList.toggle('screen-active', targetView === 'screen');
    if (connectHeader) connectHeader.setAttribute('aria-hidden', String(targetView === 'screen'));
    if (screenHeader) screenHeader.setAttribute('aria-hidden', String(targetView !== 'screen'));

    clearTimeout(viewSwitchTimer);
    incomingView.style.display = 'block';
    incomingView.classList.remove('view-leaving');
    outgoingView.classList.remove('view-entering');
    incomingView.classList.add('view-visible', 'view-entering');
    outgoingView.classList.add('view-visible');

    requestAnimationFrame(() => {
        outgoingView.classList.add('view-leaving');
        incomingView.classList.remove('view-entering');
        if (targetView === 'connect') {
            updateTabIndicator(document.querySelector('.tab-btn.active'));
        }
    });

    viewSwitchTimer = setTimeout(() => {
        outgoingView.style.display = 'none';
        outgoingView.classList.remove('view-visible', 'view-leaving');
    }, 320);
}

function toggleControls() {
    const rp = document.getElementById('rightPanel');
    if (!rp) return;
    rp.classList.toggle('collapsed');
}

function toggleKeyboardPanel() {
    const panel = document.getElementById('bottomPanel');
    if (!panel) return;
    const isOpen = panel.classList.toggle('is-open');
    panel.setAttribute('aria-hidden', String(!isOpen));
}

function showKeyboardPanelTab(tabName) {
    const buttons = document.querySelectorAll('.panel-toolbar button');
    const tabs = document.querySelectorAll('.panel-tab');
    const targetTab = document.getElementById(`panel-${tabName}`);
    const currentTab = document.querySelector('.panel-tab.active');
    if (!targetTab || targetTab === currentTab) return;

    clearTimeout(keyboardTabSwitchTimer);
    buttons.forEach(btn => btn.classList.toggle('active', btn.dataset.tab === tabName));
    if (currentTab) currentTab.classList.remove('active');
    tabs.forEach(tab => tab.setAttribute('aria-hidden', String(tab !== targetTab)));

    keyboardTabSwitchTimer = setTimeout(() => {
        targetTab.classList.add('active');
    }, 100);
}

function togglePanel(btn = null) {
    if (!btn || btn.disabled) return;
    const rp = document.getElementById('screenHeader');
    if (!rp) return;
    rp.classList.toggle('collapsed');
    updateHeaderWidth();
    if (btn) {
        btn.disabled = true;
        setTimeout(() => {
            btn.disabled = false;
        }, 300);
    }
}

function updateHeaderWidth() {
    const header = document.getElementById('screenHeader');
    const headerEl = document.getElementById('headerEl');
    const hideBtn = document.getElementById('hide-panel-btn');
    if (!header || !headerEl) return;

    if (header.classList.contains('collapsed')) {
        header.style.setProperty('--header-width', '40px');
        return;
    }

    const contentWidth = headerEl.scrollWidth;
    const hideBtnWidth = hideBtn ? Math.max(40, hideBtn.getBoundingClientRect().width || parseFloat(getComputedStyle(hideBtn).width) || 40) : 40;
    const viewportWidth = window.innerWidth;
    const totalHeaderWidth = contentWidth + hideBtnWidth;
    const maxWidth = Math.max(0, Math.min(totalHeaderWidth, viewportWidth));
    header.style.setProperty('--header-width', `${maxWidth}px`);
}

function sendMouseClick(button) {
    const x = lastMouseX / Math.max(1, screenWidth);
    const y = lastMouseY / Math.max(1, screenHeight);
    sendCommand({ type: 'mouse_click', button, x, y, normalized: true });
}

let isFullscreen = false;
function toggleFullscreen() {
    isFullscreen = !isFullscreen;
    const btn = document.querySelector('.fullscreen-btn');
    if (btn) btn.innerHTML = isFullscreen ? '<i class="fa fa-compress"></i><t>Minimize</t>' : '<i class="fa fa-expand"></i><t>Fullscreen</t>';
    if (isFullscreen) { document.documentElement.requestFullscreen().catch(() => { }); } else { if (document.fullscreenElement) { document.exitFullscreen(); } }
}

document.addEventListener('keydown', (e) => { if (e.key === 'Escape' && isFullscreen) { toggleFullscreen(); } });

window.addEventListener('beforeunload', (e) => {
    releaseAllInputs();
    try {
        if (isConnected) {
            fetch('/api/disconnect', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ socket_id: socket.id, session_id: activeSessionId }),
                keepalive: true
            }).catch(() => { });
        }
    } catch (ex) { }
});
