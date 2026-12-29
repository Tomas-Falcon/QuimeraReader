// Reproductor del lector (ReaderPlayer.razor): eventos del <audio>, Media Session, atajos de teclado y el texto
// sincronizado (resaltado y seguimiento sin redibujar desde Blazor).

const SKIP_BACK = 15;
const SKIP_FORWARD = 30;

// Estado por elemento <audio> (normalmente uno: el del lector abierto)
const players = new WeakMap();

function stateOf(audioElement) {
    let state = players.get(audioElement);
    if (!state) {
        state = { dotNet: null, listeners: [], keyboard: false, keyHandlers: null, lastPositionState: 0, seekTarget: null };
        players.set(audioElement, state);
    }
    return state;
}

function listen(state, target, type, handler, options) {
    target.addEventListener(type, handler, options);
    state.listeners.push(() => target.removeEventListener(type, handler, options));
}

export function initializePlayer(audioElement, dotNetReference) {
    if (!audioElement) return;
    const state = stateOf(audioElement);
    state.dotNet = dotNetReference;

    const notifyDuration = () => {
        if (dotNetReference && typeof audioElement.duration === 'number' && !isNaN(audioElement.duration) && isFinite(audioElement.duration)) {
            dotNetReference.invokeMethodAsync('OnDurationChanged', audioElement.duration).catch(() => {});
        }
        updatePositionState(audioElement, true);
    };

    listen(state, audioElement, 'loadedmetadata', notifyDuration);
    listen(state, audioElement, 'durationchange', notifyDuration);
    if (audioElement.readyState >= 1) {
        notifyDuration();
    }

    listen(state, audioElement, 'loadedmetadata', () => {
        if (state.seekTarget !== null) moveTo(audioElement, state, state.seekTarget);
    });
    listen(state, audioElement, 'seeked', () => {
        if (audioElement.readyState >= 1 && !audioElement.seeking) state.seekTarget = null;
    });

    listen(state, audioElement, 'timeupdate', () => {
        // Hasta llegar al punto pedido (otra pista recién cargada empieza en 0) no es una posición real: mandarla
        // llevaba el resaltado y la página al principio de la pista
        if (state.seekTarget !== null) return;
        dotNetReference.invokeMethodAsync('OnTimeUpdate', audioElement.currentTime).catch(() => {});
        updatePositionState(audioElement, false);
    });

    listen(state, audioElement, 'play', () => {
        if ('mediaSession' in navigator) navigator.mediaSession.playbackState = 'playing';
        dotNetReference.invokeMethodAsync('OnPlayStateChanged', true).catch(() => {});
    });

    listen(state, audioElement, 'pause', () => {
        if ('mediaSession' in navigator) navigator.mediaSession.playbackState = 'paused';
        dotNetReference.invokeMethodAsync('OnPlayStateChanged', false).catch(() => {});
    });

    listen(state, audioElement, 'ratechange', () => updatePositionState(audioElement, true));
    listen(state, audioElement, 'seeked', () => updatePositionState(audioElement, true));

    listen(state, audioElement, 'ended', () => {
        dotNetReference.invokeMethodAsync('OnAudioEnded').catch(() => {});
    });
}

export function playAudio(audioElement) {
    if (audioElement) {
        var playPromise = audioElement.play();
        if (playPromise && typeof playPromise.catch === 'function') {
            playPromise.catch(() => {});
        }
    }
}

export function pauseAudio(audioElement) {
    if (audioElement) audioElement.pause();
}

export function togglePlayPause(audioElement) {
    if (!audioElement) return;
    if (audioElement.paused) {
        playAudio(audioElement);
    } else {
        pauseAudio(audioElement);
    }
}

export function isPaused(audioElement) {
    return !audioElement || audioElement.paused;
}

export function setPlaybackRate(audioElement, rate) {
    if (!audioElement || typeof rate !== 'number' || rate <= 0) return;
    audioElement.playbackRate = rate;
    audioElement.defaultPlaybackRate = rate;
}

