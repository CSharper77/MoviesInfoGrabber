window.movieInfoPlayer = (function () {
    const instances = new Map();

    function formatTime(totalSeconds) {
        if (!isFinite(totalSeconds) || totalSeconds < 0) totalSeconds = 0;
        const s = Math.floor(totalSeconds);
        const h = Math.floor(s / 3600);
        const m = Math.floor((s % 3600) / 60);
        const sec = s % 60;
        const pad = n => String(n).padStart(2, '0');
        return h > 0 ? `${h}:${pad(m)}:${pad(sec)}` : `${pad(m)}:${pad(sec)}`;
    }

    function isEffectiveDirectPlay(state) {
        return state.isDirectPlay && state.audioTrackIndex === 0;
    }

    function buildStreamUrl(state, startSec) {
        if (isEffectiveDirectPlay(state)) {
            return `/api/media/${state.movieId}/stream`;
        }
        const rounded = Math.max(0, Math.floor(startSec));
        const qs = [];
        if (rounded > 0) qs.push(`start=${rounded}`);
        if (state.audioTrackIndex > 0) qs.push(`audioTrack=${state.audioTrackIndex}`);
        return qs.length > 0
            ? `/api/media/${state.movieId}/stream?${qs.join('&')}`
            : `/api/media/${state.movieId}/stream`;
    }

    function buildTrackUrl(state, startSec) {
        if (!state.trackUrlBase) return null;
        const sep = state.trackUrlBase.includes('?') ? '&' : '?';
        const effectiveStart = isEffectiveDirectPlay(state) ? 0 : Math.max(0, Math.floor(startSec));
        return `${state.trackUrlBase}${sep}startSec=${effectiveStart}`;
    }

    function applyCaptionVisibility(state) {
        const video = state.video;
        if (!video || !video.textTracks) return;
        const count = video.textTracks.length;
        for (let i = 0; i < count; i++) {
            video.textTracks[i].mode =
                (state.captionsEnabled && i === count - 1) ? 'showing' : 'disabled';
        }
    }

    function attachTrack(state, startSec) {
        const video = state.video;
        if (!video) return;

        // Disable & remove old tracks cleanly
        if (video.textTracks) {
            for (let i = 0; i < video.textTracks.length; i++) {
                video.textTracks[i].mode = 'disabled';
            }
        }
        video.querySelectorAll('track').forEach(t => t.remove());

        const url = buildTrackUrl(state, startSec);
        if (!url) return;

        // Cache-bust URL per seek so browser always fetches fresh shifted VTT
        const sep = url.includes('?') ? '&' : '?';
        const track = document.createElement('track');
        track.kind = 'subtitles';
        track.src = `${url}${sep}_t=${Date.now()}`;
        track.srclang = state.trackLang || 'en';
        track.label = state.trackLabel || 'Subtitle';
        track.default = state.captionsEnabled;
        video.appendChild(track);

        track.addEventListener('load', () => applyCaptionVisibility(state));
        applyCaptionVisibility(state);
        setTimeout(() => applyCaptionVisibility(state), 100);
        setTimeout(() => applyCaptionVisibility(state), 400);
    }

    function getCurrentMovieTime(state) {
        if (!state.video) return state.baseOffsetSec;
        const vt = isFinite(state.video.currentTime) ? state.video.currentTime : 0;
        return isEffectiveDirectPlay(state) ? vt : (state.baseOffsetSec + vt);
    }

    function getTotalDuration(state) {
        if (state.durationSeconds > 0) return state.durationSeconds;
        if (state.video && isFinite(state.video.duration) && state.video.duration > 0) {
            return state.video.duration;
        }
        return 0;
    }

    function updateUi(state) {
        if (!state.els) return;
        const duration = getTotalDuration(state);
        const current = state.isDragging ? state.dragTargetSec : getCurrentMovieTime(state);
        const clamped = duration > 0 ? Math.min(Math.max(0, current), duration) : Math.max(0, current);
        const pct = duration > 0 ? (clamped / duration) * 100 : 0;

        state.els.fill.style.width = `${pct}%`;
        state.els.thumb.style.left = `${pct}%`;
        state.els.timeLabel.textContent = `${formatTime(clamped)} / ${formatTime(duration)}`;

        const isPlaying = state.video && !state.video.paused && !state.video.ended;
        state.els.playBtn.innerHTML = isPlaying ? '&#10074;&#10074;' : '&#9654;';
        state.els.playBtn.title = isPlaying ? 'Pause (Space)' : 'Play (Space)';

        const isMuted = state.video && (state.video.muted || state.video.volume === 0);
        state.els.muteBtn.innerHTML = isMuted ? '&#128263;' : '&#128266;';
        state.els.ccBtn.classList.toggle('active', state.captionsEnabled && !!state.trackUrlBase);
    }

    function seekTo(state, targetSeconds, autoPlay) {
        const duration = getTotalDuration(state);
        const clamped = duration > 0
            ? Math.min(Math.max(0, targetSeconds), Math.max(0, duration - 1))
            : Math.max(0, targetSeconds);

        const video = state.video;
        if (!video) return;

        if (isEffectiveDirectPlay(state)) {
            if (!state.hasLoadedSource) {
                video.src = buildStreamUrl(state, 0);
                video.load();
                attachTrack(state, 0);
                state.hasLoadedSource = true;
            }
            const applySeek = () => {
                video.currentTime = clamped;
                if (autoPlay) video.play().catch(() => {});
                updateUi(state);
            };
            if (video.readyState >= 1) {
                applySeek();
            } else {
                video.addEventListener('loadedmetadata', applySeek, { once: true });
            }
            return;
        }

        // Transcoded stream seek: jump ffmpeg stream and VTT track together to the exact second
        state.baseOffsetSec = Math.floor(clamped);
        state.hasLoadedSource = true;
        state.els.loadingOverlay.classList.add('visible');

        video.pause();
        video.src = buildStreamUrl(state, state.baseOffsetSec);
        video.load();
        attachTrack(state, state.baseOffsetSec);

        if (autoPlay) {
            video.play().catch(() => {});
        }
        updateUi(state);
    }

    function togglePlay(state) {
        const video = state.video;
        if (!video) return;

        if (!state.hasLoadedSource) {
            seekTo(state, state.baseOffsetSec, true);
            return;
        }

        if (video.paused || video.ended) {
            video.play().catch(() => {});
        } else {
            video.pause();
        }
    }

    function calcTimeFromPointer(state, clientX) {
        const rect = state.els.timeline.getBoundingClientRect();
        if (rect.width <= 0) return 0;
        const ratio = Math.min(1, Math.max(0, (clientX - rect.left) / rect.width));
        return ratio * getTotalDuration(state);
    }

    function init(config) {
        const container = document.getElementById(config.containerId);
        const video = document.getElementById(config.videoId);
        if (!container || !video) return;

        // Clean up previous instance on same video if re-initializing
        destroy(config.videoId);

        const state = {
            container,
            video,
            movieId: config.movieId,
            durationSeconds: config.durationSeconds || 0,
            isDirectPlay: !!config.isDirectPlay,
            audioTrackIndex: config.audioTrackIndex || 0,
            trackUrlBase: config.trackUrlBase || null,
            trackLang: config.trackLang || 'en',
            trackLabel: config.trackLabel || 'Subtitle',
            baseOffsetSec: 0,
            hasLoadedSource: false,
            captionsEnabled: true,
            isDragging: false,
            dragTargetSec: 0,
            cleanupFns: [],
            els: {
                timeline: container.querySelector('.vp-timeline'),
                fill: container.querySelector('.vp-timeline-fill'),
                thumb: container.querySelector('.vp-timeline-thumb'),
                tooltip: container.querySelector('.vp-timeline-tooltip'),
                playBtn: container.querySelector('.vp-play-btn'),
                backBtn: container.querySelector('.vp-back-btn'),
                fwdBtn: container.querySelector('.vp-fwd-btn'),
                muteBtn: container.querySelector('.vp-mute-btn'),
                volSlider: container.querySelector('.vp-volume'),
                ccBtn: container.querySelector('.vp-cc-btn'),
                fsBtn: container.querySelector('.vp-fs-btn'),
                timeLabel: container.querySelector('.vp-time'),
                loadingOverlay: container.querySelector('.vp-loading')
            }
        };

        const on = (el, evt, handler) => {
            if (!el) return;
            el.addEventListener(evt, handler);
            state.cleanupFns.push(() => el.removeEventListener(evt, handler));
        };

        // Video events
        on(video, 'click', () => togglePlay(state));
        on(video, 'play', () => updateUi(state));
        on(video, 'pause', () => updateUi(state));
        on(video, 'timeupdate', () => updateUi(state));
        on(video, 'loadedmetadata', () => {
            if (state.durationSeconds <= 0 && isFinite(video.duration) && video.duration > 0) {
                state.durationSeconds = video.duration;
            }
            applyCaptionVisibility(state);
            updateUi(state);
        });
        on(video, 'playing', () => {
            state.els.loadingOverlay.classList.remove('visible');
            applyCaptionVisibility(state);
        });
        on(video, 'canplay', () => {
            state.els.loadingOverlay.classList.remove('visible');
            applyCaptionVisibility(state);
        });
        if (video.textTracks) {
            on(video.textTracks, 'addtrack', () => applyCaptionVisibility(state));
        }
        on(video, 'waiting', () => {
            if (state.hasLoadedSource && !video.paused) {
                state.els.loadingOverlay.classList.add('visible');
            }
        });
        on(video, 'error', () => state.els.loadingOverlay.classList.remove('visible'));

        // Buttons
        on(state.els.playBtn, 'click', () => togglePlay(state));
        on(state.els.backBtn, 'click', () => seekTo(state, getCurrentMovieTime(state) - 10, true));
        on(state.els.fwdBtn, 'click', () => seekTo(state, getCurrentMovieTime(state) + 10, true));
        on(state.els.muteBtn, 'click', () => {
            video.muted = !video.muted;
            if (state.els.volSlider) state.els.volSlider.value = video.muted ? '0' : String(video.volume);
            updateUi(state);
        });
        on(state.els.volSlider, 'input', (e) => {
            const val = parseFloat(e.target.value);
            video.volume = isNaN(val) ? 1 : val;
            video.muted = video.volume === 0;
            updateUi(state);
        });
        on(state.els.ccBtn, 'click', () => {
            state.captionsEnabled = !state.captionsEnabled;
            applyCaptionVisibility(state);
            updateUi(state);
        });
        on(state.els.fsBtn, 'click', () => {
            if (document.fullscreenElement) {
                document.exitFullscreen().catch(() => {});
            } else {
                container.requestFullscreen().catch(() => {});
            }
        });

        // Interactive cursor timeline scrubbing (hover tooltip + click/drag anywhere)
        const timeline = state.els.timeline;
        const updateHoverTooltip = (clientX) => {
            const rect = timeline.getBoundingClientRect();
            const relX = Math.min(rect.width, Math.max(0, clientX - rect.left));
            const hoverSec = calcTimeFromPointer(state, clientX);
            state.els.tooltip.textContent = formatTime(hoverSec);
            state.els.tooltip.style.left = `${relX}px`;
            state.els.tooltip.classList.add('visible');
        };

        on(timeline, 'pointermove', (e) => {
            updateHoverTooltip(e.clientX);
            if (state.isDragging) {
                state.dragTargetSec = calcTimeFromPointer(state, e.clientX);
                updateUi(state);
            }
        });

        on(timeline, 'pointerleave', () => {
            if (!state.isDragging) {
                state.els.tooltip.classList.remove('visible');
            }
        });

        on(timeline, 'pointerdown', (e) => {
            e.preventDefault();
            timeline.setPointerCapture(e.pointerId);
            state.isDragging = true;
            state.dragTargetSec = calcTimeFromPointer(state, e.clientX);
            updateHoverTooltip(e.clientX);
            updateUi(state);
        });

        on(timeline, 'pointerup', (e) => {
            if (!state.isDragging) return;
            state.isDragging = false;
            try { timeline.releasePointerCapture(e.pointerId); } catch {}
            const target = calcTimeFromPointer(state, e.clientX);
            state.els.tooltip.classList.remove('visible');
            seekTo(state, target, true);
        });

        on(timeline, 'pointercancel', () => {
            state.isDragging = false;
            state.els.tooltip.classList.remove('visible');
            updateUi(state);
        });

        // Keyboard shortcuts when player container is focused
        on(container, 'keydown', (e) => {
            if (e.code === 'Space') {
                e.preventDefault();
                togglePlay(state);
            } else if (e.code === 'ArrowLeft') {
                e.preventDefault();
                seekTo(state, getCurrentMovieTime(state) - 10, true);
            } else if (e.code === 'ArrowRight') {
                e.preventDefault();
                seekTo(state, getCurrentMovieTime(state) + 10, true);
            }
        });

        instances.set(config.videoId, state);
        updateUi(state);
    }

    function setAudioTrack(videoId, audioTrackIndex) {
        const state = instances.get(videoId);
        if (!state) return;

        const nextIdx = Math.max(0, parseInt(audioTrackIndex, 10) || 0);
        if (state.audioTrackIndex === nextIdx) return;

        const currentTime = getCurrentMovieTime(state);
        const wasPlaying = state.video && !state.video.paused && !state.video.ended;
        state.audioTrackIndex = nextIdx;

        if (state.hasLoadedSource) {
            // Seamlessly reload stream at the exact current timestamp with the selected audio track
            state.hasLoadedSource = false;
            seekTo(state, currentTime, wasPlaying || true);
        }
    }

    function updateTrack(videoId, trackUrlBase, lang, label) {
        const state = instances.get(videoId);
        if (!state) return;

        state.trackUrlBase = trackUrlBase || null;
        state.trackLang = lang || 'en';
        state.trackLabel = label || 'Subtitle';
        attachTrack(state, state.baseOffsetSec);
        updateUi(state);
    }

    function releaseVideo(videoId) {
        const state = instances.get(videoId);
        const video = state ? state.video : document.getElementById(videoId);
        if (!video) return;

        try {
            video.pause();
            video.querySelectorAll('source').forEach(s => s.remove());
            video.removeAttribute('src');
            video.load();
            if (state) {
                state.hasLoadedSource = false;
                state.els.loadingOverlay.classList.remove('visible');
                updateUi(state);
            }
        } catch {}
    }

    function updateMovieMetadata(videoId, durationSeconds, isDirectPlay) {
        const state = instances.get(videoId);
        if (!state) return;
        state.durationSeconds = durationSeconds || state.durationSeconds;
        state.isDirectPlay = !!isDirectPlay;
        updateUi(state);
    }

    function destroy(videoId) {
        const state = instances.get(videoId);
        if (!state) return;
        state.cleanupFns.forEach(fn => { try { fn(); } catch {} });
        releaseVideo(videoId);
        instances.delete(videoId);
    }

    return {
        init,
        setAudioTrack,
        updateTrack,
        releaseVideo,
        updateMovieMetadata,
        destroy
    };
})();
