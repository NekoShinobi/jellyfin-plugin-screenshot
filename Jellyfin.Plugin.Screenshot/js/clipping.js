/** Focus clip editor. All preview framing is CSS-only; exports retain the source DAR. */
(function () {
    'use strict';
    if (window.JellyfinClip) return;
    const TICKS = 10_000_000;
    const RENDER_TIMEOUT = 610_000; // Allow the server's ten-minute render timeout to respond.
    const MEDIA_TIMEOUT = 30_000;
    const PREVIEW_DOWNLOAD_TIMEOUT = 300_000;
    const { t, html, number } = window.ScreenshotCaptureI18n;
    let current = null;
    let generation = 0;
    let opening = false;
    const icon = name => `<span class="jfc-icon material-icons" aria-hidden="true">${name}</span>`;
    const time = seconds => {
        seconds = Math.max(0, Math.floor(seconds));
        const hours = Math.floor(seconds / 3600);
        return (hours ? `${hours}:` : '') + `${String(Math.floor(seconds / 60) % 60).padStart(hours ? 2 : 1, '0')}:${String(seconds % 60).padStart(2, '0')}`;
    };
    const short = seconds => t('clip.seconds', { seconds: number(seconds) });
    const value = (object, name) => object[name] ?? object[name[0].toLowerCase() + name.slice(1)];

    const MP4_PREVIEW = 'video/mp4; codecs="avc1.42E01E, mp4a.40.2"';
    const WEBM_PREVIEW = 'video/webm; codecs="vp8, opus"';

    function previewFormat(video) {
        if (video.canPlayType(MP4_PREVIEW)) return 'mp4';
        if (video.canPlayType(WEBM_PREVIEW)) return 'webm';
        throw new Error(t('clip.unsupportedFormat'));
    }

    function clipUrl(state, id) {
        return `${state.context.server}/Screenshot/clips/${encodeURIComponent(id)}`;
    }

    // The desktop client's native downloader cannot attach an Authorization header,
    // so only its URL carries the token. Browsers fetch with the header instead.
    function nativeDownloadUrl(state, id) {
        const url = new URL(clipUrl(state, id));
        url.searchParams.set('ApiKey', state.context.token);
        url.searchParams.set('download', 'true');
        return url.href;
    }

    /** Downloads a prepared clip with the Authorization header and returns a blob: URL. */
    async function fetchClip(state, id, signal) {
        const response = await fetch(clipUrl(state, id), { headers: state.context.authorizationHeaders, signal });
        if (!response.ok) throw new Error(t('clip.requestFailed', { status: response.status }));
        return URL.createObjectURL(await response.blob());
    }

    // Give a started or pending save time to read the blob before releasing it.
    function revokeLater(url) {
        if (url) setTimeout(() => URL.revokeObjectURL(url), 180_000);
    }

    function clearPreviewMedia(state) {
        state.previewRequest?.abort();
        state.previewRequest = null;
        state.video.removeAttribute('src'); state.video.load();
        if (state.previewUrl) URL.revokeObjectURL(state.previewUrl);
        state.previewUrl = null;
    }

    async function release(state, id) {
        if (!id) return;
        const controller = new AbortController();
        const timer = setTimeout(() => controller.abort(), 5_000);
        try {
            await fetch(`${state.context.server}/Screenshot/clips/${encodeURIComponent(id)}`, {
                method: 'DELETE', headers: state.context.authorizationHeaders, keepalive: true, signal: controller.signal
            });
        } catch (_) { /* Expiry cleanup handles disconnected clients. */ }
        finally { clearTimeout(timer); }
    }

    async function create(state, preview) {
        const context = state.context;
        const controller = new AbortController();
        state.request = controller;
        let timedOut = false;
        const timer = setTimeout(() => { timedOut = true; controller.abort(); }, RENDER_TIMEOUT);
        try {
            const response = await fetch(`${context.server}/Screenshot/clips`, {
                method: 'POST', signal: controller.signal,
                headers: { 'Content-Type': 'application/json', ...context.authorizationHeaders },
                body: JSON.stringify({
                    ItemId: context.itemId, MediaSourceId: context.mediaSourceId,
                    AnchorTicks: context.anchorTicks,
                    StartTicks: Math.round((preview ? state.windowStart : state.start) * TICKS),
                    EndTicks: Math.round((preview ? state.windowEnd : state.end) * TICKS),
                    AudioStreamIndex: context.audioStreamIndex,
                    SubtitleStreamIndex: state.$('#jfc-subtitles').checked && (!preview || state.bitmapSubtitles) ? context.subtitleStreamIndex : null,
                    Preview: preview, PreviewFormat: preview ? state.previewFormat : 'mp4'
                })
            });
            if (!response.ok) {
                const body = await response.text();
                let message = body;
                try { const data = JSON.parse(body); message = typeof data === 'string' ? data : data.detail || data.title; } catch (_) { }
                throw new Error(message || t('clip.requestFailed', { status: response.status }));
            }
            const data = await response.json();
            const result = {
                id: value(data, 'Id'), filename: value(data, 'Filename'),
                start: value(data, 'StartTicks') / TICKS, end: value(data, 'EndTicks') / TICKS
            };
            if (current !== state) { release(state, result.id); throw new DOMException('Closed', 'AbortError'); }
            return result;
        } catch (error) {
            if (timedOut) throw new Error(t('clip.renderTimeout'));
            throw error;
        } finally {
            clearTimeout(timer);
            if (state.request === controller) state.request = null;
        }
    }

    function clearPreparationTimers(state) {
        clearInterval(state.preparationTimer);
        clearTimeout(state.mediaTimer);
    }

    function status(state, message, error = false) {
        state.$('.jfc-status').textContent = message;
        state.$('.jfc-status').classList.toggle('jfc-error', error);
    }

    function update(state, seek = false) {
        const { $, anchor, windowStart, windowEnd } = state;
        const width = windowEnd - windowStart;
        const start = state.start - windowStart;
        const end = state.end - windowStart;
        const duration = state.end - state.start;
        const percent = seconds => `${width ? seconds / width * 100 : 0}%`;
        $('#jfc-start').value = Number(state.start.toFixed(3));
        $('#jfc-duration').value = Number(duration.toFixed(3));
        $('#jfc-start').min = windowStart;
        $('#jfc-start').max = windowEnd;
        $('#jfc-duration').max = windowEnd - state.start;
        $('.jfc-start-time').textContent = t('clip.startsAt', { time: time(state.start) });
        $('.jfc-end-time').textContent = t('clip.endsAt', { time: time(state.end) });
        $('.jfc-duration').textContent = t('clip.selected', { duration: short(duration) });
        $('.jfc-export-label').textContent = state.exporting ? t('clip.creating') : t('clip.create', { duration: short(duration) });
        $('.jfc-export').disabled = !state.ready || state.busy || !!state.subtitleRequest || duration <= 0;
        $('.jfc-play').disabled = !state.ready || state.busy || duration <= 0;
        $('.jfc-controls').disabled = state.busy || !state.ready;
        $('#jfc-subtitles').disabled = state.busy || !(Number.isInteger(state.context.subtitleStreamIndex) && state.context.subtitleStreamIndex >= 0);
        $('.jfc-left').style.width = percent(start);
        $('.jfc-right').style.width = percent(width - end);
        $('.jfc-selection').style.left = percent(start);
        $('.jfc-selection').style.width = percent(end - start);
        $('.jfc-anchor').style.left = percent(anchor - windowStart);
        $('.jfc-anchor-label').style.left = percent(anchor - windowStart);
        const anchorFraction = (anchor - windowStart) / width;
        $('.jfc-anchor-label').style.transform = anchorFraction < .15 ? 'none' : anchorFraction > .85 ? 'translateX(-100%)' : 'translateX(-50%)';
        $('.jfc-window-start').textContent = time(windowStart);
        $('.jfc-window-end').textContent = time(windowEnd);
        for (const [selector, position, minimum, maximum, absolute] of [
            ['.jfc-start', start, 0, end, state.start],
            ['.jfc-end', end, start, width, state.end]
        ]) {
            const el = $(selector);
            el.style.left = percent(position);
            el.setAttribute('aria-valuemin', minimum);
            el.setAttribute('aria-valuemax', maximum);
            el.setAttribute('aria-valuenow', position);
            el.setAttribute('aria-valuetext', time(absolute));
        }
        state.dialog.querySelectorAll('[data-jfc-preset]').forEach(el => {
            const [before, after] = el.dataset.jfcPreset.split(',').map(Number);
            el.setAttribute('aria-pressed', state.start === Math.max(windowStart, anchor - before) && state.end === Math.min(windowEnd, anchor + after));
        });
        state.dialog.querySelectorAll('[data-jfc-adjust]').forEach(el => {
            const [field, change] = el.dataset.jfcAdjust.split(':');
            const currentValue = field === 'start' ? state.start : duration;
            const minimum = field === 'start' ? windowStart : 0;
            const maximum = field === 'start' ? windowEnd : windowEnd - state.start;
            el.disabled = Number(change) < 0 ? currentValue <= minimum : currentValue >= maximum;
        });
        if (seek && state.ready) {
            state.video.pause();
            state.video.currentTime = Math.max(0, Math.min(state.video.duration, (seek === 'end' ? state.end : state.start) - state.preview.start));
        }
        clock(state);
    }

    function clock(state) {
        const absolute = state.preview ? state.preview.start + state.video.currentTime : state.start;
        state.$('.jfc-preview-time-value').textContent = time(absolute);
        const unavailable = !state.ready || state.busy || !Number.isFinite(absolute);
        state.$('[data-jfc-set-position="start"]').disabled = unavailable || absolute >= state.windowEnd;
        state.$('[data-jfc-set-position="end"]').disabled = unavailable || absolute <= state.windowStart;
        const scrubber = state.$('.jfc-scrubber');
        scrubber.disabled = !state.ready || state.busy;
        scrubber.setAttribute('aria-valuemin', state.windowStart);
        scrubber.setAttribute('aria-valuemax', state.windowEnd);
        scrubber.setAttribute('aria-valuenow', Math.max(state.windowStart, Math.min(state.windowEnd, absolute)));
        scrubber.setAttribute('aria-valuetext', time(absolute));
        const width = state.windowEnd - state.windowStart;
        state.$('.jfc-playhead').style.left = `${Math.max(0, Math.min(100, (absolute - state.windowStart) / width * 100))}%`;
        const paused = state.video.paused;
        // Keep the hit target intact between pointerdown and click, even during timeupdate.
        const glyph = state.$('.jfc-play .jfc-icon');
        const name = paused ? 'play_arrow' : 'pause';
        if (glyph.textContent !== name) glyph.textContent = name;
        state.$('.jfc-play').setAttribute('aria-label', t(paused ? 'clip.previewPlay' : 'clip.previewPause'));
    }

    function setSelection(state, field, input) {
        const number = Number(input);
        if (!Number.isFinite(number)) return;
        if (field === 'start') {
            // Moving the starting point keeps the duration where the window allows it.
            const duration = state.end - state.start;
            state.start = Math.max(state.windowStart, Math.min(state.windowEnd, number));
            state.end = Math.min(state.windowEnd, state.start + duration);
        } else {
            state.end = state.start + Math.max(0, Math.min(state.windowEnd - state.start, number));
        }
        update(state, field === 'duration' ? 'end' : true);
    }

    function setEndpoint(state, side, value) {
        if (side === 'start') state.start = Math.max(state.windowStart, Math.min(state.end, value));
        else state.end = Math.max(state.start, Math.min(state.windowEnd, value));
        update(state, side === 'end' ? 'end' : true);
    }

    function setEndpointHere(state, side) {
        if (!state.ready || state.busy || !state.preview) return;
        const position = Math.max(state.windowStart, Math.min(state.windowEnd, state.preview.start + state.video.currentTime));
        if (!Number.isFinite(position) || (side === 'start' ? position >= state.windowEnd : position <= state.windowStart)) return;
        state.video.pause();
        // Keep the opposite endpoint unless it would cross this one. Recover an
        // empty selection with one second; otherwise preserve its previous length.
        const duration = state.end > state.start ? state.end - state.start : 1;
        if (side === 'start') {
            state.start = position;
            if (state.end <= position) state.end = Math.min(state.windowEnd, position + duration);
        } else {
            state.end = position;
            if (state.start >= position) state.start = Math.max(state.windowStart, position - duration);
        }
        update(state);
    }

    async function thumbnails(state, preview) {
        state.thumbnailRequest?.abort();
        const request = new AbortController();
        state.thumbnailRequest = request;
        const retry = state.$('.jfc-thumbnail-retry');
        retry.hidden = true;
        const timer = setTimeout(() => request.abort(), MEDIA_TIMEOUT);
        let url;
        try {
            const response = await fetch(`${state.context.server}/Screenshot/clips/${encodeURIComponent(preview.id)}/filmstrip`, {
                headers: state.context.authorizationHeaders, signal: request.signal
            });
            if (!response.ok) throw new Error('Filmstrip unavailable');
            url = URL.createObjectURL(await response.blob());
            const sprite = new Image();
            await new Promise((resolve, reject) => {
                const abort = () => finish(new Error('Filmstrip cancelled'));
                function finish(error) {
                    sprite.onload = sprite.onerror = null;
                    request.signal.removeEventListener('abort', abort);
                    if (error) reject(error); else resolve();
                }
                sprite.onload = () => finish();
                sprite.onerror = () => finish(new Error('Filmstrip unavailable'));
                request.signal.addEventListener('abort', abort, { once: true });
                if (request.signal.aborted) abort(); else sprite.src = url;
            });
            if (current !== state || state.preview !== preview || request.signal.aborted) return;
            if (sprite.naturalWidth !== 1280 || sprite.naturalHeight !== 90) throw new Error('Invalid filmstrip');
            const canvas = document.createElement('canvas');
            canvas.width = 160; canvas.height = 90;
            const context = canvas.getContext('2d');
            const frames = document.createDocumentFragment();
            for (let index = 0; index < 8; index++) {
                context.drawImage(sprite, index * 160, 0, 160, 90, 0, 0, 160, 90);
                const frame = new Image();
                frame.alt = ''; frame.draggable = false; frame.src = canvas.toDataURL('image/jpeg', .8); frames.append(frame);
            }
            // Commit together: a slow or failed request cannot leave a partial reel.
            state.$('.jfc-frames').replaceChildren(frames);
        } catch (_) {
            if (current === state && state.preview === preview && state.thumbnailRequest === request) retry.hidden = false;
        } finally {
            clearTimeout(timer);
            if (url) URL.revokeObjectURL(url);
            if (state.thumbnailRequest === request) state.thumbnailRequest = null;
        }
    }

    function clearSubtitles(state) {
        state.subtitleRequest?.abort();
        state.subtitleRequest = null;
        if (state.subtitleTrack) {
            state.subtitleTrack.track.mode = 'disabled';
            state.subtitleTrack.remove();
            state.subtitleTrack = null;
        }
        if (state.subtitleUrl) URL.revokeObjectURL(state.subtitleUrl);
        state.subtitleUrl = null;
    }

    async function toggleSubtitles(state) {
        if (!state.ready || state.busy || !state.preview) return;
        if (state.bitmapSubtitles) { prepare(state); return; }
        const checkbox = state.$('#jfc-subtitles');
        if (!checkbox.checked) {
            if (state.subtitleRequest) clearSubtitles(state);
            else if (state.subtitleTrack) state.subtitleTrack.track.mode = 'disabled';
            status(state, ''); update(state);
            return;
        }
        if (state.subtitleTrack) { state.subtitleTrack.track.mode = 'showing'; return; }
        const preview = state.preview;
        const request = new AbortController();
        state.subtitleRequest = request;
        const timer = setTimeout(() => request.abort(), RENDER_TIMEOUT);
        status(state, t('clip.loadingSubtitles')); update(state);
        try {
            const response = await fetch(`${state.context.server}/Screenshot/clips/${encodeURIComponent(preview.id)}/subtitles/${state.context.subtitleStreamIndex}`, {
                headers: state.context.authorizationHeaders, signal: request.signal
            });
            if (current !== state || state.preview !== preview || request.signal.aborted) return;
            if (response.status === 422) {
                // Image subtitles cannot use browser text tracks. Preserve burn-in support.
                state.bitmapSubtitles = true;
                prepare(state);
                return;
            }
            if (!response.ok) throw new Error(t('clip.subtitlesFailed'));
            const blob = await response.blob();
            if (current !== state || state.preview !== preview || request.signal.aborted) return;
            const track = document.createElement('track');
            track.kind = 'subtitles'; track.label = t('clip.subtitleTrack');
            state.subtitleUrl = URL.createObjectURL(new Blob([blob], { type: 'text/vtt' }));
            state.subtitleTrack = track;
            await new Promise((resolve, reject) => {
                const abort = () => finish(new Error(t('clip.subtitlesCancelled')));
                const loadTimer = setTimeout(abort, MEDIA_TIMEOUT);
                function finish(error) {
                    clearTimeout(loadTimer);
                    track.onload = track.onerror = null;
                    request.signal.removeEventListener('abort', abort);
                    if (error) reject(error); else resolve();
                }
                track.onload = () => finish();
                track.onerror = () => finish(new Error(t('clip.subtitlesUnreadable')));
                request.signal.addEventListener('abort', abort, { once: true });
                track.src = state.subtitleUrl;
                state.video.append(track);
                track.track.mode = 'hidden';
            });
            if (current !== state || state.preview !== preview || request.signal.aborted) return;
            // Native parsing retains cue markup/settings. Clamp crossing cues, discard
            // cues outside the frozen window, and shift source time to preview time.
            for (const cue of Array.from(track.track.cues || [])) {
                const start = Math.max(preview.start, cue.startTime);
                const end = Math.min(preview.end, cue.endTime);
                if (end <= start) track.track.removeCue(cue);
                else { cue.startTime = start - preview.start; cue.endTime = end - preview.start; }
            }
            track.track.mode = checkbox.checked ? 'showing' : 'disabled';
            status(state, '');
        } catch (error) {
            if (current !== state || state.preview !== preview || state.subtitleRequest !== request) return;
            clearSubtitles(state);
            checkbox.checked = false;
            status(state, error.name === 'AbortError' ? t('clip.subtitlesTimeout') : error.message, true);
        } finally {
            clearTimeout(timer);
            if (state.subtitleRequest === request) state.subtitleRequest = null;
            if (current === state) update(state);
        }
    }

    async function prepare(state) {
        clearSubtitles(state);
        state.request?.abort();
        state.thumbnailRequest?.abort();
        state.$('.jfc-frames').replaceChildren();
        state.$('.jfc-thumbnail-retry').hidden = true;
        clearPreparationTimers(state);
        state.video.pause();
        state.ready = false; state.busy = true;
        clearPreviewMedia(state);
        const previous = state.preview;
        state.preview = null;
        state.$('.jfc-loading').hidden = false;
        state.$('.jfc-spinner').hidden = false;
        state.$('.jfc-loading-label').textContent = t('clip.preparingPreview');
        state.$('.jfc-retry').hidden = true;
        const started = Date.now();
        state.preparationTimer = setInterval(() => {
            if (current !== state) return;
            const seconds = Math.floor((Date.now() - started) / 1000);
            state.$('.jfc-loading-label').textContent = t('clip.preparingPreviewElapsed', { seconds });
            if (seconds >= 15) status(state, t('clip.stillRendering'));
        }, 1000);
        status(state, t('clip.rendering'));
        update(state);
        if (previous) await release(state, previous.id);
        if (current !== state) return;
        try {
            state.previewFormat = state.previewFormat || previewFormat(state.video);
            const preview = await create(state, true);
            state.preview = preview;
            if (Math.abs(preview.start - state.windowStart) > .001 || Math.abs(preview.end - state.windowEnd) > .001) {
                throw new Error(t('clip.previewMismatch'));
            }
            clearInterval(state.preparationTimer);
            state.$('.jfc-loading-label').textContent = t('clip.loadingPreview');
            status(state, t('clip.previewPrepared'));
            const timedOut = () => {
                if (current !== state || state.preview !== preview || state.ready) return;
                failedPreview(state, t('clip.previewLoadTimeout'));
                clearPreviewMedia(state);
            };
            // The whole preview is downloaded before playback starts, so allow slow
            // connections longer for the transfer than for decoding the result.
            state.mediaTimer = setTimeout(timedOut, PREVIEW_DOWNLOAD_TIMEOUT);
            const request = new AbortController();
            state.previewRequest = request;
            let previewUrl;
            try {
                previewUrl = await fetchClip(state, preview.id, request.signal);
            } catch (error) {
                if (error.name === 'AbortError') throw error;
                throw new Error(t('clip.previewDownloadFailed'));
            }
            if (current !== state || state.preview !== preview || request.signal.aborted) {
                URL.revokeObjectURL(previewUrl);
                return;
            }
            state.previewRequest = null;
            clearTimeout(state.mediaTimer);
            state.mediaTimer = setTimeout(timedOut, MEDIA_TIMEOUT);
            state.previewUrl = previewUrl;
            state.video.src = previewUrl;
            state.video.load();
        } catch (error) {
            if (current !== state || error.name === 'AbortError') return;
            failedPreview(state, error.message);
        }
    }

    function failedPreview(state, message) {
        clearPreparationTimers(state);
        state.busy = false; state.ready = false;
        state.$('.jfc-loading').hidden = false;
        state.$('.jfc-spinner').hidden = true;
        state.$('.jfc-loading-label').textContent = t('clip.previewUnavailable');
        state.$('.jfc-retry').hidden = false;
        status(state, message, true);
        update(state);
    }

    async function exportClip(state) {
        if (state.busy || state.subtitleRequest || !state.ready || state.end <= state.start) return;
        state.video.pause(); state.busy = true; state.exporting = true;
        status(state, t('clip.exporting'));
        update(state);
        try {
            if (state.download) await release(state, state.download.id);
            state.download = null;
            if (current !== state) return;
            const result = await create(state, false);
            state.download = result;
            const link = document.createElement('a');
            link.textContent = t('clip.downloadAgain'); link.className = 'jfc-download';
            if (window.jmpNative?.startDownload) {
                const url = nativeDownloadUrl(state, result.id);
                link.href = '#';
                link.addEventListener('click', event => { event.preventDefault(); window.jmpNative.startDownload(url); });
                status(state, `${t('clip.ready')} `);
                state.$('.jfc-status').append(link);
                window.jmpNative.startDownload(url);
            } else {
                const request = new AbortController();
                state.request = request;
                let url;
                try { url = await fetchClip(state, result.id, request.signal); }
                finally { if (state.request === request) state.request = null; }
                if (current !== state) { URL.revokeObjectURL(url); return; }
                revokeLater(state.downloadUrl);
                state.downloadUrl = url;
                link.href = url; link.download = result.filename;
                status(state, `${t('clip.ready')} `);
                state.$('.jfc-status').append(link);
                link.click();
            }
        } catch (error) {
            if (current === state && error.name !== 'AbortError') status(state, error.message || t('clip.exportFailed'), true);
        } finally {
            state.busy = false; state.exporting = false;
            if (current === state) update(state);
        }
    }

    function close() {
        generation++;
        opening = false;
        const state = current;
        current = null;
        if (!state) return;
        clearPreparationTimers(state);
        clearSubtitles(state);
        state.request?.abort();
        state.video.pause(); clearPreviewMedia(state);
        revokeLater(state.downloadUrl);
        state.thumbnailRequest?.abort();
        if (state.preview) release(state, state.preview.id);
        // Downloads are kept for 30 minutes so closing cannot race a native save dialog.
        state.dialog.close(); state.dialog.remove();
        document.body.classList.remove('jfc-open');
        if (state.focus?.isConnected) state.focus.focus({ preventScroll: true });
    }

    async function open() {
        if (current) { current.$('.jfc-close').focus(); return; }
        if (opening) return;
        opening = true;
        const ticket = ++generation;
        try {
            const context = await window.ScreenshotCaptureTools.getClipContext();
            if (ticket !== generation) return;
            let styles = document.getElementById('jfclip-styles');
            if (!styles) { styles = document.createElement('link'); styles.id = 'jfclip-styles'; styles.rel = 'stylesheet'; document.head.append(styles); }
            styles.href = `${context.server}/Screenshot/clipping.css`;
            const dialog = document.createElement('dialog');
            dialog.id = 'jfclip-editor'; dialog.setAttribute('aria-labelledby', 'jfc-title');
            dialog.innerHTML = `
                <header class="jfc-header"><div><div class="jfc-name"></div><h1 id="jfc-title">${html('clip.title')}</h1></div><button class="jfc-close" aria-label="${html('clip.closeEditor')}">${icon('close')}</button></header>
                <div class="jfc-body"><div class="jfc-preview">
                    <video data-clip-preview playsinline preload="auto"></video>
                    <button class="jfc-play" aria-label="${html('clip.previewPlay')}" disabled>${icon('play_arrow')}</button>
                    <button class="jfc-mute" aria-label="${html('clip.mute')}">${icon('volume_up')}</button><span class="jfc-preview-time"><span class="jfc-preview-time-label">${html('clip.position')}</span><span class="jfc-preview-time-value"></span></span>
                    <div class="jfc-loading"><span class="jfc-spinner" aria-hidden="true"></span><span class="jfc-loading-label">${html('clip.preparingPreview')}</span><button class="jfc-retry" hidden>${html('clip.retryPreview')}</button></div>
                </div><div class="jfc-heading"><span>${html('clip.windowHint', { moment: '<strong class="jfc-moment"></strong>' })}</span><span class="jfc-duration"></span></div>
                <fieldset class="jfc-controls" disabled aria-label="${html('clip.selectionLabel')}"><div class="jfc-timeline-section">
                    <div class="jfc-scale"><span class="jfc-window-start"></span><span class="jfc-window-end"></span><span class="jfc-anchor-label">${html('clip.yourMoment')}</span></div>
                    <div class="jfc-timeline"><div class="jfc-frames" aria-hidden="true"></div><div class="jfc-left"></div><div class="jfc-right"></div><div class="jfc-selection"></div><div class="jfc-anchor"></div><button class="jfc-scrubber" role="slider" aria-label="${html('clip.previewPosition')}" aria-orientation="horizontal"></button><div class="jfc-playhead"></div>
                        <button class="jfc-handle jfc-start" role="slider" aria-label="${html('clip.handleStart')}"></button><button class="jfc-handle jfc-end" role="slider" aria-label="${html('clip.handleEnd')}"></button></div>
                    <p class="jfc-hint">${html('clip.trimHint')} <button class="jfc-thumbnail-retry" hidden>${html('clip.retryThumbnails')}</button></p></div>
                    <div class="jfc-position-actions"><button data-jfc-set-position="start" title="${html('clip.setStartTitle')}">${icon('first_page')}<span>${html('clip.setStart')}</span></button><button data-jfc-set-position="end" title="${html('clip.setEndTitle')}">${icon('last_page')}<span>${html('clip.setEnd')}</span></button></div>
                    <div class="jfc-fields">
                        <div class="jfc-field"><label for="jfc-start">${html('clip.startingPoint')}</label><div class="jfc-input-row"><button data-jfc-adjust="start:-5" aria-label="${html('clip.startEarlier')}">−</button><input id="jfc-start" type="number" min="0" max="60" step="0.1"><span class="jfc-unit">${html('clip.secondsUnit')}</span><button data-jfc-adjust="start:5" aria-label="${html('clip.startLater')}">+</button></div><span class="jfc-boundary jfc-start-time"></span></div>
                        <div class="jfc-field"><label for="jfc-duration">${html('clip.duration')}</label><div class="jfc-input-row"><button data-jfc-adjust="duration:-5" aria-label="${html('clip.shorten')}">−</button><input id="jfc-duration" type="number" min="0" max="60" step="0.1"><span class="jfc-unit">${html('clip.secondsUnit')}</span><button data-jfc-adjust="duration:5" aria-label="${html('clip.extend')}">+</button></div><span class="jfc-boundary jfc-end-time"></span></div>
                    </div><div class="jfc-presets"><button data-jfc-preset="30,0">${html('clip.presetLast30')}</button><button data-jfc-preset="15,15">${html('clip.presetAround15')}</button><button data-jfc-preset="30,30">${html('clip.presetAround30')}</button><button data-jfc-preset="60,60">${html('clip.presetFull')}</button></div>
                </fieldset></div>
                <footer class="jfc-footer"><label class="jfc-subs"><input id="jfc-subtitles" type="checkbox">${html('clip.includeSubtitles')}</label><div class="jfc-actions"><span class="jfc-format">MP4</span><button class="jfc-cancel">${html('common.cancel')}</button><button class="jfc-export" disabled>${icon('content_cut')}<span class="jfc-export-label"></span></button></div></footer><p class="jfc-status" role="status" aria-live="polite"></p>`;
            const maxBefore = Math.min(60, context.anchorTicks / TICKS);
            const maxAfter = Math.min(60, (context.runtimeTicks - context.anchorTicks) / TICKS);
            const anchor = context.anchorTicks / TICKS;
            const state = { dialog, context, anchor, windowStart: anchor - maxBefore, windowEnd: anchor + maxAfter,
                start: anchor - Math.min(30, maxBefore), end: anchor + Math.min(15, maxAfter), ready: false, busy: true,
                preview: null, download: null, request: null, focus: document.activeElement,
                $: selector => dialog.querySelector(selector), video: dialog.querySelector('video') };
            current = state;
            state.$('.jfc-name').textContent = context.name;
            state.$('.jfc-moment').textContent = time(state.anchor);
            state.$('.jfc-close').onclick = close; state.$('.jfc-cancel').onclick = close;
            dialog.addEventListener('cancel', event => { event.preventDefault(); close(); });
            dialog.addEventListener('click', event => { if (event.target === dialog) { const b = dialog.getBoundingClientRect(); if (event.clientX < b.left || event.clientX > b.right || event.clientY < b.top || event.clientY > b.bottom) close(); } });
            // Keep editor input out of the underlying player's global controls.
            for (const type of ['click', 'dblclick', 'mousedown', 'mouseup', 'pointerdown', 'pointerup', 'keydown', 'keyup']) {
                dialog.addEventListener(type, event => event.stopPropagation());
            }
            state.$('.jfc-retry').onclick = () => prepare(state);
            state.$('.jfc-thumbnail-retry').onclick = () => { if (state.preview) thumbnails(state, state.preview); };
            state.$('#jfc-subtitles').onchange = () => toggleSubtitles(state);
            state.$('.jfc-export').onclick = () => exportClip(state);
            state.$('.jfc-play').onclick = async () => {
                if (!state.ready || state.busy) return;
                if (!state.video.paused) state.video.pause();
                else {
                    const start = state.start - state.preview.start;
                    const end = state.end - state.preview.start;
                    if (state.video.currentTime < start || state.video.currentTime >= end - .04) state.video.currentTime = Math.max(0, start);
                    try { await state.video.play(); } catch (error) { if (current === state && error.name !== 'AbortError') status(state, t('clip.previewPlayFailed'), true); }
                }
            };
            state.$('.jfc-mute').onclick = () => { state.video.muted = !state.video.muted; state.$('.jfc-mute').innerHTML = icon(state.video.muted ? 'volume_off' : 'volume_up'); state.$('.jfc-mute').setAttribute('aria-label', t(state.video.muted ? 'clip.unmute' : 'clip.mute')); };
            state.video.addEventListener('loadedmetadata', () => {
                if (current !== state || !state.preview) return;
                clearPreparationTimers(state);
                state.busy = false; state.ready = true; state.$('.jfc-loading').hidden = true;
                status(state, state.bitmapSubtitles && state.$('#jfc-subtitles').checked ? t('clip.bitmapSubtitles') : '');
                update(state, true); thumbnails(state, state.preview);
                if (!state.bitmapSubtitles && state.$('#jfc-subtitles').checked) toggleSubtitles(state);
            });
            state.video.addEventListener('error', () => {
                if (current !== state || !state.preview) return;
                const code = state.video.error?.code;
                if ((code === 3 || code === 4) && state.previewFormat === 'mp4' && state.video.canPlayType(WEBM_PREVIEW)) {
                    // Some embedded browsers advertise MP4 support but cannot decode it.
                    // Retry once using open codecs; exports remain H.264/AAC MP4.
                    state.previewFormat = 'webm';
                    prepare(state);
                    return;
                }
                const message = code === 3 || code === 4
                    ? t('clip.previewDecodeFailed', { format: state.previewFormat.toUpperCase() })
                    : t('clip.previewDownloadFailed');
                failedPreview(state, message);
            });
            for (const event of ['play', 'pause', 'seeked', 'timeupdate']) state.video.addEventListener(event, () => {
                if (state.preview && !state.video.paused && state.video.currentTime >= state.end - state.preview.start) state.video.pause();
                clock(state);
            });
            for (const side of ['start', 'duration']) state.$(`#jfc-${side}`).oninput = event => setSelection(state, side, event.target.value);
            dialog.querySelectorAll('[data-jfc-adjust]').forEach(el => el.onclick = () => { const [side, change] = el.dataset.jfcAdjust.split(':'); setSelection(state, side, (side === 'duration' ? state.end - state.start : state.start) + Number(change)); });
            dialog.querySelectorAll('[data-jfc-preset]').forEach(el => el.onclick = () => { const [before, after] = el.dataset.jfcPreset.split(',').map(Number); state.start = Math.max(state.windowStart, state.anchor - before); state.end = Math.min(state.windowEnd, state.anchor + after); update(state, true); });
            dialog.querySelectorAll('[data-jfc-set-position]').forEach(button => { button.onclick = () => setEndpointHere(state, button.dataset.jfcSetPosition); });
            for (const [selector, side] of [['.jfc-start', 'start'], ['.jfc-end', 'end']]) {
                const handle = state.$(selector); let dragging = false;
                const move = event => { const box = state.$('.jfc-timeline').getBoundingClientRect(); const position = state.windowStart + (event.clientX - box.left) / box.width * (state.windowEnd - state.windowStart); setEndpoint(state, side, position); };
                handle.onpointerdown = event => { if (!state.ready || state.busy || event.button !== 0) return; event.preventDefault(); event.stopPropagation(); handle.focus(); handle.setPointerCapture(event.pointerId); dragging = true; move(event); };
                handle.onpointermove = event => { if (dragging) move(event); };
                handle.onpointerup = handle.onpointercancel = event => { dragging = false; if (handle.hasPointerCapture(event.pointerId)) handle.releasePointerCapture(event.pointerId); };
                handle.onlostpointercapture = () => { dragging = false; };
                handle.addEventListener('wheel', event => {
                    const delta = event.deltaY || event.deltaX;
                    if (!state.ready || state.busy || event.ctrlKey || !delta) return;
                    event.preventDefault(); event.stopPropagation();
                    setEndpoint(state, side, state[side] - Math.sign(delta) * (event.shiftKey ? 5 : 1));
                }, { passive: false });
                handle.onkeydown = event => {
                    const step = event.shiftKey ? 5 : 1;
                    let target = state[side];
                    if (event.key === 'ArrowLeft') target -= step;
                    else if (event.key === 'ArrowRight') target += step;
                    else if (event.key === 'Home') target = state.windowStart;
                    else if (event.key === 'End') target = state.windowEnd;
                    else return;
                    event.preventDefault(); setEndpoint(state, side, target);
                };
            }
            const scrubber = state.$('.jfc-scrubber');
            let scrubPointer = null;
            const seekPreview = absolute => {
                if (!state.ready || state.busy || !state.preview) return;
                const position = Math.max(state.windowStart, Math.min(state.windowEnd, absolute));
                state.video.pause();
                state.video.currentTime = Math.max(0, Math.min(state.video.duration, position - state.preview.start));
                clock(state);
            };
            const scrub = event => {
                const box = state.$('.jfc-timeline').getBoundingClientRect();
                if (box.width > 0) seekPreview(state.windowStart + (event.clientX - box.left) / box.width * (state.windowEnd - state.windowStart));
            };
            scrubber.onpointerdown = event => {
                if (!state.ready || state.busy || event.button !== 0 || !event.isPrimary || scrubPointer !== null) return;
                event.preventDefault(); event.stopPropagation();
                scrubber.focus({ preventScroll: true });
                scrubber.setPointerCapture(event.pointerId);
                scrubPointer = event.pointerId;
                scrubber.classList.add('jfc-scrubbing');
                scrub(event);
            };
            scrubber.onpointermove = event => { if (event.pointerId === scrubPointer) scrub(event); };
            const finishScrub = event => {
                if (event.pointerId !== scrubPointer) return;
                scrubPointer = null;
                scrubber.classList.remove('jfc-scrubbing');
                if (scrubber.hasPointerCapture(event.pointerId)) scrubber.releasePointerCapture(event.pointerId);
            };
            scrubber.onpointerup = event => { if (event.pointerId === scrubPointer) scrub(event); finishScrub(event); };
            scrubber.onpointercancel = scrubber.onlostpointercapture = finishScrub;
            scrubber.onkeydown = event => {
                let position = state.preview ? state.preview.start + state.video.currentTime : state.start;
                if (event.key === 'ArrowLeft') position -= event.shiftKey ? 5 : 1;
                else if (event.key === 'ArrowRight') position += event.shiftKey ? 5 : 1;
                else if (event.key === 'Home') position = state.windowStart;
                else if (event.key === 'End') position = state.windowEnd;
                else return;
                event.preventDefault(); seekPreview(position);
            };
            (document.fullscreenElement || document.body).append(dialog);
            document.body.classList.add('jfc-open');
            dialog.showModal(); state.$('.jfc-close').focus();
            update(state); prepare(state);
        } catch (error) {
            if (ticket === generation) { close(); window.ScreenshotCaptureTools.showToast(error.message || t('clip.openFailed')); }
        } finally { if (ticket === generation) opening = false; }
    }
    window.JellyfinClip = { open, close };
    window.addEventListener('pagehide', close);
})();