function moveTo(audioElement, state, time) {
    if (Math.abs(audioElement.currentTime - time) < 0.05) { state.seekTarget = null; return; }
    audioElement.currentTime = time; // 'seeked' da el salto por terminado
}

export function seekAudio(audioElement, time) {
    if (!audioElement) return;
    const state = stateOf(audioElement);
    state.seekTarget = Math.max(0, time);
    if (audioElement.readyState >= 1) moveTo(audioElement, state, state.seekTarget);
}

/**
 * Coloca el audio en <time> de la pista <src> y, si se pide, lo reproduce. Blazor cambia el src al redibujar: se espera a
 * que sea el de la pista pedida, porque si no el salto se hacía en la pista anterior y la nueva empezaba en 0.
 */
export async function seekInTrack(audioElement, src, time, play) {
    if (!audioElement) return;
    stateOf(audioElement).seekTarget = Math.max(0, time); // desde ya: la pista nueva avisa con 0 al cargarse
    const until = Date.now() + 2000;
    while (src && audioElement.getAttribute('src') !== src && Date.now() < until) {
        await new Promise(ok => setTimeout(ok, 20));
    }
    seekAudio(audioElement, time);
    if (play) playAudio(audioElement);
}

export function skipAudio(audioElement, offsetSeconds) {
    if (!audioElement) return;
    let target = Math.max(0, audioElement.currentTime + offsetSeconds);
    if (isFinite(audioElement.duration) && audioElement.duration > 0) target = Math.min(target, audioElement.duration - 0.25);
    audioElement.currentTime = target;
}

// ---------- Media Session (pantalla de bloqueo, notificaciones, teclas multimedia) ----------

function absoluteUrl(url) {
    if (!url) return null;
    try { return new URL(url, document.baseURI).href; } catch (e) { return null; }
}

function setActionHandler(action, handler) {
    try { navigator.mediaSession.setActionHandler(action, handler); } catch (e) { /* acción no soportada */ }
}

/**
 * Título, autor y portada del libro, y las acciones de la sesión multimedia.
 * @param {HTMLAudioElement} audioElement
 * @param {{title: string, artist: string, album: string, artwork: string}} metadata
 */
export function setMediaSession(audioElement, metadata) {
    if (!audioElement || !('mediaSession' in navigator)) return;
    const state = stateOf(audioElement);
    try {
        const art = absoluteUrl(metadata && metadata.artwork);
        navigator.mediaSession.metadata = new MediaMetadata({
            title: (metadata && metadata.title) || '',
            artist: (metadata && metadata.artist) || '',
            album: (metadata && metadata.album) || '',
            artwork: art ? [96, 192, 512].map(size => ({ src: art, sizes: `${size}x${size}` })) : []
        });
    } catch (e) { /* MediaMetadata no disponible */ }

    setActionHandler('play', () => playAudio(audioElement));
    setActionHandler('pause', () => pauseAudio(audioElement));
    setActionHandler('stop', () => pauseAudio(audioElement));
    setActionHandler('seekbackward', details => skipAudio(audioElement, -((details && details.seekOffset) || SKIP_BACK)));
    setActionHandler('seekforward', details => skipAudio(audioElement, (details && details.seekOffset) || SKIP_FORWARD));
    setActionHandler('seekto', details => {
        if (!details || typeof details.seekTime !== 'number') return;
        if (details.fastSeek && typeof audioElement.fastSeek === 'function') audioElement.fastSeek(details.seekTime);
        else audioElement.currentTime = details.seekTime;
        updatePositionState(audioElement, true);
    });
    setActionHandler('previoustrack', () => state.dotNet && state.dotNet.invokeMethodAsync('OnMediaSessionTrack', -1).catch(() => {}));
    setActionHandler('nexttrack', () => state.dotNet && state.dotNet.invokeMethodAsync('OnMediaSessionTrack', 1).catch(() => {}));
    updatePositionState(audioElement, true);
}

