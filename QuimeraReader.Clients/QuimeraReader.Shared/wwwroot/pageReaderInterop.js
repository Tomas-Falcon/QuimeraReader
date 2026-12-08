// Visor de páginas (cómics, manga): gestos, teclado, zoom y medida de las páginas.
// .NET decide qué página se ve; aquí solo se traducen los gestos y se gestiona el zoom (que es puramente visual).
//   OnTap(xFraction)          toque simple (0 = borde izquierdo, 1 = borde derecho)
//   OnSwipe(deltaX)           deslizamiento horizontal sin zoom
//   OnKey(key)                teclas de navegación
//   OnResize(width, height)   cambio de tamaño de la ventana
//   OnPageMeasured(i, w, h)   tamaño natural de una página al cargarse (para detectar páginas dobles)

const TAP_MAX_MS = 300;
const TAP_MAX_MOVE = 10;
const SWIPE_MIN = 50;
const DOUBLE_TAP_MS = 280;
const MAX_ZOOM = 4;

const states = new WeakMap();

export function init(container, dotnet) {
    const stage = container.querySelector('.pr-stage');
    const state = {
        container, stage, dotnet,
        scale: 1, x: 0, y: 0,
        pointers: new Map(),
        start: null, pinch: null, lastTap: 0, tapTimer: null,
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
        state.pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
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
        if (state.scale <= 1 && Math.abs(dx) > SWIPE_MIN && Math.abs(dx) > Math.abs(dy) * 1.5) {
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
        if (!e.ctrlKey) return;
        e.preventDefault();
        const scale = clamp(state.scale * (e.deltaY < 0 ? 1.15 : 1 / 1.15), 1, MAX_ZOOM);
        zoomAround(state, scale, e.clientX, e.clientY, { scale: state.scale, x: state.x, y: state.y, cx: e.clientX, cy: e.clientY });
        if (state.scale <= 1.02) reset(state);
    };

    state.onKey = e => {
        if (e.target instanceof HTMLInputElement || e.target instanceof HTMLTextAreaElement || e.target?.isContentEditable) return;
        const keys = ['ArrowLeft', 'ArrowRight', 'PageUp', 'PageDown', ' ', 'Home', 'End', 'Escape'];
        if (!keys.includes(e.key)) return;
        // En ajuste al ancho, espacio y AvPág primero desplazan la página
        if ((e.key === ' ' || e.key === 'PageDown') && canScrollDown(stage)) return;
        if (e.key === 'PageUp' && stage.scrollTop > 0) return;
        e.preventDefault();
        call('OnKey', e.shiftKey && e.key === ' ' ? 'PageUp' : e.key);
    };

    state.onResize = () => call('OnResize', window.innerWidth, window.innerHeight);

    // Las imágenes avisan de su tamaño al cargarse ('load' no burbujea: se escucha en captura)
    state.onLoad = e => {
        const img = e.target;
        if (!(img instanceof HTMLImageElement) || !img.dataset.page) return;
        call('OnPageMeasured', parseInt(img.dataset.page, 10), img.naturalWidth, img.naturalHeight);
    };

    container.addEventListener('pointerdown', state.onPointerDown);
    container.addEventListener('pointermove', state.onPointerMove, { passive: false });
    container.addEventListener('pointerup', state.onPointerUp);
    container.addEventListener('pointercancel', state.onPointerCancel);
    container.addEventListener('wheel', state.onWheel, { passive: false });
    container.addEventListener('load', state.onLoad, true);
    window.addEventListener('keydown', state.onKey);
    window.addEventListener('resize', state.onResize);

    // Imágenes que ya estaban en caché y se cargaron antes de escuchar
    container.querySelectorAll('img[data-page]').forEach(img => {
        if (img.complete && img.naturalWidth) call('OnPageMeasured', parseInt(img.dataset.page, 10), img.naturalWidth, img.naturalHeight);
    });
    return { width: window.innerWidth, height: window.innerHeight };
}

/** Al cambiar de página: sin zoom y arriba del todo. */
export function resetView(container) {
    const state = states.get(container);
    if (!state) return;
    reset(state);
    state.stage.scrollTop = 0;
    state.stage.scrollLeft = 0;
}

export function zoomBy(container, factor) {
    const state = states.get(container);
    if (!state) return;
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
    container.removeEventListener('pointerdown', state.onPointerDown);
    container.removeEventListener('pointermove', state.onPointerMove);
    container.removeEventListener('pointerup', state.onPointerUp);
    container.removeEventListener('pointercancel', state.onPointerCancel);
    container.removeEventListener('wheel', state.onWheel);
    container.removeEventListener('load', state.onLoad, true);
    window.removeEventListener('keydown', state.onKey);
    window.removeEventListener('resize', state.onResize);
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

function canScrollDown(el) {
    return el.scrollHeight - el.clientHeight - el.scrollTop > 2;
}

function distance(a, b) { return Math.hypot(a.x - b.x, a.y - b.y); }
function clamp(v, min, max) { return Math.min(max, Math.max(min, v)); }
