// Visor de páginas (cómics, manga): gestos, teclado, zoom y medida de las páginas.
// .NET decide qué página se ve; aquí solo se traducen los gestos y se gestiona el zoom (que es puramente visual).
//   OnTap(xFraction)          toque simple (0 = borde izquierdo, 1 = borde derecho)
//   OnSwipe(deltaX)           deslizamiento horizontal sin zoom
//   OnKey(key)                teclas de navegación
//   OnResize(width, height)   cambio de tamaño de la ventana
//   OnPageMeasured(i, w, h)   tamaño natural de una página al cargarse (para detectar páginas dobles y tiras de webtoon)
//   OnScrollPage(first, last) en cascada: página que se está leyendo y última visible
//
// En cascada (setMode 'cascade') las páginas van en una columna que el navegador desplaza solo; aquí se informa de
// qué página se ve, se salta a una página y el zoom cambia el ancho de la columna en vez de ampliar la imagen.

const TAP_MAX_MS = 300;
const MIN_COLUMN = 0.4;
const MAX_COLUMN = 3;
const JUMP_HOLD_MS = 4000;
const TAP_MAX_MOVE = 10;
const SWIPE_MIN = 50;
const DOUBLE_TAP_MS = 280;
const MAX_ZOOM = 4;
// Una página que no llegó (corte de red) se vuelve a pedir sola, cada vez más espaciado
const RETRY_MS = [1000, 2000, 4000, 8000, 15000];

const states = new WeakMap();