// La barra de la pantalla de bloqueo: como mucho una vez por segundo salvo cambios (seek, velocidad, duración)
function updatePositionState(audioElement, force) {
    if (!('mediaSession' in navigator) || typeof navigator.mediaSession.setPositionState !== 'function') return;
    const state = players.get(audioElement);
    if (!state) return;
    const now = Date.now();
    if (!force && now - state.lastPositionState < 1000) return;
    state.lastPositionState = now;
    const duration = audioElement.duration;
    if (!isFinite(duration) || duration <= 0) return;
    try {
        navigator.mediaSession.setPositionState({
            duration: duration,
            playbackRate: audioElement.playbackRate || 1,
            position: Math.min(Math.max(0, audioElement.currentTime), duration)
        });
    } catch (e) { /* valores fuera de rango durante la carga */ }
}

function clearMediaSession() {
    if (!('mediaSession' in navigator)) return;
    ['play', 'pause', 'stop', 'seekbackward', 'seekforward', 'seekto', 'previoustrack', 'nexttrack'].forEach(a => setActionHandler(a, null));
    try { navigator.mediaSession.metadata = null; } catch (e) { }
    try { navigator.mediaSession.playbackState = 'none'; } catch (e) { }
}

// ---------- Atajos de teclado en modo audio ----------
// Espacio: reproducir/pausar; ←/→: −15 s / +30 s. Solo mientras se ve el texto del audio: en modo lectura las
// flechas siguen pasando de página. Se ignoran con el foco en campos, botones o deslizadores (allí la tecla ya hace algo).

function isInteractiveTarget(target) {
    if (!target || !target.closest) return false;
    return !!target.closest('input, textarea, select, button, a[href], [contenteditable=""], [contenteditable="true"], [role="slider"], [role="button"]');
}

export function setAudioKeyboardMode(audioElement, enabled) {
    if (!audioElement) return;
    const state = stateOf(audioElement);
    state.keyboard = !!enabled;
    if (state.keyHandlers) return;

    const onKeyDown = event => {
        if (!state.keyboard || event.ctrlKey || event.metaKey || event.altKey) return;
        if (isInteractiveTarget(event.target)) return;
        if (event.key === ' ' || event.key === 'Spacebar') {
            event.preventDefault();
            togglePlayPause(audioElement);
        } else if (event.key === 'ArrowLeft') {
            event.preventDefault();
            skipAudio(audioElement, -SKIP_BACK);
        } else if (event.key === 'ArrowRight') {
            event.preventDefault();
            skipAudio(audioElement, SKIP_FORWARD);
        }
    };
    // El lector EPUB pasa de página con keyup en el documento: en modo audio el libro está oculto y no debe moverse
    const onKeyUp = event => {
        if (!state.keyboard || isInteractiveTarget(event.target)) return;
        if (event.key === 'ArrowLeft' || event.key === 'ArrowRight' || event.key === ' ') event.stopImmediatePropagation();
    };
    window.addEventListener('keydown', onKeyDown, true);
    window.addEventListener('keyup', onKeyUp, true);
    state.keyHandlers = { onKeyDown, onKeyUp };
}

// ---------- Texto sincronizado ----------
// Blazor pinta las frases una sola vez; el resaltado de la frase activa y el desplazamiento se hacen aquí, sin
// redibujar miles de <span> en cada cambio de frase.

const transcripts = new WeakMap();

