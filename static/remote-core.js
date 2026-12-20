(function (root) {
    'use strict';
    const finite = value => typeof value === 'number' && Number.isFinite(value);
    const clamp = (value, min, max) => Math.max(min, Math.min(max, value));

    // The DOM box already includes pinch zoom and pan. object-fit adds the inset.
    function videoContentRect(box, width, height) {
        const scale = Math.min(box.width / Math.max(1, width), box.height / Math.max(1, height));
        const displayWidth = width * scale;
        const displayHeight = height * scale;
        const left = box.left + (box.width - displayWidth) / 2;
        const top = box.top + (box.height - displayHeight) / 2;
        return { left, top, width: displayWidth, height: displayHeight,
            right: left + displayWidth, bottom: top + displayHeight };
    }

    function remotePoint(rect, clientX, clientY, width, height) {
        return {
            screenX: clamp(Math.round((clientX - rect.left) * width / Math.max(1, rect.width)), 0, width - 1),
            screenY: clamp(Math.round((clientY - rect.top) * height / Math.max(1, rect.height)), 0, height - 1),
        };
    }

    function touchContact(rect, touch, width, height) {
        if (!rect.width || !rect.height || !Number.isSafeInteger(touch.identifier)
            || !finite(touch.clientX) || !finite(touch.clientY)) return null;
        const point = remotePoint(rect, touch.clientX, touch.clientY, width, height);
        const contact = {
            pointerId: touch.identifier,
            x: point.screenX / Math.max(1, width - 1),
            y: point.screenY / Math.max(1, height - 1),
            normalized: true,
        };
        // Browsers report the ellipse in CSS pixels. Use the same transformed video box as the center.
        if (finite(touch.radiusX) && touch.radiusX > 0) contact.radiusX = touch.radiusX * width / rect.width;
        if (finite(touch.radiusY) && touch.radiusY > 0) contact.radiusY = touch.radiusY * height / rect.height;
        if (finite(touch.rotationAngle)) contact.rotationAngle = touch.rotationAngle;
        if (finite(touch.force)) contact.force = clamp(touch.force, 0, 1);
        return contact;
    }

    function centeredViewportOffset(media, normalizedX, normalizedY, zoom) {
        return {
            x: media.areaWidth / 2 - (media.left + normalizedX * media.width) * zoom,
            y: media.areaHeight / 2 - (media.top + normalizedY * media.height) * zoom,
        };
    }

    function classifyTwoFingerMode(mode, startDistance, currentDistance, startX, startY, currentX, currentY) {
        if (mode === 'zoom' || mode === 'scroll') return mode;
        const distanceChange = Math.abs(currentDistance - startDistance);
        const zoomThreshold = Math.max(8, startDistance * 0.04);
        if (distanceChange >= zoomThreshold) return 'zoom';
        const deltaX = currentX - startX;
        const deltaY = currentY - startY;
        if (Math.abs(deltaY) >= 10 && Math.abs(deltaY) >= Math.abs(deltaX) * 0.75) return 'scroll';
        return null;
    }

    function touchScrollClicks(deltaY, pixelsPerClick = 18) {
        return clamp(deltaY / Math.max(1, pixelsPerClick), -20, 20);
    }

    function touchpadPointerScale(remoteDiagonal, touchDiagonal, zoom, sensitivity = 1.6) {
        const safeZoom = Math.max(1, zoom);
        const zoomExponent = 0.5 + 0.25 * (1 - 1 / safeZoom);
        return (remoteDiagonal / Math.max(1, touchDiagonal))
            * sensitivity
            / Math.pow(safeZoom, zoomExponent);
    }

    function summarizeStats(report, previous) {
        const entries = Array.from(report.values());
        const inbound = entries.find(stat => stat.type === 'inbound-rtp' && (stat.kind === 'video' || stat.mediaType === 'video'));
        const transport = entries.find(stat => stat.type === 'transport' && stat.selectedCandidatePairId);
        const pair = (transport && report.get(transport.selectedCandidatePairId))
            || entries.find(stat => stat.type === 'candidate-pair' && stat.state === 'succeeded' && (stat.nominated || stat.selected));
        const local = pair && report.get(pair.localCandidateId);
        const remote = pair && report.get(pair.remoteCandidateId);
        const metrics = { fps: null, mbps: null, loss: null, rttMs: null, jitterMs: null, jitterDelayMs: null, route: 'Waiting' };
        if (pair) {
            if (finite(pair.currentRoundTripTime)) metrics.rttMs = pair.currentRoundTripTime * 1000;
            if (local && remote) metrics.route = local.candidateType === 'relay' || remote.candidateType === 'relay' ? 'TURN' : 'Direct';
        }
        if (!inbound) return { metrics, snapshot: null };
        if (finite(inbound.jitter)) metrics.jitterMs = inbound.jitter * 1000;
        const sameStream = previous && previous.id === inbound.id && inbound.timestamp > previous.timestamp;
        if (sameStream) {
            const seconds = (inbound.timestamp - previous.timestamp) / 1000;
            const delta = key => finite(inbound[key]) && finite(previous[key]) && inbound[key] >= previous[key]
                ? inbound[key] - previous[key] : null;
            const bytes = delta('bytesReceived');
            const frames = delta('framesDecoded');
            const received = delta('packetsReceived');
            const lost = finite(inbound.packetsLost) && finite(previous.packetsLost)
                ? Math.max(0, inbound.packetsLost - previous.packetsLost) : null;
            const delay = delta('jitterBufferDelay');
            const emitted = delta('jitterBufferEmittedCount');
            if (bytes !== null) metrics.mbps = bytes * 8 / seconds / 1000000;
            if (frames !== null) metrics.fps = frames / seconds;
            if (received !== null && lost !== null && received + lost > 0) metrics.loss = lost / (received + lost);
            if (delay !== null && emitted > 0) metrics.jitterDelayMs = delay * 1000 / emitted;
        }
        return { metrics, snapshot: { ...inbound } };
    }

    // Exactly one newest move can wait. Never queue moves behind reliable input.
    function createPointerSender(getChannel, now, schedule, cancel) {
        let pending = null;
        let scheduled = null;
        let sequence = 0;
        function flush() {
            scheduled = null;
            const move = pending;
            pending = null;
            const channel = getChannel();
            if (!move || now() - move.at > 80 || !channel || channel.readyState !== 'open' || channel.bufferedAmount > 4096) return;
            try { channel.send(JSON.stringify({ ...move.command, seq: ++sequence })); } catch (_) { /* Next move supersedes this one. */ }
        }
        return {
            get sequence() { return sequence; },
            send(command) {
                pending = { command, at: now() };
                if (scheduled === null) scheduled = schedule(flush);
                return true;
            },
            clear() {
                pending = null;
                if (scheduled !== null) cancel(scheduled);
                scheduled = null;
            },
            watermark() {
                this.clear();
                return ++sequence;
            },
        };
    }
    const api = {
        videoContentRect,
        remotePoint,
        touchContact,
        centeredViewportOffset,
        classifyTwoFingerMode,
        touchScrollClicks,
        touchpadPointerScale,
        summarizeStats,
        createPointerSender,
    };
    if (typeof module !== 'undefined' && module.exports) module.exports = api;
    else root.RemoteCore = api;
})(typeof window !== 'undefined' ? window : globalThis);