export function init(container, dotnet) {
    const stage = container.querySelector('.pr-stage');
    const state = {
        container, stage, dotnet,
        scale: 1, x: 0, y: 0,
        pointers: new Map(),
        start: null, pinch: null, lastTap: 0, tapTimer: null,
        cascade: false, column: 1, jump: null, scrollFrame: 0, first: -1, last: -1,
        fraction: 0, retries: new Map(),
        disposed: false,
    };
    states.set(container, state);

    const call = (method, ...args) => {
        if (!state.disposed) dotnet.invokeMethodAsync(method, ...args).catch(() => { });
    };
    state.call = call;

    state.onPointerDown = e => {
        if (e.pointerType === 'mouse' && e.button !== 0) return;
        if (e.target.closest('.pr-ui')) return; // botones y barras: comportamiento normal
        state.jump = null; // el lector toma el control: no volver a la página del salto
        state.pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
        if (state.cascade && state.pointers.size > 1) { state.start = null; return; } // en cascada no hay pellizco propio
        if (state.pointers.size === 1) {
            state.start = { x: e.clientX, y: e.clientY, t: performance.now(), px: state.x, py: state.y };
        } else if (state.pointers.size === 2) {
            const [a, b] = [...state.pointers.values()];
            state.pinch = { dist: distance(a, b), scale: state.scale, cx: (a.x + b.x) / 2, cy: (a.y + b.y) / 2, x: state.x, y: state.y };
            state.start = null;
        }
    };

    state.onPointerMove = e => {
        if (!state.pointers.has(e.pointerId)) return;
        state.pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
        if (state.pinch && state.pointers.size >= 2) {
            const [a, b] = [...state.pointers.values()];
            const scale = clamp(state.pinch.scale * distance(a, b) / state.pinch.dist, 1, MAX_ZOOM);
            zoomAround(state, scale, state.pinch.cx, state.pinch.cy, state.pinch);
            e.preventDefault();
        } else if (state.start && state.scale > 1) {
            // Con zoom, arrastrar mueve la página
            state.x = state.start.px + (e.clientX - state.start.x);
            state.y = state.start.py + (e.clientY - state.start.y);
            apply(state);
            e.preventDefault();
        }
    };

    state.onPointerUp = e => {
        if (!state.pointers.has(e.pointerId)) return;
        state.pointers.delete(e.pointerId);
        if (state.pinch) {
            if (state.pointers.size === 0) { state.pinch = null; if (state.scale <= 1.02) reset(state); }
            return;
        }
        const start = state.start;
        state.start = null;
        if (!start) return;
        const dx = e.clientX - start.x, dy = e.clientY - start.y;
        const dt = performance.now() - start.t;

        if (Math.abs(dx) < TAP_MAX_MOVE && Math.abs(dy) < TAP_MAX_MOVE && dt < TAP_MAX_MS) {
            if (state.cascade) { call('OnTap', 0.5); return; } // en cascada el toque solo muestra u oculta los controles
            const now = performance.now();
            if (now - state.lastTap < DOUBLE_TAP_MS) {
                // Doble toque: zoom ×2 donde se tocó, o volver a la página entera
                clearTimeout(state.tapTimer);
                state.lastTap = 0;
                if (state.scale > 1) reset(state);
                else zoomAround(state, 2, e.clientX, e.clientY, { scale: 1, x: 0, y: 0, cx: e.clientX, cy: e.clientY });
                return;
            }
            state.lastTap = now;
            const rect = container.getBoundingClientRect();
            const fraction = (e.clientX - rect.left) / Math.max(1, rect.width);
            // Se espera un poco por si es un doble toque; con zoom el toque simple no pasa página
            clearTimeout(state.tapTimer);
            state.tapTimer = setTimeout(() => { if (state.scale <= 1) call('OnTap', fraction); }, DOUBLE_TAP_MS);
            return;
        }
        if (!state.cascade && state.scale <= 1 && Math.abs(dx) > SWIPE_MIN && Math.abs(dx) > Math.abs(dy) * 1.5) {
            call('OnSwipe', dx);
        }
    };

    // El navegador se quedó el gesto (p. ej. desplazamiento vertical en ajuste al ancho): no es un toque
    state.onPointerCancel = e => {
        state.pointers.delete(e.pointerId);
        state.start = null;
        if (state.pointers.size < 2) state.pinch = null;
    };

    state.onWheel = e => {
        // Ctrl + rueda (o el gesto de pellizco del panel táctil): zoom
        state.jump = null;
        if (!e.ctrlKey) return;
        e.preventDefault();
        if (state.cascade) { setColumn(state, state.column * (e.deltaY < 0 ? 1.1 : 1 / 1.1)); return; }
        const scale = clamp(state.scale * (e.deltaY < 0 ? 1.15 : 1 / 1.15), 1, MAX_ZOOM);
        zoomAround(state, scale, e.clientX, e.clientY, { scale: state.scale, x: state.x, y: state.y, cx: e.clientX, cy: e.clientY });
        if (state.scale <= 1.02) reset(state);
    };

    state.onKey = e => {
        if (e.target instanceof HTMLInputElement || e.target instanceof HTMLTextAreaElement || e.target?.isContentEditable) return;
        if (state.cascade) {
            // En cascada las teclas desplazan la columna; Inicio, Fin y Escape los resuelve .NET
            const step = { ArrowDown: 0.15, ArrowUp: -0.15, PageDown: 0.9, PageUp: -0.9, ' ': e.shiftKey ? -0.9 : 0.9 }[e.key];
            if (step !== undefined) {
                e.preventDefault();
                state.jump = null;
                stage.scrollBy({ top: step * stage.clientHeight, behavior: 'smooth' });
            } else if (e.key === 'Home' || e.key === 'End' || e.key === 'Escape') {
                e.preventDefault();
                call('OnKey', e.key);
            }
            return;
        }
        const keys = ['ArrowLeft', 'ArrowRight', 'PageUp', 'PageDown', ' ', 'Home', 'End', 'Escape'];
        if (!keys.includes(e.key)) return;
        // En ajuste al ancho, espacio y AvPág primero desplazan la página
        if ((e.key === ' ' || e.key === 'PageDown') && canScrollDown(stage)) return;
        if (e.key === 'PageUp' && stage.scrollTop > 0) return;
        e.preventDefault();
        call('OnKey', e.shiftKey && e.key === ' ' ? 'PageUp' : e.key);
    };

    state.onResize = () => {
        // En cascada, otro ancho cambia el alto de todas las páginas: sin esto, al girar el teléfono se perdía el punto
        if (state.cascade && state.first >= 0) {
            state.jump = { page: state.first, fraction: state.fraction, until: performance.now() + 1500 };
            placePage(state, state.first, state.fraction);
        }
        call('OnResize', window.innerWidth, window.innerHeight);
    };

    // Las imágenes avisan de su tamaño al cargarse ('load' no burbujea: se escucha en captura)
    state.onLoad = e => {
        const img = e.target;
        if (!(img instanceof HTMLImageElement) || !img.dataset.page) return;
        clearRetry(state, img);
        img.classList.add('is-loaded');
        call('OnPageMeasured', parseInt(img.dataset.page, 10), img.naturalWidth, img.naturalHeight);
        // Al cargarse páginas por encima del salto la columna crece: se vuelve a dejar la página pedida arriba
        if (state.cascade && state.jump) {
            if (performance.now() > state.jump.until) state.jump = null;
            else placePage(state, state.jump.page, state.jump.fraction);
        }
    };

    state.onError = e => {
        if (e.target instanceof HTMLImageElement && e.target.dataset.page) scheduleRetry(state, e.target);
    };
    state.onOnline = () => retryPages(container);

    state.onScroll = () => {
        if (!state.cascade || state.scrollFrame) return;
        state.scrollFrame = requestAnimationFrame(() => { state.scrollFrame = 0; reportScroll(state); });
    };

    container.addEventListener('pointerdown', state.onPointerDown);
    container.addEventListener('pointermove', state.onPointerMove, { passive: false });
    container.addEventListener('pointerup', state.onPointerUp);
    container.addEventListener('pointercancel', state.onPointerCancel);
    container.addEventListener('wheel', state.onWheel, { passive: false });
    container.addEventListener('load', state.onLoad, true);
    container.addEventListener('error', state.onError, true);
    window.addEventListener('online', state.onOnline);
    stage.addEventListener('scroll', state.onScroll, { passive: true });
    window.addEventListener('keydown', state.onKey);
    window.addEventListener('resize', state.onResize);
    // Al volver a la app: ¿se siguió leyendo en otro dispositivo? Al irse: guardar ya (el sistema puede cerrarla)
    state.onVisibility = () => call(document.visibilityState === 'visible' ? 'OnPageVisible' : 'OnPageHidden');
    document.addEventListener('visibilitychange', state.onVisibility);

    // Imágenes que ya estaban en caché y se cargaron antes de escuchar
    container.querySelectorAll('img[data-page]').forEach(img => {
        if (img.complete && img.naturalWidth) img.classList.add('is-loaded');
        else if (img.complete) scheduleRetry(state, img); // falló antes de escuchar
        if (img.complete && img.naturalWidth) call('OnPageMeasured', parseInt(img.dataset.page, 10), img.naturalWidth, img.naturalHeight);
    });
    return { width: window.innerWidth, height: window.innerHeight };
}