export function initTranscript(container, dotNetReference) {
    if (!container || transcripts.has(container)) return;
    const t = { following: true, active: -1, dotNet: dotNetReference, autoScrollUntil: 0 };
    transcripts.set(container, t);

    const stopFollowing = () => {
        if (!t.following) return;
        t.following = false;
        dotNetReference.invokeMethodAsync('OnTranscriptFollowChanged', false).catch(() => {});
    };
    // Gestos del usuario (rueda, dedo, teclas de desplazamiento, arrastrar la barra): deja de seguir la frase
    container.addEventListener('wheel', stopFollowing, { passive: true });
    container.addEventListener('touchmove', stopFollowing, { passive: true });
    container.addEventListener('keydown', e => {
        if (['ArrowUp', 'ArrowDown', 'PageUp', 'PageDown', 'Home', 'End'].includes(e.key)) stopFollowing();
    });
    container.addEventListener('pointerdown', e => {
        // Clic en la barra de desplazamiento (fuera del contenido)
        if (e.target === container && e.offsetX > container.clientWidth) stopFollowing();
    });
    container.addEventListener('scroll', () => {
        // Un desplazamiento que no provocó el seguimiento automático (p. ej. arrastrar la barra) también lo suelta
        if (Date.now() > t.autoScrollUntil && t.following && t.userIntent) stopFollowing();
    }, { passive: true });
    container.addEventListener('pointerdown', () => { t.userIntent = true; });
    container.addEventListener('pointerup', () => { setTimeout(() => { t.userIntent = false; }, 300); });
}

function scrollToIndex(container, t, index, smooth) {
    const el = container.querySelector(`[data-i="${index}"]`);
    if (!el) return;
    t.autoScrollUntil = Date.now() + 900;
    const reduce = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    el.scrollIntoView({ behavior: smooth && !reduce ? 'smooth' : 'auto', block: 'center' });
}

/** Marca la frase activa (índice dentro del texto pintado) y la centra si se sigue el audio. */
export function setActiveSegment(container, index, scroll) {
    if (!container) return;
    const t = transcripts.get(container) || { following: true, active: -1 };
    if (t.active !== index) {
        const previous = container.querySelector('.active-segment');
        if (previous) {
            previous.classList.remove('active-segment');
            previous.removeAttribute('aria-current');
        }
        const el = container.querySelector(`[data-i="${index}"]`);
        if (el) {
            el.classList.add('active-segment');
            el.setAttribute('aria-current', 'true');
        }
        t.active = index;
    }
    if (scroll && t.following && container.offsetParent !== null) scrollToIndex(container, t, index, true);
}

/** "Volver a la frase actual": retoma el seguimiento. */
export function resumeFollow(container) {
    const t = transcripts.get(container);
    if (!t) return;
    t.following = true;
    if (t.active >= 0) scrollToIndex(container, t, t.active, true);
}

/** Al volver a mostrar el texto: centra la frase activa sin animación (si se está siguiendo). */
export function scrollToActiveSegment(container) {
    const root = container || document;
    const t = container ? transcripts.get(container) : null;
    if (t && !t.following) return;
    const activeEl = root.querySelector('.active-segment');
    if (activeEl) {
        if (t) t.autoScrollUntil = Date.now() + 900;
        activeEl.scrollIntoView({ behavior: 'auto', block: 'center' });
    }
}

// ---------- Liberar al salir ----------

export function disposePlayer(audioElement) {
    if (!audioElement) return;
    const state = players.get(audioElement);
    try { audioElement.pause(); } catch (e) { }
    if (state) {
        state.listeners.forEach(off => off());
        state.listeners = [];
        if (state.keyHandlers) {
            window.removeEventListener('keydown', state.keyHandlers.onKeyDown, true);
            window.removeEventListener('keyup', state.keyHandlers.onKeyUp, true);
            state.keyHandlers = null;
        }
        players.delete(audioElement);
    }
    clearMediaSession();
}

/** Libera las URL blob: de la copia offline del libro (IndexedDB) que creó este lector. */
export function releaseOfflineUrls(bookId) {
    try {
        if (window.quimeraIndexedDb && typeof window.quimeraIndexedDb.releaseFileUrls === 'function') {
            window.quimeraIndexedDb.releaseFileUrls(bookId);
        }
    } catch (e) { }
}
