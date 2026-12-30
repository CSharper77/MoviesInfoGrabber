window.sceneCutterStudio = (function () {
    let state = null;
    const loadedCustomFonts = new Set();

    function formatTimecode(totalSeconds) {
        if (!isFinite(totalSeconds) || totalSeconds < 0) totalSeconds = 0;
        const ms = Math.floor((totalSeconds % 1) * 1000);
        const s = Math.floor(totalSeconds);
        const h = Math.floor(s / 3600);
        const m = Math.floor((s % 3600) / 60);
        const sec = s % 60;
        const pad2 = n => String(n).padStart(2, '0');
        const pad3 = n => String(n).padStart(3, '0');
        return `${pad2(h)}:${pad2(m)}:${pad2(sec)}.${pad3(ms)}`;
    }

    function formatShortTime(totalSeconds) {
        if (!isFinite(totalSeconds) || totalSeconds < 0) totalSeconds = 0;
        const s = Math.floor(totalSeconds);
        const h = Math.floor(s / 3600);
        const m = Math.floor((s % 3600) / 60);
        const sec = s % 60;
        const pad2 = n => String(n).padStart(2, '0');
        return h > 0 ? `${h}:${pad2(m)}:${pad2(sec)}` : `${pad2(m)}:${pad2(sec)}`;
    }

    function containsArabic(text) {
        if (!text) return false;
        return /[\u0600-\u06FF\u0750-\u077F\u08A0-\u08FF\uFB50-\uFDFF\uFE70-\uFEFF]/.test(text);
    }

    function hexToRgba(hex, opacityPercent) {
        let clean = (hex || '#000000').replace('#', '').trim();
        if (clean.length === 3) clean = clean[0] + clean[0] + clean[1] + clean[1] + clean[2] + clean[2];
        const r = parseInt(clean.substring(0, 2), 16) || 0;
        const g = parseInt(clean.substring(2, 4), 16) || 0;
        const b = parseInt(clean.substring(4, 6), 16) || 0;
        const a = Math.max(0, Math.min(1, (opacityPercent ?? 75) / 100));
        return `rgba(${r}, ${g}, ${b}, ${a.toFixed(2)})`;
    }

    function isEffectiveDirectPlay(s) {
        return s.isDirectPlay && s.audioTrackIndex === 0;
    }

    function buildStreamUrl(s, startSec) {
        if (isEffectiveDirectPlay(s)) {
            return `/api/media/${s.movieId}/stream?_v=${Date.now()}`;
        }
        const rounded = Math.max(0, Math.floor(startSec));
        const qs = [];
        if (rounded > 0) qs.push(`start=${rounded}`);
        qs.push(`audioTrack=${Math.max(0, s.audioTrackIndex || 0)}`);
        qs.push(`_v=${Date.now()}`);
        return `/api/media/${s.movieId}/stream?${qs.join('&')}`;
    }

    function getCurrentMovieTime(s) {
        if (!s || !s.video) return 0;
        if (!s.hasLoadedSource) return s.playheadSec;
        const vt = isFinite(s.video.currentTime) ? s.video.currentTime : 0;
        return isEffectiveDirectPlay(s) ? vt : (s.baseOffsetSec + vt);
    }

    function getDuration(s) {
        if (!s) return 0;
        if (s.durationSeconds > 0) return s.durationSeconds;
        if (s.video && isFinite(s.video.duration) && s.video.duration > 0) return s.video.duration;
        return 0;
    }

    function getVisibleWindow(s) {
        const dur = Math.max(1, getDuration(s));
        const zoom = Math.max(1, s.zoom || 1);
        const span = dur / zoom;
        const maxStart = Math.max(0, dur - span);
        const winStart = Math.max(0, Math.min(s.viewStartSec || 0, maxStart));
        return { start: winStart, end: winStart + span, span, duration: dur };
    }

    function timeToPercent(s, sec) {
        const w = getVisibleWindow(s);
        return ((sec - w.start) / w.span) * 100;
    }

    function clientXToTime(s, clientX) {
        const track = s.els.timelineSurface;
        if (!track) return 0;
        const rect = track.getBoundingClientRect();
        if (rect.width <= 0) return 0;
        const ratio = Math.max(0, Math.min(1, (clientX - rect.left) / rect.width));
        const w = getVisibleWindow(s);
        return Math.max(0, Math.min(w.duration, w.start + ratio * w.span));
    }

    function ensureVisible(s, sec) {
        const w = getVisibleWindow(s);
        if (s.zoom <= 1.01) {
            s.viewStartSec = 0;
            return;
        }
        if (sec < w.start || sec > w.end) {
            const targetStart = Math.max(0, Math.min(w.duration - w.span, sec - w.span * 0.5));
            s.viewStartSec = targetStart;
        }
    }

    function showToast(text) {
        if (!state || !state.els.toast || !text) return;
        const el = state.els.toast;
        el.textContent = text;
        el.classList.add('visible');
        if (state.toastTimer) clearTimeout(state.toastTimer);
        state.toastTimer = setTimeout(() => {
            if (state && state.els.toast) state.els.toast.classList.remove('visible');
        }, 1800);
    }

    function registerCustomFonts(fonts) {
        if (!Array.isArray(fonts)) return;
        fonts.forEach(f => {
            if (!f.isCustomUploaded || !f.fileName || loadedCustomFonts.has(f.name)) return;
            loadedCustomFonts.add(f.name);
            const url = `/api/cutter/fonts/${encodeURIComponent(f.fileName)}`;
            const styleEl = document.createElement('style');
            styleEl.textContent = `@font-face { font-family: '${f.name.replace(/'/g, "\\'")}'; src: url('${url}'); font-display: swap; }`;
            document.head.appendChild(styleEl);
        });
    }

    function computeVideoContentRect(video) {
        const box = video.getBoundingClientRect();
        const vw = video.videoWidth || 1920;
        const vh = video.videoHeight || 1080;
        if (box.width <= 0 || box.height <= 0) {
            return { left: 0, top: 0, width: box.width, height: box.height };
        }
        const videoRatio = vw / vh;
        const boxRatio = box.width / box.height;
        let renderW, renderH, offsetX, offsetY;
        if (videoRatio > boxRatio) {
            renderW = box.width;
            renderH = box.width / videoRatio;
            offsetX = 0;
            offsetY = (box.height - renderH) / 2;
        } else {
            renderH = box.height;
            renderW = box.height * videoRatio;
            offsetX = (box.width - renderW) / 2;
            offsetY = 0;
        }
        return { left: offsetX, top: offsetY, width: renderW, height: renderH };
    }

    function isArabicFont(fontName) {
        if (!fontName) return false;
        const lower = fontName.toLowerCase();
        return ['cairo', 'amiri', 'tajawal', 'almarai', 'noto sans arabic', 'readex pro', 'tahoma'].some(f => lower.includes(f));
    }

    function findNearestCue(cues, targetSec, inSec, outSec) {
        if (!cues || cues.length === 0) return null;
        // Prefer nearest cue to current playhead
        let best = null;
        let bestDist = Infinity;
        for (let i = 0; i < cues.length; i++) {
            const c = cues[i];
            const mid = (c.startSeconds + c.endSeconds) * 0.5;
            const dist = Math.abs(mid - targetSec);
            if (dist < bestDist) {
                bestDist = dist;
                best = c;
            }
        }
        // If current playhead is far from any cue, prefer first cue inside cut range
        if (bestDist > 20) {
            const inRange = cues.find(c => c.endSeconds >= inSec && c.startSeconds <= outSec);
            if (inRange) return inRange;
        }
        return best;
    }

    function getActiveSubtitleText(s, movieSec) {
        if (!s) return { text: '', isPreviewFallback: false };
        const mode = s.samplePreviewMode || 'auto';
        if (mode === 'en') {
            return { text: 'Every great scene deserves crystal-clear burned-in subtitles.', isPreviewFallback: false };
        }
        if (mode === 'ar') {
            return { text: 'مشهد سينمائي رائع بترجمة عربية احترافية مدمجة بالكامل', isPreviewFallback: false };
        }
        if (mode === 'both') {
            return { text: 'This is how your scene subtitles will look\nهكذا ستظهر الترجمة المدمجة على المشهد', isPreviewFallback: false };
        }

        // Real Subtitle mode: if subtitle track is turned OFF ("No Subtitle"), hide overlay completely
        if (!s.subtitleEnabled) {
            return { text: '', isPreviewFallback: false };
        }

        const cues = s.cues || [];
        const adjTime = movieSec - ((s.subtitleOffsetMs || 0) / 1000.0);

        if (cues.length > 0) {
            let lo = 0, hi = cues.length - 1;
            while (lo <= hi) {
                const mid = (lo + hi) >> 1;
                const c = cues[mid];
                if (adjTime < c.startSeconds) {
                    hi = mid - 1;
                } else if (adjTime > c.endSeconds) {
                    lo = mid + 1;
                } else {
                    return { text: c.text, isPreviewFallback: false };
                }
            }
        }

        // While paused on silence (or right after switching tracks/styles), show nearest real cue from selected track if enabled
        const isPlaying = s.video && !s.video.paused && !s.video.ended;
        if (!isPlaying && s.showSampleOnSilence) {
            if (cues.length > 0) {
                const nearest = findNearestCue(cues, adjTime, s.inSec, s.outSec);
                if (nearest) {
                    return { text: nearest.text, isPreviewFallback: true };
                }
            }
            const isAr = (s.subtitleLang || '').toLowerCase() === 'ar' ||
                         (s.style && (s.style.directionMode === 2 || isArabicFont(s.style.fontFamily)));
            return {
                text: isAr
                    ? 'معاينة نمط الترجمة المباشرة — اضبط الخط والحجم والخلفية'
                    : 'Live Subtitle Style Preview — Adjust font, size & backdrop',
                isPreviewFallback: true
            };
        }

        return { text: '', isPreviewFallback: false };
    }

    function applyLiveFadePreview(s, movieSec) {
        if (!s || !s.video) return;
        const fade = s.fadeDurationSeconds || 0;
        const isPlaying = !s.video.paused && !s.video.ended;
        if (!isPlaying || fade <= 0.05 || s.outSec - s.inSec <= fade * 2) {
            s.video.style.opacity = '1';
            if (s.els.subOverlay) s.els.subOverlay.style.opacity = '1';
            return;
        }
        let op = 1;
        if (movieSec >= s.inSec && movieSec < s.inSec + fade) {
            op = Math.max(0.05, (movieSec - s.inSec) / fade);
        } else if (movieSec <= s.outSec && movieSec > s.outSec - fade) {
            op = Math.max(0.05, (s.outSec - movieSec) / fade);
        }
        const opStr = op.toFixed(3);
        s.video.style.opacity = opStr;
        if (s.els.subOverlay) s.els.subOverlay.style.opacity = opStr;
    }

    function renderSubtitleOverlay(s, movieSec) {
        if (!s || !s.els.subOverlay || !s.els.subText || !s.video) return;

        const overlay = s.els.subOverlay;
        const barEl = s.els.subBar;
        const textEl = s.els.subText;
        const safeBox = s.els.safeGuides;
        const aspectMask = s.els.aspectMask;

        applyLiveFadePreview(s, movieSec);

        const rect = computeVideoContentRect(s.video);
        overlay.style.left = `${rect.left}px`;
        overlay.style.top = `${rect.top}px`;
        overlay.style.width = `${rect.width}px`;
        overlay.style.height = `${rect.height}px`;

        if (safeBox) {
            safeBox.style.left = `${rect.left}px`;
            safeBox.style.top = `${rect.top}px`;
            safeBox.style.width = `${rect.width}px`;
            safeBox.style.height = `${rect.height}px`;
            safeBox.classList.toggle('visible', !!s.showSafeGuides);
        }

        // Aspect Ratio visual framing curtain (controlled via .visible class so Blazor never resets it)
        if (aspectMask) {
            const ar = s.aspectRatio || 0;
            if (ar === 0 || rect.width <= 0 || rect.height <= 0) {
                aspectMask.classList.remove('visible');
            } else {
                aspectMask.classList.add('visible');
                aspectMask.style.left = `${rect.left}px`;
                aspectMask.style.top = `${rect.top}px`;
                aspectMask.style.width = `${rect.width}px`;
                aspectMask.style.height = `${rect.height}px`;

                const targetRatio = ar === 1 || ar === 2 ? (9 / 16) : ar === 3 ? 1.0 : (21 / 9);
                const curRatio = rect.width / rect.height;
                let frameW, frameH;
                if (targetRatio < curRatio) {
                    frameH = rect.height;
                    frameW = frameH * targetRatio;
                } else {
                    frameW = rect.width;
                    frameH = frameW / targetRatio;
                }
                const frameEl = aspectMask.querySelector('.nle-aspect-window');
                if (frameEl) {
                    frameEl.style.width = `${frameW}px`;
                    frameEl.style.height = `${frameH}px`;
                    const label = ar === 1 ? '9:16 Blur Fill' : ar === 2 ? '9:16 Crop' : ar === 3 ? '1:1 Square' : '21:9 Cinema';
                    frameEl.setAttribute('data-label', label);
                }
            }
        }

        const resolved = getActiveSubtitleText(s, movieSec);
        const rawText = resolved.text;
        if (!rawText || !s.style) {
            overlay.classList.remove('has-text');
            textEl.textContent = '';
            if (barEl) barEl.classList.remove('visible');
            return;
        }

        overlay.classList.add('has-text');
        const st = s.style;
        const scale = Math.max(0.22, rect.height / 1080.0);

        let displayText = rawText;
        const hasAr = containsArabic(displayText);
        if (st.uppercase && !hasAr) {
            displayText = displayText.toUpperCase();
        }
        const isRtl = st.directionMode === 2 || (st.directionMode === 0 && hasAr);

        // Positioning & Alignment
        const marginV = Math.round((st.marginV ?? 54) * scale);
        const marginH = Math.round((st.marginH ?? 48) * (rect.width / 1920.0));

        overlay.style.paddingLeft = `${marginH}px`;
        overlay.style.paddingRight = `${marginH}px`;

        const align = st.alignment ?? 2;
        if (align === 8) {
            overlay.style.justifyContent = 'flex-start';
            overlay.style.paddingTop = `${marginV}px`;
            overlay.style.paddingBottom = '0px';
        } else if (align === 5) {
            overlay.style.justifyContent = 'center';
            overlay.style.paddingTop = '0px';
            overlay.style.paddingBottom = '0px';
        } else {
            overlay.style.justifyContent = 'flex-end';
            overlay.style.paddingTop = '0px';
            overlay.style.paddingBottom = `${marginV}px`;
        }

        if (align === 1) {
            overlay.style.alignItems = 'flex-start';
            textEl.style.textAlign = 'left';
        } else if (align === 3) {
            overlay.style.alignItems = 'flex-end';
            textEl.style.textAlign = 'right';
        } else {
            overlay.style.alignItems = 'center';
            textEl.style.textAlign = 'center';
        }

        // Typography
        const fontSizePx = Math.max(10, (st.fontSize || 46) * scale);
        textEl.style.fontFamily = st.cssFamily || `'${st.fontFamily || 'Arial'}', sans-serif`;
        textEl.style.fontSize = `${fontSizePx.toFixed(1)}px`;
        textEl.style.fontWeight = st.bold ? '700' : '400';
        textEl.style.fontStyle = st.italic ? 'italic' : 'normal';
        textEl.style.color = st.textColorHex || '#FFFFFF';
        textEl.style.letterSpacing = `${((st.letterSpacing || 0) * scale).toFixed(2)}px`;
        textEl.dir = isRtl ? 'rtl' : 'ltr';
        textEl.textContent = displayText;

        // Reset backdrop styles
        textEl.style.background = 'transparent';
        textEl.style.padding = '0';
        textEl.style.borderRadius = '0';
        textEl.style.boxShadow = 'none';
        textEl.style.webkitTextStroke = '0px transparent';
        if (barEl) barEl.classList.remove('visible');

        const outlinePx = Math.max(0, (st.outlineWidth ?? 2.5) * scale);
        const shadowPx = Math.max(0, (st.shadowDepth ?? 2.0) * scale);
        const outlineCol = st.outlineColorHex || '#000000';

        function buildOutlineShadow(ow, sh, oCol, shCol) {
            const parts = [];
            if (ow > 0.2) {
                const o = ow.toFixed(2);
                const d = (ow * 0.72).toFixed(2);
                parts.push(
                    `${o}px 0 0 ${oCol}`, `-${o}px 0 0 ${oCol}`,
                    `0 ${o}px 0 ${oCol}`, `0 -${o}px 0 ${oCol}`,
                    `${d}px ${d}px 0 ${oCol}`, `-${d}px ${d}px 0 ${oCol}`,
                    `${d}px -${d}px 0 ${oCol}`, `-${d}px -${d}px 0 ${oCol}`
                );
            }
            if (sh > 0.2) {
                const s1 = (sh * 1.15).toFixed(2);
                const blur = (sh * 1.6).toFixed(2);
                parts.push(`${s1}px ${s1}px ${blur}px ${shCol}`);
            }
            return parts.length > 0 ? parts.join(', ') : 'none';
        }

        const bgStyle = st.backgroundStyle ?? 0;
        const padV = Math.max(3, Math.round(9 * scale));
        const padH = Math.max(6, Math.round(16 * scale));

        if (bgStyle === 0) {
            textEl.style.textShadow = buildOutlineShadow(outlinePx, shadowPx, outlineCol, 'rgba(0,0,0,0.75)');
        } else if (bgStyle === 1) {
            textEl.style.textShadow = buildOutlineShadow(
                Math.min(outlinePx, 1 * scale),
                Math.max(shadowPx, 3 * scale),
                hexToRgba(outlineCol, 45),
                hexToRgba(st.backgroundColorHex || '#000000', Math.max(st.backgroundOpacity || 75, 45)));
        } else if (bgStyle === 2) {
            textEl.style.background = hexToRgba(st.backgroundColorHex, st.backgroundOpacity);
            textEl.style.padding = `${padV}px ${padH}px`;
            textEl.style.borderRadius = `${Math.max(2, Math.round(4 * scale))}px`;
            textEl.style.textShadow = shadowPx > 0.2 ? `0 1px ${Math.round(3 * scale)}px rgba(0,0,0,0.55)` : 'none';
        } else if (bgStyle === 3) {
            textEl.style.background = hexToRgba(st.backgroundColorHex, 100);
            textEl.style.padding = `${padV}px ${padH}px`;
            textEl.style.borderRadius = '2px';
            textEl.style.textShadow = 'none';
        } else if (bgStyle === 4) {
            textEl.style.background = hexToRgba(st.backgroundColorHex, st.backgroundOpacity);
            textEl.style.padding = `${Math.round(padV * 1.25)}px ${Math.round(padH * 1.5)}px`;
            textEl.style.borderRadius = `${Math.max(10, Math.round(28 * scale))}px`;
            textEl.style.boxShadow = shadowPx > 0.2 ? `0 ${Math.round(4 * scale)}px ${Math.round(14 * scale)}px rgba(0,0,0,0.45)` : 'none';
            textEl.style.textShadow = 'none';
        } else if (bgStyle === 5) {
            textEl.style.textShadow = buildOutlineShadow(Math.min(outlinePx, 1.5 * scale), shadowPx, outlineCol, 'rgba(0,0,0,0.65)');
            textEl.style.padding = `${padV}px ${padH}px`;
            if (barEl) {
                barEl.style.background = hexToRgba(st.backgroundColorHex, st.backgroundOpacity);
                barEl.classList.add('visible');
                const positionBar = () => {
                    if (!barEl || !textEl) return;
                    const tRect = textEl.getBoundingClientRect();
                    const oRect = overlay.getBoundingClientRect();
                    barEl.style.top = `${Math.max(0, tRect.top - oRect.top - 2)}px`;
                    barEl.style.height = `${Math.max(24, tRect.height + 4)}px`;
                };
                positionBar();
                requestAnimationFrame(positionBar);
            }
        }
    }

    function renderRulerAndCues(s) {
        if (!s || !s.els.ruler) return;
        const w = getVisibleWindow(s);

        const steps = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800];
        const targetTicks = 10;
        let step = steps[steps.length - 1];
        for (const cand of steps) {
            if (w.span / cand <= targetTicks + 2) {
                step = cand;
                break;
            }
        }

        const firstTick = Math.ceil(w.start / step) * step;
        let html = '';
        for (let t = firstTick; t <= w.end; t += step) {
            const pct = ((t - w.start) / w.span) * 100;
            html += `<div class="nle-tick" style="left:${pct.toFixed(3)}%"><span>${formatShortTime(t)}</span></div>`;
        }
        s.els.ruler.innerHTML = html;

        if (s.els.subLane) {
            const cues = s.cues || [];
            if (!s.subtitleEnabled) {
                s.els.subLane.innerHTML = '<div class="nle-lane-empty">Subtitles disabled (clean cut)</div>';
            } else if (cues.length === 0) {
                s.els.subLane.innerHTML = '<div class="nle-lane-empty">No subtitle cues found in selected track</div>';
            } else {
                const offsetSec = (s.subtitleOffsetMs || 0) / 1000.0;
                const visibleIndices = [];
                for (let i = 0; i < cues.length; i++) {
                    const cs = cues[i].startSeconds + offsetSec;
                    const ce = cues[i].endSeconds + offsetSec;
                    if (ce < w.start) continue;
                    if (cs > w.end) break;
                    visibleIndices.push(i);
                }
                const stride = Math.max(1, Math.ceil(visibleIndices.length / 450));
                const blocks = [];
                for (let k = 0; k < visibleIndices.length; k += stride) {
                    const c = cues[visibleIndices[k]];
                    const cs = c.startSeconds + offsetSec;
                    const ce = c.endSeconds + offsetSec;
                    const leftPct = Math.max(0, ((cs - w.start) / w.span) * 100);
                    const rightPct = Math.min(100, ((ce - w.start) / w.span) * 100);
                    const widthPct = Math.max(0.28, rightPct - leftPct);
                    const inCut = ce >= s.inSec && cs <= s.outSec;
                    const titleSafe = (c.text || '').replace(/"/g, '&quot;').replace(/\n/g, ' ');
                    blocks.push(
                        `<div class="nle-cue-block ${inCut ? 'in-cut' : ''}" style="left:${leftPct.toFixed(3)}%;width:${widthPct.toFixed(3)}%" title="${formatShortTime(cs)} — ${titleSafe}"></div>`
                    );
                }
                s.els.subLane.innerHTML = blocks.join('');
            }
        }
    }

    function updateTimelineVisuals(s) {
        if (!s || !s.els.timelineSurface) return;
        const current = s.isDragging === 'playhead' ? s.dragPlayheadSec : getCurrentMovieTime(s);
        s.playheadSec = current;

        const dur = getDuration(s);
        const inPct = timeToPercent(s, s.inSec);
        const outPct = timeToPercent(s, s.outSec);
        const playPct = timeToPercent(s, current);

        const clampedLeft = Math.max(0, Math.min(100, inPct));
        const clampedRight = Math.max(0, Math.min(100, outPct));
        const widthPct = Math.max(0, clampedRight - clampedLeft);

        if (s.els.selectionBand) {
            s.els.selectionBand.style.left = `${clampedLeft}%`;
            s.els.selectionBand.style.width = `${widthPct}%`;
            s.els.selectionBand.style.display = (outPct < 0 || inPct > 100) ? 'none' : 'block';
        }
        if (s.els.dimLeft) {
            s.els.dimLeft.style.width = `${Math.max(0, Math.min(100, inPct))}%`;
        }
        if (s.els.dimRight) {
            s.els.dimRight.style.left = `${Math.max(0, Math.min(100, outPct))}%`;
        }
        if (s.els.handleIn) {
            s.els.handleIn.style.left = `${inPct}%`;
            s.els.handleIn.style.display = (inPct < -2 || inPct > 102) ? 'none' : 'flex';
        }
        if (s.els.handleOut) {
            s.els.handleOut.style.left = `${outPct}%`;
            s.els.handleOut.style.display = (outPct < -2 || outPct > 102) ? 'none' : 'flex';
        }
        if (s.els.playhead) {
            s.els.playhead.style.left = `${playPct}%`;
            s.els.playhead.style.display = (playPct < -1 || playPct > 101) ? 'none' : 'block';
        }

        if (s.els.timecodeCurrent) {
            s.els.timecodeCurrent.textContent = formatTimecode(current);
        }
        if (s.els.timecodeTotal) {
            s.els.timecodeTotal.textContent = formatTimecode(dur);
        }
        if (s.els.playBtn) {
            const isPlaying = s.video && !s.video.paused && !s.video.ended;
            s.els.playBtn.innerHTML = isPlaying
                ? '<span class="nle-glyph">&#10074;&#10074;</span>'
                : '<span class="nle-glyph">&#9654;</span>';
            s.els.playBtn.setAttribute('data-tooltip', isPlaying ? 'Pause preview playback (Space or K)' : 'Play preview playback (Space or K)');
        }
        if (s.els.muteBtn && s.video) {
            const muted = s.video.muted || s.video.volume === 0;
            s.els.muteBtn.innerHTML = muted ? '&#128263;' : '&#128266;';
        }

        if (s.loopRegion && s.video && !s.video.paused && !s.video.ended && s.isDragging === null) {
            if (current >= s.outSec - 0.08 && s.outSec > s.inSec + 0.3) {
                seekTo(s.inSec, true);
                return;
            }
        }

        renderSubtitleOverlay(s, current);
    }

    function notifyBlazorRange(s) {
        if (!s || !s.dotnetRef) return;
        try {
            s.dotnetRef.invokeMethodAsync('OnTimelineRangeChanged', Number(s.inSec.toFixed(3)), Number(s.outSec.toFixed(3)), Number(s.playheadSec.toFixed(3)));
        } catch { }
    }

    function notifyBlazorPlayhead(s) {
        if (!s || !s.dotnetRef) return;
        try {
            s.dotnetRef.invokeMethodAsync('OnPlayheadUpdated', Number(s.playheadSec.toFixed(3)));
        } catch { }
    }

    function seekTo(targetSeconds, autoPlay, forceReload) {
        const s = state;
        if (!s || !s.video) return;

        const dur = getDuration(s);
        const clamped = dur > 0
            ? Math.min(Math.max(0, targetSeconds), Math.max(0, dur - 0.25))
            : Math.max(0, targetSeconds);

        s.playheadSec = clamped;
        ensureVisible(s, clamped);

        const video = s.video;
        if (isEffectiveDirectPlay(s)) {
            if (!s.hasLoadedSource || forceReload) {
                video.src = buildStreamUrl(s, 0);
                video.load();
                s.hasLoadedSource = true;
            }
            const apply = () => {
                video.currentTime = clamped;
                video.playbackRate = s.playbackRate || 1;
                if (autoPlay) video.play().catch(() => {});
                renderRulerAndCues(s);
                updateTimelineVisuals(s);
                notifyBlazorPlayhead(s);
            };
            if (video.readyState >= 1 && !forceReload) apply();
            else video.addEventListener('loadedmetadata', apply, { once: true });
            return;
        }

        s.baseOffsetSec = Math.floor(clamped);
        s.hasLoadedSource = true;
        if (s.els.loadingOverlay) s.els.loadingOverlay.classList.add('visible');

        video.pause();
        video.src = buildStreamUrl(s, s.baseOffsetSec);
        video.load();
        video.playbackRate = s.playbackRate || 1;

        if (autoPlay) {
            video.play().catch(() => {});
        }
        renderRulerAndCues(s);
        updateTimelineVisuals(s);
        notifyBlazorPlayhead(s);
    }

    function togglePlay() {
        const s = state;
        if (!s || !s.video) return;
        if (!s.hasLoadedSource) {
            seekTo(s.playheadSec || s.inSec || 0, true);
            return;
        }
        if (s.video.paused || s.video.ended) {
            s.video.playbackRate = s.playbackRate || 1;
            s.video.play().catch(() => {});
        } else {
            s.video.pause();
        }
    }

    function init(config, dotnetRef) {
        destroy();

        const root = document.getElementById(config.rootId);
        const video = document.getElementById(config.videoId);
        if (!root || !video) return;

        registerCustomFonts(config.fonts || []);

        const s = {
            root,
            video,
            dotnetRef,
            movieId: config.movieId,
            durationSeconds: config.durationSeconds || 0,
            isDirectPlay: !!config.isDirectPlay,
            audioTrackIndex: config.audioTrackIndex || 0,
            inSec: config.inSeconds || 0,
            outSec: config.outSeconds || Math.min(30, config.durationSeconds || 30),
            playheadSec: config.inSeconds || 0,
            baseOffsetSec: 0,
            hasLoadedSource: false,
            playbackRate: 1,
            loopRegion: true,
            zoom: 1,
            viewStartSec: 0,
            subtitleEnabled: !!config.subtitleEnabled,
            subtitleLang: config.subtitleLang || '',
            subtitleOffsetMs: config.subtitleOffsetMs || 0,
            samplePreviewMode: config.samplePreviewMode || 'auto',
            showSampleOnSilence: config.showSampleOnSilence !== false,
            showSafeGuides: !!config.showSafeGuides,
            aspectRatio: config.aspectRatio || 0,
            fadeDurationSeconds: config.fadeDurationSeconds || 0,
            style: config.style || null,
            cues: config.cues || [],
            isDragging: null,
            dragPlayheadSec: 0,
            dragAnchorSec: 0,
            dragOrigIn: 0,
            dragOrigOut: 0,
            rafId: null,
            toastTimer: null,
            cleanupFns: [],
            resizeObserver: null,
            els: {
                stage: root.querySelector('.nle-stage'),
                subOverlay: root.querySelector('.nle-sub-overlay'),
                subBar: root.querySelector('.nle-sub-cinema-bar'),
                subText: root.querySelector('.nle-sub-text'),
                safeGuides: root.querySelector('.nle-safe-guides'),
                aspectMask: root.querySelector('.nle-aspect-mask'),
                loadingOverlay: root.querySelector('.nle-loading'),
                toast: root.querySelector('.nle-monitor-toast'),
                playBtn: root.querySelector('.nle-play-btn'),
                muteBtn: root.querySelector('.nle-mute-btn'),
                volSlider: root.querySelector('.nle-volume'),
                timecodeCurrent: root.querySelector('.nle-tc-current'),
                timecodeTotal: root.querySelector('.nle-tc-total'),
                timelineSurface: root.querySelector('.nle-timeline-surface'),
                ruler: root.querySelector('.nle-ruler'),
                subLane: root.querySelector('.nle-sub-lane-blocks'),
                selectionBand: root.querySelector('.nle-selection-band'),
                dimLeft: root.querySelector('.nle-dim-left'),
                dimRight: root.querySelector('.nle-dim-right'),
                handleIn: root.querySelector('.nle-handle-in'),
                handleOut: root.querySelector('.nle-handle-out'),
                playhead: root.querySelector('.nle-playhead'),
                hoverTip: root.querySelector('.nle-hover-tip')
            }
        };

        state = s;

        const on = (el, evt, handler, opts) => {
            if (!el) return;
            el.addEventListener(evt, handler, opts);
            s.cleanupFns.push(() => el.removeEventListener(evt, handler, opts));
        };

        on(video, 'click', () => togglePlay());
        on(video, 'play', () => updateTimelineVisuals(s));
        on(video, 'pause', () => {
            updateTimelineVisuals(s);
            notifyBlazorPlayhead(s);
        });
        on(video, 'timeupdate', () => updateTimelineVisuals(s));
        on(video, 'loadedmetadata', () => {
            if (s.durationSeconds <= 0 && isFinite(video.duration) && video.duration > 0) {
                s.durationSeconds = video.duration;
            }
            renderRulerAndCues(s);
            updateTimelineVisuals(s);
        });
        on(video, 'loadeddata', () => {
            if (s.els.loadingOverlay) s.els.loadingOverlay.classList.remove('visible');
            updateTimelineVisuals(s);
        });
        on(video, 'playing', () => {
            if (s.els.loadingOverlay) s.els.loadingOverlay.classList.remove('visible');
            updateTimelineVisuals(s);
        });
        on(video, 'canplay', () => {
            if (s.els.loadingOverlay) s.els.loadingOverlay.classList.remove('visible');
            updateTimelineVisuals(s);
        });
        on(video, 'waiting', () => {
            if (s.hasLoadedSource && !video.paused && s.els.loadingOverlay) {
                s.els.loadingOverlay.classList.add('visible');
            }
        });
        on(video, 'error', () => {
            if (s.els.loadingOverlay) s.els.loadingOverlay.classList.remove('visible');
        });

        function tick() {
            if (!state) return;
            if (s.video && !s.video.paused && !s.video.ended) {
                updateTimelineVisuals(s);
            }
            s.rafId = requestAnimationFrame(tick);
        }
        s.rafId = requestAnimationFrame(tick);

        if (typeof ResizeObserver !== 'undefined' && s.els.stage) {
            s.resizeObserver = new ResizeObserver(() => renderSubtitleOverlay(s, getCurrentMovieTime(s)));
            s.resizeObserver.observe(s.els.stage);
            s.resizeObserver.observe(video);
        }

        on(s.els.muteBtn, 'click', () => {
            video.muted = !video.muted;
            if (s.els.volSlider) s.els.volSlider.value = video.muted ? '0' : String(video.volume);
            updateTimelineVisuals(s);
        });
        on(s.els.volSlider, 'input', (e) => {
            const v = parseFloat(e.target.value);
            video.volume = isNaN(v) ? 1 : v;
            video.muted = video.volume === 0;
            updateTimelineVisuals(s);
        });

        const surface = s.els.timelineSurface;
        const showHover = (clientX, labelPrefix, sec) => {
            if (!s.els.hoverTip || !surface) return;
            const rect = surface.getBoundingClientRect();
            const relX = Math.max(24, Math.min(rect.width - 24, clientX - rect.left));
            s.els.hoverTip.style.left = `${relX}px`;
            s.els.hoverTip.textContent = labelPrefix ? `${labelPrefix} ${formatTimecode(sec)}` : formatTimecode(sec);
            s.els.hoverTip.classList.add('visible');
        };

        on(s.els.handleIn, 'pointerdown', (e) => {
            e.preventDefault();
            e.stopPropagation();
            s.isDragging = 'in';
            surface.setPointerCapture(e.pointerId);
            showHover(e.clientX, 'IN', s.inSec);
        });

        on(s.els.handleOut, 'pointerdown', (e) => {
            e.preventDefault();
            e.stopPropagation();
            s.isDragging = 'out';
            surface.setPointerCapture(e.pointerId);
            showHover(e.clientX, 'OUT', s.outSec);
        });

        on(s.els.selectionBand, 'pointerdown', (e) => {
            if (e.shiftKey || e.target.classList.contains('nle-selection-grip')) {
                e.preventDefault();
                e.stopPropagation();
                s.isDragging = 'region';
                s.dragAnchorSec = clientXToTime(s, e.clientX);
                s.dragOrigIn = s.inSec;
                s.dragOrigOut = s.outSec;
                surface.setPointerCapture(e.pointerId);
                showHover(e.clientX, 'MOVE', s.inSec);
            }
        });

        on(surface, 'pointerdown', (e) => {
            if (s.isDragging) return;
            e.preventDefault();
            s.isDragging = 'playhead';
            surface.setPointerCapture(e.pointerId);
            s.dragPlayheadSec = clientXToTime(s, e.clientX);
            showHover(e.clientX, '', s.dragPlayheadSec);
            updateTimelineVisuals(s);
        });

        on(surface, 'pointermove', (e) => {
            const hoverSec = clientXToTime(s, e.clientX);
            if (!s.isDragging) {
                showHover(e.clientX, '', hoverSec);
                return;
            }
            const dur = getDuration(s);
            if (s.isDragging === 'in') {
                s.inSec = Math.max(0, Math.min(hoverSec, Math.max(0, s.outSec - 0.5)));
                showHover(e.clientX, 'IN', s.inSec);
                renderRulerAndCues(s);
                updateTimelineVisuals(s);
            } else if (s.isDragging === 'out') {
                s.outSec = Math.min(dur, Math.max(hoverSec, s.inSec + 0.5));
                showHover(e.clientX, 'OUT', s.outSec);
                renderRulerAndCues(s);
                updateTimelineVisuals(s);
            } else if (s.isDragging === 'region') {
                const delta = hoverSec - s.dragAnchorSec;
                const len = s.dragOrigOut - s.dragOrigIn;
                const nextIn = Math.max(0, Math.min(dur - len, s.dragOrigIn + delta));
                s.inSec = nextIn;
                s.outSec = nextIn + len;
                showHover(e.clientX, 'IN', s.inSec);
                renderRulerAndCues(s);
                updateTimelineVisuals(s);
            } else if (s.isDragging === 'playhead') {
                s.dragPlayheadSec = hoverSec;
                showHover(e.clientX, '', hoverSec);
                updateTimelineVisuals(s);
            }
        });

        const endDrag = (e) => {
            if (!s.isDragging) return;
            const mode = s.isDragging;
            s.isDragging = null;
            try { surface.releasePointerCapture(e.pointerId); } catch { }
            if (s.els.hoverTip) s.els.hoverTip.classList.remove('visible');

            if (mode === 'playhead') {
                const wasPlaying = s.video && !s.video.paused && !s.video.ended;
                seekTo(s.dragPlayheadSec, wasPlaying || !s.hasLoadedSource);
            } else {
                notifyBlazorRange(s);
                if (mode === 'in') seekTo(s.inSec, false);
                else if (mode === 'out') seekTo(Math.max(0, s.outSec - 0.1), false);
            }
        };

        on(surface, 'pointerup', endDrag);
        on(surface, 'pointercancel', endDrag);
        on(surface, 'pointerleave', () => {
            if (!s.isDragging && s.els.hoverTip) {
                s.els.hoverTip.classList.remove('visible');
            }
        });

        on(surface, 'wheel', (e) => {
            if (!e.ctrlKey && !e.altKey) return;
            e.preventDefault();
            const factor = e.deltaY < 0 ? 1.35 : (1 / 1.35);
            const focusSec = clientXToTime(s, e.clientX);
            setZoom(s.zoom * factor, focusSec);
        }, { passive: false });

        on(window, 'keydown', (e) => {
            const tag = (e.target && e.target.tagName || '').toLowerCase();
            if (tag === 'input' || tag === 'textarea' || tag === 'select' || e.target?.isContentEditable) return;

            if (e.code === 'Space' || e.key === 'k' || e.key === 'K') {
                e.preventDefault();
                togglePlay();
            } else if (e.key === 'i' || e.key === 'I') {
                e.preventDefault();
                markInAtPlayhead();
            } else if (e.key === 'o' || e.key === 'O') {
                e.preventDefault();
                markOutAtPlayhead();
            } else if (e.code === 'ArrowLeft' || e.key === 'j' || e.key === 'J') {
                e.preventDefault();
                const step = e.shiftKey ? 0.1 : e.ctrlKey ? 5 : 1;
                seekTo(getCurrentMovieTime(s) - step, false);
            } else if (e.code === 'ArrowRight' || e.key === 'l' || e.key === 'L') {
                e.preventDefault();
                const step = e.shiftKey ? 0.1 : e.ctrlKey ? 5 : 1;
                seekTo(getCurrentMovieTime(s) + step, false);
            } else if (e.key === '[') {
                e.preventDefault();
                seekTo(s.inSec, false);
            } else if (e.key === ']') {
                e.preventDefault();
                seekTo(s.outSec, false);
            } else if (e.key === 'p' || e.key === 'P') {
                e.preventDefault();
                seekTo(s.inSec, true);
            }
        });

        renderRulerAndCues(s);
        updateTimelineVisuals(s);

        // Immediately load the movie frame at the initial IN point so the user sees the movie on screen right away
        video.preload = 'auto';
        seekTo(s.inSec, false, true);
    }

    function markInAtPlayhead() {
        if (!state) return;
        const cur = getCurrentMovieTime(state);
        state.inSec = Math.max(0, cur);
        if (state.outSec <= state.inSec + 0.5) {
            state.outSec = Math.min(getDuration(state), state.inSec + 15);
        }
        renderRulerAndCues(state);
        updateTimelineVisuals(state);
        notifyBlazorRange(state);
        showToast(`IN set to ${formatTimecode(state.inSec)}`);
    }

    function markOutAtPlayhead() {
        if (!state) return;
        const cur = getCurrentMovieTime(state);
        state.outSec = Math.min(getDuration(state), Math.max(0.5, cur));
        if (state.inSec >= state.outSec - 0.5) {
            state.inSec = Math.max(0, state.outSec - 15);
        }
        renderRulerAndCues(state);
        updateTimelineVisuals(state);
        notifyBlazorRange(state);
        showToast(`OUT set to ${formatTimecode(state.outSec)}`);
    }

    function setRange(inSec, outSec) {
        if (!state) return;
        const dur = getDuration(state);
        state.inSec = Math.max(0, Math.min(inSec, Math.max(0, dur - 0.5)));
        state.outSec = Math.min(dur, Math.max(outSec, state.inSec + 0.5));
        renderRulerAndCues(state);
        updateTimelineVisuals(state);
    }

    function setZoom(zoomLevel, focusSec) {
        if (!state) return;
        const dur = Math.max(1, getDuration(state));
        const nextZoom = Math.max(1, Math.min(40, zoomLevel || 1));
        const center = focusSec !== undefined ? focusSec : (state.playheadSec || (state.inSec + state.outSec) / 2);
        state.zoom = nextZoom;
        const span = dur / nextZoom;
        state.viewStartSec = Math.max(0, Math.min(dur - span, center - span * 0.5));
        renderRulerAndCues(state);
        updateTimelineVisuals(state);
    }

    function panTimeline(ratio01) {
        if (!state) return;
        const dur = Math.max(1, getDuration(state));
        const span = dur / Math.max(1, state.zoom);
        const maxStart = Math.max(0, dur - span);
        state.viewStartSec = Math.max(0, Math.min(maxStart, ratio01 * maxStart));
        renderRulerAndCues(state);
        updateTimelineVisuals(state);
    }

    function zoomToCut() {
        if (!state) return;
        const dur = Math.max(1, getDuration(state));
        const cutLen = Math.max(2, state.outSec - state.inSec);
        const paddedSpan = Math.min(dur, cutLen * 2.2);
        const nextZoom = Math.max(1, Math.min(40, dur / paddedSpan));
        const center = (state.inSec + state.outSec) / 2;
        setZoom(nextZoom, center);
    }

    function setAudioTrack(audioTrackIndex, label) {
        if (!state) return;
        const nextIdx = Math.max(0, parseInt(audioTrackIndex, 10) || 0);
        const cur = getCurrentMovieTime(state);
        const wasPlaying = state.video && !state.video.paused && !state.video.ended;
        state.audioTrackIndex = nextIdx;
        state.hasLoadedSource = false;

        // Immediately reload the preview stream with the chosen audio track (auto-play so user hears the change right away)
        seekTo(cur, wasPlaying || true, true);
        if (label) showToast(`Audio: ${label}`);
    }

    function setCues(cues, enabled, offsetMs, subtitleLang, label) {
        if (!state) return;
        state.cues = cues || [];
        state.subtitleEnabled = !!enabled;
        state.subtitleOffsetMs = offsetMs || 0;
        if (subtitleLang !== undefined) state.subtitleLang = subtitleLang || '';
        renderRulerAndCues(state);
        updateTimelineVisuals(state);
        if (label) showToast(label);
    }

    function updateStyle(style, offsetMs, samplePreviewMode, showSampleOnSilence, aspectRatio, showSafeGuides, fadeDurationSeconds, toastText) {
        if (!state) return;
        state.style = style;
        state.subtitleOffsetMs = offsetMs || 0;
        state.samplePreviewMode = samplePreviewMode || 'auto';
        state.showSampleOnSilence = !!showSampleOnSilence;
        state.aspectRatio = aspectRatio || 0;
        state.showSafeGuides = !!showSafeGuides;
        state.fadeDurationSeconds = fadeDurationSeconds || 0;
        renderSubtitleOverlay(state, getCurrentMovieTime(state));
        if (toastText) showToast(toastText);
    }

    function setPlaybackRate(rate) {
        if (!state || !state.video) return;
        state.playbackRate = Math.max(0.25, Math.min(2.5, rate || 1));
        state.video.playbackRate = state.playbackRate;
        showToast(`Speed: ${state.playbackRate}x`);
    }

    function setLoopRegion(enabled) {
        if (!state) return;
        state.loopRegion = !!enabled;
        showToast(enabled ? 'Loop In→Out: ON' : 'Loop In→Out: OFF');
    }

    function stepBy(deltaSeconds) {
        if (!state) return;
        seekTo(getCurrentMovieTime(state) + deltaSeconds, false);
    }

    function toggleFullscreen() {
        if (!state || !state.els.stage) return;
        if (document.fullscreenElement) {
            document.exitFullscreen().catch(() => {});
        } else {
            state.els.stage.requestFullscreen().catch(() => {});
        }
    }

    function getPlayhead() {
        return state ? Number(getCurrentMovieTime(state).toFixed(3)) : 0;
    }

    function destroy() {
        if (!state) return;
        if (state.rafId) cancelAnimationFrame(state.rafId);
        if (state.toastTimer) clearTimeout(state.toastTimer);
        if (state.resizeObserver) {
            try { state.resizeObserver.disconnect(); } catch { }
        }
        state.cleanupFns.forEach(fn => { try { fn(); } catch { } });
        if (state.video) {
            try {
                state.video.pause();
                state.video.removeAttribute('src');
                state.video.load();
            } catch { }
        }
        state = null;
    }

    function replaceUrlMovieId(movieId) {
        try {
            const url = new URL(window.location.href);
            if (movieId && movieId > 0) {
                url.searchParams.set('movieId', String(movieId));
            } else {
                url.searchParams.delete('movieId');
            }
            window.history.replaceState({}, '', url.toString());
        } catch { }
    }

    return {
        init,
        destroy,
        togglePlay,
        seekTo,
        stepBy,
        markInAtPlayhead,
        markOutAtPlayhead,
        setRange,
        setZoom,
        panTimeline,
        zoomToCut,
        setAudioTrack,
        setCues,
        updateStyle,
        setPlaybackRate,
        setLoopRegion,
        toggleFullscreen,
        getPlayhead,
        registerCustomFonts,
        showToast,
        replaceUrlMovieId
    };
})();