function clearRetry(state, img) {
    const retry = state.retries.get(img);
    if (retry) clearTimeout(retry.timer);
    state.retries.delete(img);
    img.classList.remove('is-failed');
}

function reload(img) {
    const src = img.getAttribute('src');
    if (!src) return;
    img.removeAttribute('src');
    img.setAttribute('src', src);
}

function scheduleRetry(state, img) {
    if (state.disposed) return;
    // Las imágenes de páginas que ya no están en pantalla no se siguen pidiendo
    for (const [other, r] of state.retries) if (!other.isConnected) { clearTimeout(r.timer); state.retries.delete(other); }
    const retry = state.retries.get(img) || { count: 0, timer: null };
    clearTimeout(retry.timer);
    img.classList.add('is-failed');
    const delay = RETRY_MS[Math.min(retry.count, RETRY_MS.length - 1)];
    retry.count++;
    retry.timer = setTimeout(() => { if (!state.disposed && img.isConnected) reload(img); }, delay);
    state.retries.set(img, retry);
}

/** Vuelve la conexión: se piden ya las páginas que fallaron, sin esperar a su reintento. */
export function retryPages(container) {
    const state = states.get(container);
    if (!state) return;
    for (const [img, retry] of state.retries) {
        clearTimeout(retry.timer);
        retry.count = 0;
        if (img.isConnected) reload(img);
        else state.retries.delete(img);
    }
}

/** Al cambiar de página: sin zoom y arriba del todo. */
export function resetView(container) {
    const state = states.get(container);
    if (!state) return;
    reset(state);
    state.stage.scrollTop = 0;
    state.stage.scrollLeft = 0;
}

/**
 * Cambia entre página a página ('paged') y cascada ('cascade'). En cascada deja <page> arriba de la pantalla.
 * Se llama después de que Blazor pinte la nueva forma.
 */
export function setMode(container, mode, page) {
    const state = states.get(container);
    if (!state) return;
    state.cascade = mode === 'cascade';
    reset(state);
    state.first = state.last = -1;
    state.stage.querySelectorAll('img[data-page]').forEach(img => { if (img.complete && img.naturalWidth) img.classList.add('is-loaded'); });
    if (state.cascade) {
        container.style.setProperty('--pr-column', state.column);
        scrollToPage(container, page);
    } else {
        state.jump = null;
        state.stage.scrollTop = 0;
    }
}

/** En cascada: lleva la página <page> arriba de la pantalla (y la mantiene mientras cargan las de encima). */
export function scrollToPage(container, page) {
    const state = states.get(container);
    if (!state || !state.cascade) return;
    state.jump = { page, until: performance.now() + JUMP_HOLD_MS };
    placePage(state, page);
}

export function zoomBy(container, factor) {
    const state = states.get(container);
    if (!state) return;
    if (state.cascade) { setColumn(state, state.column * factor); return; }
    const rect = state.stage.getBoundingClientRect();
    const cx = rect.left + rect.width / 2, cy = rect.top + rect.height / 2;
    const scale = clamp(state.scale * factor, 1, MAX_ZOOM);
    zoomAround(state, scale, cx, cy, { scale: state.scale, x: state.x, y: state.y, cx, cy });
    if (state.scale <= 1.02) reset(state);
}

export function readPreference(key) {
    try { return localStorage.getItem(key); } catch { return null; }
}

export function writePreference(key, value) {
    try { value == null ? localStorage.removeItem(key) : localStorage.setItem(key, value); } catch { /* modo privado */ }
}

export function dispose(container) {
    const state = states.get(container);
    if (!state) return;
    state.disposed = true;
    clearTimeout(state.tapTimer);
    cancelAnimationFrame(state.scrollFrame);
    state.retries.forEach(r => clearTimeout(r.timer));
    state.retries.clear();
    container.removeEventListener('error', state.onError, true);
    window.removeEventListener('online', state.onOnline);
    state.stage.removeEventListener('scroll', state.onScroll);
    container.removeEventListener('pointerdown', state.onPointerDown);
    container.removeEventListener('pointermove', state.onPointerMove);
    container.removeEventListener('pointerup', state.onPointerUp);
    container.removeEventListener('pointercancel', state.onPointerCancel);
    container.removeEventListener('wheel', state.onWheel);
    container.removeEventListener('load', state.onLoad, true);
    window.removeEventListener('keydown', state.onKey);
    window.removeEventListener('resize', state.onResize);
    document.removeEventListener('visibilitychange', state.onVisibility);
    states.delete(container);
}

function zoomAround(state, scale, cx, cy, from) {
    // El punto bajo los dedos (cx, cy) se queda quieto mientras cambia la escala
    const rect = state.stage.getBoundingClientRect();
    const ox = from.cx - rect.left - rect.width / 2;
    const oy = from.cy - rect.top - rect.height / 2;
    const k = scale / from.scale;
    state.scale = scale;
    state.x = ox - (ox - from.x) * k + (cx - from.cx);
    state.y = oy - (oy - from.y) * k + (cy - from.cy);
    apply(state);
}

function reset(state) {
    state.scale = 1; state.x = 0; state.y = 0;
    apply(state);
}

function apply(state) {
    const spread = state.stage.querySelector('.pr-spread');
    if (!spread) return;
    spread.style.transform = state.scale > 1 ? `translate(${state.x}px, ${state.y}px) scale(${state.scale})` : '';
    state.container.classList.toggle('is-zoomed', state.scale > 1);
}

function cascadePages(state) {
    return state.stage.querySelectorAll('.pr-strip img[data-page]');
}

function placePage(state, page, fraction = 0) {
    const img = state.stage.querySelector(`.pr-strip img[data-page="${page}"]`);
    if (!img) return;
    // La columna es hija directa del escenario (posicionado): offsetTop ya es la distancia desde arriba del todo.
    // Se descuenta el hueco de arriba de la columna para que la página no quede bajo la barra.
    const pad = parseFloat(getComputedStyle(img.parentElement).paddingTop) || 0;
    // fraction: punto de la página que se estaba leyendo (a la altura del primer tercio de la pantalla)
    state.stage.scrollTop = fraction > 0
        ? Math.max(0, img.offsetTop + fraction * img.offsetHeight - state.stage.clientHeight * 0.3)
        : page <= 0 ? 0 : Math.max(0, img.offsetTop - pad);
    reportScroll(state);
}

/** Página en la que se está leyendo (la que cruza el primer tercio de la pantalla) y última visible. */
function reportScroll(state) {
    const pages = cascadePages(state);
    if (pages.length === 0) return;
    const rect = state.stage.getBoundingClientRect();
    const first = pageAt(pages, rect.top + rect.height * 0.3);
    const last = state.stage.scrollTop + state.stage.clientHeight >= state.stage.scrollHeight - 2
        ? pages.length - 1
        : pageAt(pages, rect.bottom - 1);
    const box = pages[first].getBoundingClientRect();
    if (box.height > 0) state.fraction = clamp((rect.top + rect.height * 0.3 - box.top) / box.height, 0, 1);
    if (first === state.first && last === state.last) return;
    state.first = first;
    state.last = last;
    state.call('OnScrollPage', first, Math.max(first, last));
}

/** Búsqueda binaria de la página que ocupa la altura <y> (coordenadas de pantalla). */
function pageAt(pages, y) {
    let lo = 0, hi = pages.length - 1;
    while (lo < hi) {
        const mid = (lo + hi + 1) >> 1;
        if (pages[mid].getBoundingClientRect().top <= y) lo = mid;
        else hi = mid - 1;
    }
    return lo;
}

function setColumn(state, column) {
    state.column = clamp(column, MIN_COLUMN, MAX_COLUMN);
    state.container.style.setProperty('--pr-column', state.column);
    // Cambiar el ancho cambia el alto de todo: se vuelve a la página que se estaba leyendo
    if (state.first >= 0) placePage(state, state.first);
}

function canScrollDown(el) {
    return el.scrollHeight - el.clientHeight - el.scrollTop > 2;
}

function distance(a, b) { return Math.hypot(a.x - b.x, a.y - b.y); }
function clamp(v, min, max) { return Math.min(max, Math.max(min, v)); }
