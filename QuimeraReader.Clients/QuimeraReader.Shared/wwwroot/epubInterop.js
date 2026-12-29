export async function initializeEpubFromStream(elementId, streamRef, dotNetRef, lastCfi, epubLocationsCache, initialPercentage, initialTheme, initialFontSize, layoutPrefs) {
    var arrayBuffer = await streamRef.arrayBuffer();
    var book = ePub(arrayBuffer);
    initializeEpubCommon(elementId, book, dotNetRef, lastCfi, epubLocationsCache, initialPercentage, initialTheme, initialFontSize, layoutPrefs);
}

// Descarga anticipada del EPUB: se lanza mientras se piden los datos del libro, así la descarga (el paso más lento
// en frío) no espera a que terminen las llamadas a la API. initializeEpub la reutiliza si la URL coincide.
export function prefetchEpub(epubUrl) {
    try {
        if (!epubUrl) return;
        if (window._epubPrefetch && window._epubPrefetch.url === epubUrl) return;
        var promise = fetch(epubUrl).then(function (response) {
            if (!response.ok) throw new Error(`HTTP ${response.status}`);
            return response.arrayBuffer();
        });
        promise.catch(function () {}); // sin "unhandled rejection" si nadie la llega a usar (p. ej. libro sin EPUB)
        window._epubPrefetch = { url: epubUrl, promise: promise };
    } catch (e) {}
}

function takePrefetchedEpub(epubUrl) {
    var prefetch = window._epubPrefetch;
    window._epubPrefetch = null;
    if (prefetch && prefetch.url === epubUrl) return prefetch.promise;
    return null;
}

export async function initializeEpub(elementId, epubUrl, dotNetRef, lastCfi, epubLocationsCache, initialPercentage, initialTheme, initialFontSize, layoutPrefs) {
    try {
        var arrayBuffer = null;
        var prefetched = takePrefetchedEpub(epubUrl);
        if (prefetched) {
            try { arrayBuffer = await prefetched; } catch (e) { arrayBuffer = null; }
        }
        if (!arrayBuffer) {
            var response = await fetch(epubUrl);
            if (!response.ok) {
                throw new Error(`Error HTTP al descargar EPUB (${response.status} ${response.statusText})`);
            }
            arrayBuffer = await response.arrayBuffer();
        }
        var book = ePub(arrayBuffer);
        initializeEpubCommon(elementId, book, dotNetRef, lastCfi, epubLocationsCache, initialPercentage, initialTheme, initialFontSize, layoutPrefs);
    } catch (err) {
        // Pasar la URL a epub.js volvía a pedir el mismo archivo y, sin conexión, la pantalla de carga no terminaba nunca
        console.error("Error al inicializar EPUB desde URL:", err);
        if (dotNetRef) dotNetRef.invokeMethodAsync("OnEpubLoadFailed", (err && err.message) || String(err)).catch(e => {});
    }
}

function getUnderlineColorForTheme(color, theme) {
    if (color && color.length > 0) return color;
    if (theme === "light") return "#1e293b";
    if (theme === "sepia") return "#5f4b32";
    return "#38bdf8";
}

function normalizeComparable(str) {
    if (!str) return "";
    return str.toLowerCase()
        .normalize("NFD").replace(/[\u0300-\u036f]/g, "")
        .replace(/[^a-z0-9]/gi, "")
        .trim();
}

// Texto comparable de todo el capítulo con, para cada carácter, el nodo de texto y el desplazamiento de origen.
// Permite encontrar un segmento aunque cruce párrafos y acotar el resaltado exactamente a él.
function buildComparableIndex(doc) {
    var chars = [];
    var nodes = [];
    var offsets = [];
    var walker = doc.createTreeWalker(doc.body, NodeFilter.SHOW_TEXT, null, false);
    var node;
    while ((node = walker.nextNode())) {
        var parentTag = node.parentElement ? node.parentElement.tagName : "";
        if (parentTag === "SCRIPT" || parentTag === "STYLE") continue;
        var raw = node.nodeValue || "";
        for (var i = 0; i < raw.length; i++) {
            var ch = raw[i];
            var norm = (ch >= "a" && ch <= "z") || (ch >= "0" && ch <= "9") ? ch : normalizeComparable(ch);
            for (var j = 0; j < norm.length; j++) {
                chars.push(norm[j]);
                nodes.push(node);
                offsets.push(i);
            }
        }
    }
    return { text: chars.join(""), nodes: nodes, offsets: offsets };
}

// Primera aparición a partir de preferFrom; si no hay ninguna después, la última anterior
function pickOccurrence(text, needle, preferFrom) {
    var at = text.indexOf(needle);
    if (at < 0 || preferFrom <= 0) return at;
    var lastBefore = at;
    while (at >= 0) {
        if (at >= preferFrom) return at;
        lastBefore = at;
        at = text.indexOf(needle, at + 1);
    }
    return lastBefore;
}

// Busca el segmento en el capítulo: entero, o por su comienzo o su final cuando la transcripción de Whisper no coincide
// del todo con el libro. Si aparece varias veces se prefiere la aparición a partir de la página visible.
function findSegmentInIndex(index, searchStr, preferFrom) {
    var text = index.text;
    if (text.length === 0) return null;

    var start = pickOccurrence(text, searchStr, preferFrom);
    var end = start + searchStr.length;
    if (start < 0) {
        var probeLen = Math.min(28, searchStr.length);
        if (probeLen < 10) return null;
        var prefixAt = pickOccurrence(text, searchStr.substring(0, probeLen), preferFrom);
        if (prefixAt >= 0) {
            start = prefixAt;
            end = Math.min(text.length, prefixAt + searchStr.length);
        } else {
            var suffixAt = pickOccurrence(text, searchStr.substring(searchStr.length - probeLen), preferFrom);
            if (suffixAt < 0) return null;
            end = suffixAt + probeLen;
            start = Math.max(0, end - searchStr.length);
        }
    }

    return {
        start: start,
        end: end,
        startNode: index.nodes[start],
        startOffset: index.offsets[start],
        endNode: index.nodes[end - 1],
        endOffset: index.offsets[end - 1] + 1
    };
}

// Posición en el índice del primer carácter de la página visible (0 si no se puede saber)
function getVisibleStartIndex(content, index) {
    try {
        var loc = window.epubRendition.currentLocation();
        var startCfi = loc && loc.start && loc.start.cfi;
        if (!startCfi) return 0;
        var range = content.range(startCfi);
        if (!range) return 0;
        var startNode = range.startContainer;
        var lastNode = null;
        var nodeFollows = false;
        for (var i = 0; i < index.nodes.length; i++) {
            var n = index.nodes[i];
            if (n === startNode) {
                if (index.offsets[i] >= range.startOffset) return i;
                continue;
            }
            if (n !== lastNode) {
                lastNode = n;
                nodeFollows = (startNode.compareDocumentPosition(n) & 4) !== 0; // DOCUMENT_POSITION_FOLLOWING
            }
            if (nodeFollows) return i;
        }
    } catch (e) {}
    return 0;
}

// Si el comienzo del rango cae en la página visible. El iframe de epub.js mide lo que todas las columnas del capítulo
// (miles de px en modo paginado), así que se mide contra el contenedor que se desplaza, no contra el propio iframe.
function isRangeStartVisible(content, range) {
    try {
        var rects = range.getClientRects();
        var rect = rects.length > 0 ? rects[0] : range.getBoundingClientRect();
        var frame = content.window.frameElement;
        var container = window.epubRendition.manager && window.epubRendition.manager.container;
        if (!frame || !container) return true;
        var frameBox = frame.getBoundingClientRect();
        var box = container.getBoundingClientRect();
        var x = frameBox.left + rect.left + 1;
        var y = frameBox.top + rect.top + 1;
        return x >= box.left && x < box.right && y >= box.top && y < box.bottom;
    } catch (e) {
        return true;
    }
}

/// Colores de cada tema de lectura (texto del libro y fondo del visor). Deben coincidir con .reader-theme-* de app.css.
// El oscuro no es negro puro con blanco puro: deslumbra menos en lecturas largas.
const READER_THEMES = {
    dark: { background: "#121212", color: "#d4d4d8" },
    light: { background: "#ffffff", color: "#1f2328" },
    sepia: { background: "#fbf0d9", color: "#5f4b32" }
};

function applyReaderTheme(rendition, themeName) {
    var theme = READER_THEMES[themeName] || READER_THEMES.dark;
    rendition.themes.override("color", theme.color, true);
    rendition.themes.override("background", theme.background, true);
    // El contenedor que rodea al iframe también, para que no asome otro color en los márgenes
    var host = window._epubElementId ? document.getElementById(window._epubElementId) : null;
    if (host) host.style.background = theme.background;
    if (host && host.parentElement) host.parentElement.style.background = theme.background;
    try { rendition.getContents().forEach(applyThemeExtras); } catch (e) {}
}

// ---------- Maquetación: ancho de columna, dos páginas y tipografía ----------

// Ancho de línea objetivo (caracteres) y margen total entre columnas (px) para cada opción de "Ancho de columna"
const READER_MEASURES = {
    narrow: { ch: 55, gap: 64 },
    medium: { ch: 66, gap: 48 },
    wide: { ch: 80, gap: 32 }
};

const DEFAULT_LAYOUT_PREFS = {
    fontSize: 100,
    lineHeight: 1.6,
    measure: "medium",
    align: "original",   // "original" | "justify" | "left"
    hyphens: true,
    spread: "auto"       // "auto" (dos páginas si caben) | "none"
};

function getLayoutPrefs() {
    if (!window._epubLayoutPrefs) window._epubLayoutPrefs = Object.assign({}, DEFAULT_LAYOUT_PREFS);
    return window._epubLayoutPrefs;
}

function mergeLayoutPrefs(prefs) {
    var current = getLayoutPrefs();
    if (!prefs) return current;
    if (typeof prefs.fontSize === "number" && prefs.fontSize > 0) current.fontSize = prefs.fontSize;
    if (typeof prefs.lineHeight === "number" && prefs.lineHeight >= 1 && prefs.lineHeight <= 2.5) current.lineHeight = prefs.lineHeight;
    if (prefs.measure && READER_MEASURES[prefs.measure]) current.measure = prefs.measure;
    if (prefs.align === "original" || prefs.align === "justify" || prefs.align === "left") current.align = prefs.align;
    if (typeof prefs.hyphens === "boolean") current.hyphens = prefs.hyphens;
    if (prefs.spread === "auto" || prefs.spread === "none") current.spread = prefs.spread;
    return current;
}

function isFixedLayoutBook() {
    try {
        var book = window.epubBook;
        return !!(book && book.packaging && book.packaging.metadata && book.packaging.metadata.layout === "pre-paginated");
    } catch (e) { return false; }
}

// Calcula el ancho del visor para que la línea tenga ~55/66/80 caracteres (a la letra elegida) y si caben dos páginas.
// Con epub.js en modo paginado: una página = ancho - gap; en doble página, cada una = ancho/2 - gap.
function computeLayout() {
    var host = window._epubElementId ? document.getElementById(window._epubElementId) : null;
    if (!host || !host.parentElement) return null;
    var avail = host.parentElement.clientWidth;
    if (!avail || avail <= 0) return null; // oculto (vista de audiolibro): se recalcula al volver a mostrarse

    var prefs = getLayoutPrefs();
    if (isFixedLayoutBook()) {
        return { width: avail, gap: undefined, spreadMode: "auto", minSpreadWidth: 800 };
    }
    var measure = READER_MEASURES[prefs.measure] || READER_MEASURES.medium;
    var fontPx = 16 * ((prefs.fontSize || 100) / 100);
    // ~0,52 em de ancho medio por carácter en texto corrido
    var textPx = Math.round(measure.ch * fontPx * 0.52);
    var gap = measure.gap;
    var singleWidth = textPx + gap;
    var spreadWidth = 2 * (textPx + gap);
    // Móvil apaisado (poca altura): una sola columna a lo ancho deja líneas larguísimas y 1-2 líneas por pantalla;
    // a dos páginas se lee como un libro abierto
    var shortLandscape = window.innerHeight <= 500 && window.innerWidth > window.innerHeight && avail >= 640;
    if (prefs.spread !== "none" && shortLandscape && avail < spreadWidth) {
        spreadWidth = avail;
    }
    var useSpread = prefs.spread !== "none" && avail >= spreadWidth;
    var width = useSpread ? spreadWidth : Math.min(avail, singleWidth);
    return {
        width: Math.floor(width),
        gap: gap,
        spreadMode: prefs.spread === "none" ? "none" : "auto",
        // epub.js pasa a dos páginas cuando el visor mide al menos esto: solo ocurre si el visor recibe el ancho doble
        minSpreadWidth: Math.floor(spreadWidth)
    };
}

function applyHostWidth(layout) {
    var host = window._epubElementId ? document.getElementById(window._epubElementId) : null;
    if (!host || !layout) return;
    host.style.width = layout.width + "px";
    host.style.maxWidth = "100%";
    host.style.marginLeft = "auto";
    host.style.marginRight = "auto";
    host.style.flex = "1 1 auto";
}

function getCurrentStartCfi() {
    try {
        var r = window.epubRendition;
        if (!r) return null;
        // El punto que se está leyendo, no el principio de la página que haya quedado tras recolocar el texto: si no,
        // cada giro del teléfono retrocedía un poco más
        if (window._epubHold && window._epubHold.cfi) return window._epubHold.cfi;
        if (window._epubStableCfi) return window._epubStableCfi;
        var loc = r.currentLocation();
        if (loc && loc.start && loc.start.cfi) return loc.start.cfi;
        if (r.location && r.location.start) return r.location.start.cfi;
    } catch (e) {}
    return null;
}

// Mientras cambia el tamaño (girar el teléfono, abrir el reproductor) epub.js recoloca el texto varias veces y a menudo
// se queda una página antes. Se fija el punto que se leía, se ignoran las posiciones intermedias (no son del usuario ni
// deben guardarse) y, cuando la maquetación se asienta, se vuelve exactamente a él.
const HOLD_SETTLE_MS = 700;

function holdPosition(cfi) {
    var hold = window._epubHold;
    if (!hold) hold = window._epubHold = { cfi: cfi || getCurrentStartCfi(), timer: null };
    else if (cfi) hold.cfi = cfi;
    clearTimeout(hold.timer);
    hold.timer = setTimeout(async function () {
        var released = function () { return window._epubHold !== hold; };
        var r = window.epubRendition;
        if (released() || !r) return;
        try { if (hold.cfi) await displayExactCfi(r, hold.cfi, released); } catch (e) {}
        if (released()) return;
        window._epubHold = null;
        window._epubStableCfi = hold.cfi || null;
        window._epubAnchored = !!hold.cfi;
        if (window._epubReportHeld) window._epubReportHeld(hold.cfi);
    }, HOLD_SETTLE_MS);
}

// Guarda el punto que se lee. Mientras el anterior siga a la vista tras un giro, sigue siendo ese: en apaisado la página
// empieza antes y, si se tomara ese principio, al volver a vertical se retrocedía una página. Devuelve si se mantuvo.
function noteReadingPoint(r) {
    if (window._epubHold || window.epubRendition !== r) return false;
    if (window._epubAnchored && window._epubStableCfi && cfiPlacement(r, window._epubStableCfi) === 0) return true;
    window._epubAnchored = false;
    try {
        var loc = r.currentLocation();
        window._epubStableCfi = (loc && loc.start && loc.start.cfi) || null;
    } catch (e) { window._epubStableCfi = null; }
    return false;
}

// El usuario (o el audio) va a otro sitio: ya no se vuelve al punto anterior
function releaseHold() {
    if (window._epubHold) clearTimeout(window._epubHold.timer);
    window._epubHold = null;
}

// Recalcula la maquetación. Con force se vuelve a pintar aunque el tamaño no cambie (otro margen, dos páginas o letra)
// y se vuelve al mismo punto del libro (cfi), no a la misma página.
function applyLayout(force, cfi) {
    var r = window.epubRendition;
    var layout = computeLayout();
    if (!r || !layout) return;
    var anchor = cfi || getCurrentStartCfi() || undefined;
    if (r.location) holdPosition(anchor);
    applyHostWidth(layout);
    try {
        if (typeof layout.gap === "number") {
            r.settings.gap = layout.gap;
            if (r.manager && r.manager.settings) r.manager.settings.gap = layout.gap;
        }
        r.settings.minSpreadWidth = layout.minSpreadWidth;
        if (r._layout) {
            r.spread(layout.spreadMode, layout.minSpreadWidth);
        } else {
            r.settings.spread = layout.spreadMode;
        }
        if (r.manager) {
            if (force) r.manager._stageSize = undefined;
            r.resize(undefined, undefined, anchor);
        }
    } catch (e) {
        console.error("Error applying reader layout:", e);
    }
}

// Muestra un CFI y se asegura de que quede a la vista. epub.js a veces se queda una página antes cuando el CFI cae justo
// al principio de una página (o de la segunda columna): el texto guardado quedaba en la página siguiente y, al volver,
// parecía que se había perdido una página. Si el CFI está después del final de lo visible, se avanza una.
// Al saltar a otro capítulo es peor: las fuentes y el interlineado del lector se aplican después de calcular la página
// y el texto se recoloca, así que epub.js se quedaba al principio del capítulo. Se espera a que la maquetación se asiente
// y se corrige hasta que el CFI quede a la vista.
// Con densidad de pantalla fraccionaria (2,75 en muchos móviles) scrollLeft vuelve redondeado (393,09 en vez de 393).
// epub.js lo compara tal cual: creía que el capítulo había terminado una página antes y saltaba al siguiente sin
// enseñar la última. Aquí se cuenta en páginas enteras, que además no arrastran el error de una a otra.
function pagedScroll(manager) {
    try {
        var delta = manager.layout && manager.layout.delta;
        if (!manager.isPaginated || manager.settings.axis !== "horizontal" || manager.settings.fullsize) return null;
        if (manager.settings.direction === "rtl" || !(delta > 0) || !manager.views || !manager.views.length) return null;
        return {
            delta: delta,
            current: Math.round(manager.container.scrollLeft / delta),
            total: Math.round(manager.container.scrollWidth / delta)
        };
    } catch (e) {
        return null;
    }
}

function turnWholePages(manager) {
    if (!manager || manager._qrWholePages) return;
    manager._qrWholePages = true;
    var next = manager.next, prev = manager.prev;
    var goTo = function (page, delta) {
        manager.scrollTo(page * delta, 0, true);
        manager.scrollLeft = manager.container.scrollLeft;
    };
    manager.next = function () {
        var at = pagedScroll(manager);
        if (at && at.current + 1 < at.total) return goTo(at.current + 1, at.delta);
        return next.apply(manager, arguments);
    };
    manager.prev = function () {
        var at = pagedScroll(manager);
        if (at && at.current > 0) return goTo(at.current - 1, at.delta);
        if (at) manager.container.scrollLeft = 0;
        return prev.apply(manager, arguments);
    };
}

async function displayExactCfi(r, cfi, cancelled) {
    var next = r._qrNext || r.next.bind(r), prev = r._qrPrev || r.prev.bind(r);
    var moved = 0;
    await r.display(cfi);
    for (var attempt = 0; attempt < 5; attempt++) {
        await waitForLayout(r);
        if (cancelled && cancelled()) return;
        var where = cfiPlacement(r, cfi);
        if (where === 0 || where === null) return;
        // El punto cae justo entre dos páginas (final de un texto): vale la segunda, sin ir y venir entre ellas
        if (moved > 0 && where < 0) return;
        if (moved < 0 && where > 0) { await next(); return; }
        if (attempt < 2) { await r.display(cfi); continue; }
        moved = where;
        if (where > 0) await next();
        else await prev();
    }
}

// -1: el CFI está antes de lo visible, 0: se ve, 1: está después; null si no se puede saber
function cfiPlacement(r, cfi) {
    try {
        var loc = r.currentLocation();
        if (!loc || !loc.start || !loc.end || typeof ePub === "undefined" || !ePub.CFI) return null;
        var cmp = new ePub.CFI();
        if (cmp.compare(cfi, loc.start.cfi) < 0) return -1;
        if (cmp.compare(cfi, loc.end.cfi) > 0) return 1;
        return 0;
    } catch (e) {
        return null;
    }
}

// Espera a las fuentes del capítulo visible y a que el navegador pinte la nueva maquetación
async function waitForLayout(r) {
    try {
        var fonts = (r.getContents() || []).map(function (c) {
            return c && c.document && c.document.fonts ? c.document.fonts.ready : null;
        }).filter(Boolean);
        if (fonts.length) {
            await Promise.race([Promise.all(fonts), new Promise(function (ok) { setTimeout(ok, 1500); })]);
        }
    } catch (e) {}
    await new Promise(function (ok) { requestAnimationFrame(function () { requestAnimationFrame(ok); }); });
    await new Promise(function (ok) { setTimeout(ok, 150); });
}

// Ejecuta un cambio que recoloca el texto (interlineado, alineación...) y vuelve al mismo punto del libro
function keepPosition(change, delay) {
    var r = window.epubRendition;
    var cfi = getCurrentStartCfi();
    change();
    if (r && cfi) {
        setTimeout(function () {
            displayExactCfi(r, cfi).catch(function () {});
        }, delay || 120);
    }
}

// Interlineado, guionado y alineación inyectados en cada capítulo (la hoja del libro suele fijarlos con más prioridad)
function applyTypography(contents) {
    var doc = contents && contents.document;
    if (!doc || !doc.head) return;
    var prefs = getLayoutPrefs();
    var style = doc.getElementById("qr-typography");
    if (!style) {
        style = doc.createElement("style");
        style.id = "qr-typography";
        doc.head.appendChild(style);
    }
    var lh = prefs.lineHeight || 1.6;
    // Guionado (activado por defecto): en una columna estrecha y justificada, sin guiones una palabra larga deja huecos
    // enormes entre las demás. Se permite además partir las palabras que aun así no caben.
    var hyph = prefs.hyphens ? "auto" : "manual";
    style.textContent =
        "html, body, body p, body div, body li, body blockquote, body dd, body dt, body td { line-height: " + lh + " !important; }" +
        "body h1, body h2, body h3, body h4, body h5, body h6 { line-height: 1.3 !important; }" +
        "body, body p, body li, body blockquote, body dd { -webkit-hyphens: " + hyph + " !important; hyphens: " + hyph + " !important; overflow-wrap: break-word; }";

    // El guionado necesita saber el idioma del capítulo (si el libro no lo marca se toma el de sus metadatos)
    var root = doc.documentElement;
    if (prefs.hyphens && root && !root.getAttribute("lang") && !root.getAttribute("xml:lang")) {
        try {
            var lang = window.epubBook && window.epubBook.packaging && window.epubBook.packaging.metadata && window.epubBook.packaging.metadata.language;
            if (lang) doc.documentElement.setAttribute("lang", lang);
        } catch (e) {}
    }

    // Alineación: solo en párrafos alineados a la izquierda o justificados (los centrados, p. ej. separadores de escena,
    // se respetan). La alineación original se mide una vez y se guarda en el propio párrafo.
    var paragraphs = doc.querySelectorAll("body p");
    for (var i = 0; i < paragraphs.length; i++) {
        var el = paragraphs[i];
        var eligible = el.getAttribute("data-qr-align");
        if (eligible === null) {
            var computed = "";
            try { computed = (contents.window.getComputedStyle(el).textAlign || "").toLowerCase(); } catch (e) {}
            eligible = (computed === "" || computed === "left" || computed === "start" || computed === "justify") ? "1" : "0";
            el.setAttribute("data-qr-align", eligible);
        }
        if (eligible !== "1") continue;
        if (prefs.align === "justify" || prefs.align === "left") el.style.setProperty("text-align", prefs.align, "important");
        else el.style.removeProperty("text-align");
    }
}

// Ajustes que dependen del tema dentro del libro: en oscuro las imágenes blancas se atenúan (sin invertirlas)
function applyThemeExtras(contents) {
    var doc = contents && contents.document;
    if (!doc || !doc.head) return;
    var style = doc.getElementById("qr-theme-extras");
    if (!style) {
        style = doc.createElement("style");
        style.id = "qr-theme-extras";
        doc.head.appendChild(style);
    }
    style.textContent = window._epubCurrentTheme === "dark"
        ? "img, svg image, image { filter: brightness(0.82) contrast(1.05); }"
        : "";
}

// La selección se vació (toque fuera, deslizar...): avisar para cerrar la cápsula de selección
function watchSelection(contents) {
    var doc = contents && contents.document;
    if (!doc || doc._qrSelectionWatch) return;
    doc._qrSelectionWatch = true;
    var timer = null;
    doc.addEventListener("selectionchange", function () {
        if (!window._qrSelectionUiOpen) return;
        clearTimeout(timer);
        timer = setTimeout(function () {
            try {
                var sel = contents.window.getSelection();
                if (Date.now() < (window._qrPillInteractUntil || 0)) return;
                if (!sel || sel.isCollapsed || sel.toString().trim().length === 0) {
                    notifySelectionCleared();
                }
            } catch (e) {}
        }, 250);
    });
}

function notifySelectionCleared() {
    if (!window._qrSelectionUiOpen) return;
    window._qrSelectionUiOpen = false;
    if (window.epubDotNetRef) window.epubDotNetRef.invokeMethodAsync("OnEpubSelectionCleared").catch(e => {});
}

function initializeEpubCommon(elementId, book, dotNetRef, lastCfi, epubLocationsCache, initialPercentage, initialTheme, initialFontSize, layoutPrefs) {
    window._epubLocationsReady = false;
    // Abrir no es leer: hasta que el usuario pase de página (o el karaoke lo haga al sonar el audio) las
    // reubicaciones son solo de posicionamiento y no deben guardarse como progreso
    window._epubUserNavigated = false;
    releaseHold();
    window._epubStableCfi = null;
    window._epubAnchored = false;
    window._karaokeAt = null;
    window._epubCurrentTheme = initialTheme || "dark";
    window._epubAnnotationsList = [];
    window._lastMarkClickedTime = 0;
    window._qrSelectionUiOpen = false;
    window._epubElementId = elementId;
    window.epubBook = book;
    window.epubDotNetRef = dotNetRef;

    var prefs = mergeLayoutPrefs(layoutPrefs);
    if (initialFontSize && initialFontSize > 0) prefs.fontSize = initialFontSize;
    var initialLayout = computeLayout();
    applyHostWidth(initialLayout);

    var renderOptions = {
        width: "100%",
        height: "100%",
        spread: initialLayout ? initialLayout.spreadMode : "none",
        minSpreadWidth: initialLayout ? initialLayout.minSpreadWidth : 800,
        allowScriptedContent: false
    };
    if (initialLayout && typeof initialLayout.gap === "number") renderOptions.gap = initialLayout.gap;
    var rendition = book.renderTo(elementId, renderOptions);
    window.epubRendition = rendition;
    rendition.started.then(function () { turnWholePages(rendition.manager); });

    // Un único tema base: todo el texto hereda el color del body. El color y el fondo de cada tema se aplican con
    // themes.override (estilo en línea con !important que epub.js reaplica a cada capítulo nuevo). Antes había tres
    // hojas registradas y themes.select no retira la anterior: al volver a un tema ya usado quedaba el último inyectado.
    rendition.themes.register("qr-base", {
        "body": { "background": "transparent !important" },
        "p, h1, h2, h3, h4, h5, h6, span, div, li, blockquote, em, strong, i, b, td, th, a": { "color": "inherit !important" }
    });
    rendition.themes.select("qr-base");
    applyReaderTheme(rendition, window._epubCurrentTheme);
    if (initialFontSize && initialFontSize > 0) {
        try {
            rendition.themes.fontSize(`${initialFontSize}%`);
        } catch (e) {}
    }
    // Tipo de letra, tipografía (interlineado, alineación y guionado) y tema elegidos: se aplican a cada capítulo al cargarse
    rendition.hooks.content.register(function (contents) {
        applyFontFamily(contents);
        applyImageFit(contents);
        applyTypography(contents);
        applyThemeExtras(contents);
        watchSelection(contents);
    });

    var hasValidInitialCfi = !!(lastCfi && typeof lastCfi === "string" && lastCfi.trim().length > 0);
    var firstDisplay = hasValidInitialCfi ? displayExactCfi(rendition, lastCfi) : rendition.display();
    Promise.resolve(firstDisplay).then(function () {
        // Libros de maquetación fija: sin columna limitada (se sabe al abrir el paquete)
        if (isFixedLayoutBook()) applyLayout(true);
        // Las fuentes y el interlineado del lector se aplican después de pintar y recolocan el texto: la página guardada
        // podía quedar una más allá de la que se ve. Cuando termina de maquetar se comprueba (si no se ha pasado de página).
        if (hasValidInitialCfi) {
            // Igual al abrir: la posición es la guardada, no el principio de la página en que cae con esta pantalla
            if (!window._epubUserNavigated && cfiPlacement(rendition, lastCfi) === 0) {
                window._epubStableCfi = lastCfi;
                window._epubAnchored = true;
            }
            var openedAt = rendition.currentLocation();
            var openedStart = openedAt && openedAt.start && openedAt.start.cfi;
            var recheck = function () {
                try {
                    var loc = rendition.currentLocation();
                    if (!loc || !loc.start || !loc.end || loc.start.cfi !== openedStart) return;
                    var cmp = new ePub.CFI();
                    if (cmp.compare(lastCfi, loc.start.cfi) < 0 || cmp.compare(lastCfi, loc.end.cfi) > 0) {
                        displayExactCfi(rendition, lastCfi).catch(function () {});
                    }
                } catch (e) {}
            };
            setTimeout(recheck, 700);
            setTimeout(recheck, 2000);
        }
        if (dotNetRef) dotNetRef.invokeMethodAsync("OnEpubDisplayed").catch(e => {});
    }, function (err) {
        console.error("Error al mostrar el EPUB:", err);
        if (dotNetRef) dotNetRef.invokeMethodAsync("OnEpubLoadFailed", (err && err.message) || String(err)).catch(e => {});
    });

    // Al cambiar el tamaño de la ventana se ajusta el ancho del visor al momento; epub.js detecta el cambio de tamaño
    // (con su propio retardo) y vuelve a pintar en el mismo punto del libro. El paso a dos páginas lo decide
    // minSpreadWidth, que coincide con el ancho doble calculado.
    const layoutResizeHandler = () => {
        var layout = computeLayout();
        if (!layout) return;
        if (rendition.location) holdPosition();
        applyHostWidth(layout);
        // Umbral de dos páginas para el nuevo tamaño (lo usa epub.js al recalcular, sin repintar aquí)
        try {
            rendition.settings.minSpreadWidth = layout.minSpreadWidth;
            if (rendition._layout) rendition._layout.spread(layout.spreadMode, layout.minSpreadWidth);
        } catch (e) {}
    };
    window.addEventListener("resize", layoutResizeHandler);
    window._epubLayoutResizeHandler = layoutResizeHandler;

    // Archivo dañado o que no es un EPUB: sin este aviso la pantalla de carga no terminaba
    book.on("openFailed", err => {
        if (dotNetRef) dotNetRef.invokeMethodAsync("OnEpubLoadFailed", (err && err.message) || String(err)).catch(e => {});
    });

    book.ready.then(function () {
        if (epubLocationsCache && epubLocationsCache.length > 10) {
            try {
                var parsed = typeof epubLocationsCache === "string" ? JSON.parse(epubLocationsCache) : epubLocationsCache;
                book.locations.load(parsed);
                return Promise.resolve(book.locations);
            } catch (e) {
                console.error("Error loading cache:", e);
            }
        }

        showLoadingSpinner(elementId);

        return book.locations.generate(1600).then(function (locations) {
            hideLoadingSpinner();
            if (!book || !book.locations) return locations;

            var savedLocations = book.locations.save();
            if (dotNetRef) {
                var payload = typeof savedLocations === "string" ? savedLocations : JSON.stringify(savedLocations);
                dotNetRef.invokeMethodAsync("SaveLocationsCache", payload).catch(e => { console.error("Interop Error:", e); });
            }
            return locations;
        });
    }).then(function (locations) {
        window._epubLocationsReady = true;

        // Si el libro no tenía CFI pero sí tenía un porcentaje previo (ej. desde audiolibro o Hardcover), restaurar posición
        if (!hasValidInitialCfi && typeof initialPercentage === "number" && initialPercentage > 0 && book.locations && book.locations.total > 0) {
            var restoredCfi = book.locations.cfiFromPercentage(Math.min(1.0, Math.max(0.0, initialPercentage / 100.0)));
            if (restoredCfi) {
                releaseHold();
                rendition.display(restoredCfi);
                return;
            }
        }

        reportPercentage(rendition.location, dotNetRef, book);
    });

    function showLoadingSpinner(elementId) {
        var el = document.getElementById(elementId);
        if (!el) return;
        var spinner = document.createElement("div");
        spinner.id = "epub-loading-spinner";
        spinner.innerHTML = '<div class="d-flex flex-column justify-content-center align-items-center" style="position:absolute;top:0;left:0;right:0;bottom:0;background:rgba(0,0,0,0.7);z-index:9999;color:white;"><div class="spinner-border text-primary mb-3" style="width: 3rem; height: 3rem;" role="status"></div><h5 class="fw-bold">Optimizando libro</h5><span class="text-white-50 small">Calculando páginas totales...</span></div>';
        el.appendChild(spinner);
    }

    function hideLoadingSpinner() {
        var s = document.getElementById("epub-loading-spinner");
        if (s) s.remove();
    }

    function reportPercentage(location, dotNetRef, book) {
        if (!window._epubLocationsReady) return;
        if (!location || !location.start || !location.start.cfi) return;
        // Única fuente del porcentaje: el que calcula epub.js para el evento; la última página cuenta como el 100 %
        var percentage = -1;
        var p = location.atEnd ? 1 : location.start.percentage;
        if (typeof p === "number" && !isNaN(p) && isFinite(p) && p >= 0) {
            percentage = p;
        }

        if (dotNetRef) {
            // Páginas del libro: bloques de "locations" (estables entre dispositivos, pero no cambian en cada pantalla)
            var currentPage = 1;
            var totalPages = 0;
            // Página dentro del capítulo: cambia en cada pantalla (depende de la letra y del tamaño de pantalla)
            var chapterPage = 0;
            var chapterPages = 0;
            try {
                if (book.locations && book.locations.total > 0) {
                    var locIndex = location.start.location;
                    currentPage = (typeof locIndex === "number" && locIndex >= 0) ? (locIndex + 1) : 1;
                    totalPages = book.locations.total || 0;
                }
                if (location.start.displayed) {
                    chapterPage = location.start.displayed.page || 0;
                    chapterPages = location.start.displayed.total || 0;
                    var at = rendition.manager && pagedScroll(rendition.manager);
                    if (at && rendition.manager.views.length === 1) {
                        chapterPage = Math.min(at.current * (rendition.manager.layout.divisor || 1) + 1, chapterPages);
                    }
                }
            } catch (e) {}
            // Índice del capítulo en el spine: el lector marca con él el capítulo actual del índice
            var spineIndex = typeof location.start.index === "number" ? location.start.index : -1;
            dotNetRef.invokeMethodAsync("OnEpubLocationChanged", location.start.cfi, percentage, currentPage, totalPages, chapterPage, chapterPages, !!window._epubUserNavigated, spineIndex).catch(e => { console.error("Interop Error OnEpubLocationChanged:", e); });
        }
    }

    rendition.on("selected", function (cfiRange, contents) {
        book.getRange(cfiRange).then(function (range) {
            var text = range ? range.toString() : "";
            if (text && text.trim().length > 0) {
                window._qrSelectionUiOpen = true;
                if (dotNetRef) {
                    dotNetRef.invokeMethodAsync("OnEpubTextSelected", cfiRange, text).catch(e => {});
                }
            }
        });
    });

    window._epubReportHeld = function (cfi) {
        var location = rendition.location;
        if (!location || !location.start) return;
        if (cfi) location = Object.assign({}, location, { start: Object.assign({}, location.start, { cfi: cfi }) });
        reportPercentage(location, dotNetRef, book);
    };

    rendition.on("relocated", function (location) {
        if (window._epubHold) return; // recolocación por cambio de tamaño: se avisa al terminar
        if (noteReadingPoint(rendition)) {
            window._epubReportHeld(window._epubStableCfi);
            return;
        }
        reportPercentage(location, dotNetRef, book);
    });

    let startX = 0;
    let endX = 0;
    let startY = 0;
    let endY = 0;
    let isDragging = false;
    let touchStartTime = 0;
    // Tras un toque, el navegador móvil emite también mousedown/mouseup simulados: sin filtrarlos, cada toque
    // pasaba dos páginas
    let lastTouchTime = 0;
    const isEmulatedMouse = () => Date.now() - lastTouchTime < 800;

    // X del evento relativa al visor visible. En modo paginado epub.js hace el iframe tan ancho como el capítulo
    // entero y pasa de página desplazando el contenedor, así que el clientX del iframe se mide desde el inicio
    // del capítulo: se corrige con la posición del iframe (negativa al estar desplazado) y la del visor.
    function getViewportRelativeX(event, isTouch, isEnd) {
        var clientX = 0;
        if (isTouch) {
            var touchList = isEnd ? event.changedTouches : event.touches;
            if (touchList && touchList.length > 0) {
                clientX = touchList[0].clientX;
            }
        } else {
            clientX = event.clientX;
        }
        try {
            var frame = event.view && event.view.frameElement; // mismo origen: epub.js usa sandbox allow-same-origin
            if (frame) clientX += frame.getBoundingClientRect().left;
            var host = document.getElementById(elementId);
            if (host) clientX -= host.getBoundingClientRect().left;
        } catch (e) {}
        return clientX;
    }

    function getViewportRelativeY(event, isTouch, isEnd) {
        var clientY = 0;
        if (isTouch) {
            var touchList = isEnd ? event.changedTouches : event.touches;
            if (touchList && touchList.length > 0) {
                clientY = touchList[0].clientY;
            }
        } else {
            clientY = event.clientY;
        }
        return clientY;
    }

    // ¿El punto del evento (coordenadas del iframe) cae sobre una marca? Las marcas se dibujan en un SVG fuera del iframe
    function isPointOnMark(event) {
        try {
            var point = event.changedTouches && event.changedTouches.length > 0 ? event.changedTouches[0] : event;
            var frame = event.view && event.view.frameElement;
            var offset = frame ? frame.getBoundingClientRect() : { left: 0, top: 0 };
            var x = point.clientX + offset.left;
            var y = point.clientY + offset.top;
            var host = document.getElementById(elementId);
            var shapes = host ? host.querySelectorAll("svg g[data-epubcfi] rect, svg g[data-epubcfi] line") : [];
            for (var i = 0; i < shapes.length; i++) {
                var r = shapes[i].getBoundingClientRect();
                // Margen vertical: el subrayado es una línea de 2-4 px
                if (r.width > 0 && x >= r.left && x <= r.right && y >= r.top - 6 && y <= r.bottom + 6) return true;
            }
        } catch (e) {}
        return false;
    }

    // Ancho del visor visible (nunca el del iframe, que mide todo el capítulo)
    function getContainerWidth() {
        var viewerEl = document.getElementById(elementId);
        var width = viewerEl ? viewerEl.getBoundingClientRect().width : 0;
        return width > 0 ? width : window.innerWidth;
    }

    rendition.on("touchstart", event => {
        if (event.changedTouches && event.changedTouches.length > 0) {
            startX = getViewportRelativeX(event, true, false);
            startY = getViewportRelativeY(event, true, false);
            touchStartTime = Date.now();
            lastTouchTime = touchStartTime;
        }
    });

    rendition.on("touchend", event => {
        if (event.changedTouches && event.changedTouches.length > 0) {
            lastTouchTime = Date.now();
            endX = getViewportRelativeX(event, true, true);
            endY = getViewportRelativeY(event, true, true);
            handleSwipe(event);
        }
    });

    rendition.on("mousedown", event => {
        if (event.button !== 0 || isEmulatedMouse()) return;
        isDragging = true;
        startX = getViewportRelativeX(event, false, false);
        startY = getViewportRelativeY(event, false, false);
        touchStartTime = Date.now();
    });

    rendition.on("mouseup", event => {
        if (!isDragging || isEmulatedMouse()) return;
        isDragging = false;
        endX = getViewportRelativeX(event, false, true);
        endY = getViewportRelativeY(event, false, true);
        handleSwipe(event);
    });

    const globalMouseUpHandler = () => {
        isDragging = false;
    };
    window.addEventListener("mouseup", globalMouseUpHandler);
    window._epubGlobalMouseUpHandler = globalMouseUpHandler;

    function handleSwipe(event) {
        // 1. Si la navegación está bloqueada o se acaba de pulsar una anotación, no pasar de página
        if (window.navigationLocked) return;
        if (Date.now() - (window._lastMarkClickedTime || 0) < 400) return;

        // Toque sobre una marca: la abre su propio manejador. Sin esto el toque central mostraba u ocultaba la barra,
        // el lector se desplazaba antes del click y epub.js ya no lo encontraba sobre la marca (no se podía quitar)
        if (isPointOnMark(event)) return;

        // Ignorar clics sobre enlaces o marcas interactivas
        if (event && event.target) {
            var tag = (event.target.tagName || "").toUpperCase();
            if (tag === "A" || (event.target.closest && event.target.closest("a, [data-epubcfi]"))) {
                return;
            }
        }

        // 2. Ignorar si el usuario tiene texto seleccionado activamente
        let isTextSelected = false;
        try {
            const contents = rendition.getContents();
            if (contents && contents.length > 0) {
                const selection = contents[0].window.getSelection();
                if (selection && selection.toString().trim().length > 0) {
                    isTextSelected = true;
                }
            }
        } catch (e) {}
        if (isTextSelected) return;

        // 3. Evaluar distancia horizontal y vertical dentro del contenedor del EPUB
        const diffX = endX - startX;
        const diffY = endY - startY;
        const absDiffX = Math.abs(diffX);
        const absDiffY = Math.abs(diffY);

        // Deslizar horizontalmente con intención clara (> 45px y más horizontal que vertical)
        if (absDiffX > 45 && absDiffX > absDiffY * 1.3) {
            if (diffX < 0) rendition.next();
            else rendition.prev();
            return;
        }

        // Toques estáticos breves (clicks/taps): tercio izquierdo atrás, tercio derecho adelante, centro muestra/oculta
        // los controles (modo inmersivo). Sin franjas muertas entre zonas (antes 22-28 % y 72-78 % no hacían nada).
        const touchDuration = Date.now() - touchStartTime;
        if (absDiffX < 15 && absDiffY < 15 && touchDuration < 350) {
            const containerWidth = getContainerWidth();
            if (endX < containerWidth / 3) rendition.prev();
            else if (endX > containerWidth * 2 / 3) rendition.next();
            else if (dotNetRef) {
                dotNetRef.invokeMethodAsync("OnCenterTap").catch(e => {});
            }
        }
    }

    // Con la columna centrada quedan márgenes fuera del iframe: un clic en el margen izquierdo pasa atrás y en el
    // derecho adelante (como los laterales del libro)
    var viewerWrap = document.getElementById(elementId);
    viewerWrap = viewerWrap ? viewerWrap.parentElement : null;
    if (viewerWrap) {
        const marginClickHandler = event => {
            if (window.navigationLocked || event.target !== viewerWrap) return;
            var host = document.getElementById(elementId);
            if (!host) return;
            var box = host.getBoundingClientRect();
            if (event.clientX < box.left) rendition.prev();
            else if (event.clientX > box.right) rendition.next();
        };
        viewerWrap.addEventListener("click", marginClickHandler);
    }

    // Esc cierra primero lo que esté abierto (cápsula de selección, nota, paneles) y si no, sale del modo inmersivo
    // (también con el foco dentro del iframe del libro). Lo decide OnEscapeKey.
    const notifyEscape = () => {
        if (dotNetRef) dotNetRef.invokeMethodAsync("OnEscapeKey").catch(e => {});
    };

    rendition.on("keyup", event => {
        if (event.key === "ArrowLeft") rendition.prev();
        if (event.key === "ArrowRight") rendition.next();
        if (event.key === "Escape") notifyEscape();
    });

    const globalKeyHandler = event => {
        if (event.target && (event.target.tagName === "INPUT" || event.target.tagName === "TEXTAREA")) return;
        if (event.key === "ArrowLeft") { try { rendition.prev(); } catch (e) {} }
        if (event.key === "ArrowRight") { try { rendition.next(); } catch (e) {} }
        if (event.key === "Escape") notifyEscape();
    };
    document.addEventListener("keyup", globalKeyHandler);
    window._epubGlobalKeyHandler = globalKeyHandler;

    // Si el navegador sale de pantalla completa (Esc, F11, gesto), se sale también del modo inmersivo
    const fullscreenHandler = () => {
        if (!getFullscreenElement() && dotNetRef) dotNetRef.invokeMethodAsync("OnFullscreenExited").catch(e => {});
    };
    document.addEventListener("fullscreenchange", fullscreenHandler);
    document.addEventListener("webkitfullscreenchange", fullscreenHandler);
    window._epubFullscreenHandler = fullscreenHandler;

    // Un clic fuera de la cápsula de selección (cabecera, pie...) la cierra. Los toques dentro del libro los cubre
    // watchSelection (vacían la selección).
    const outsidePointerHandler = event => {
        if (!window._qrSelectionUiOpen) return;
        var target = event.target;
        if (target && target.closest && target.closest(".quick-selection-pill, .annotation-dialog")) {
            // Pulsar la cápsula puede vaciar la selección del iframe en algunos navegadores: no es "tocar fuera"
            window._qrPillInteractUntil = Date.now() + 800;
            return;
        }
        notifySelectionCleared();
    };
    document.addEventListener("pointerdown", outsidePointerHandler, true);
    window._epubOutsidePointerHandler = outsidePointerHandler;

    // Al ocultar la pestaña o cerrar la app se guarda en el momento la posición pendiente (se guarda con retardo)
    const visibilityHandler = () => {
        if (!dotNetRef) return;
        // Al volver se pregunta al servidor si mientras tanto se leyó en otro dispositivo
        if (document.visibilityState === "hidden") dotNetRef.invokeMethodAsync("OnPageHidden").catch(e => {});
        else if (document.visibilityState === "visible") dotNetRef.invokeMethodAsync("OnPageVisible").catch(e => {});
    };
    document.addEventListener("visibilitychange", visibilityHandler);
    window._epubVisibilityHandler = visibilityHandler;

    rendition.on("markClicked", function (cfiRange, data) {
        window._lastMarkClickedTime = Date.now();
        if (dotNetRef) {
            dotNetRef.invokeMethodAsync("OnAnnotationClicked", cfiRange).catch(e => {});
        }
    });

    // Toda navegación de página (toques, deslizar, teclas, botones y el karaoke) pasa por next/prev:
    // a partir de la primera, lo que se reubica ya es lectura y se guarda
    var originalNext = rendition.next.bind(rendition);
    var originalPrev = rendition.prev.bind(rendition);
    var originalDisplay = rendition.display.bind(rendition);
    // 'relocated' puede tardar más de un segundo (mientras se calculan las páginas del libro): el punto que se lee se toma
    // al terminar el salto, o un giro justo después volvía a la página anterior
    var thenNote = function (moved) {
        if (moved && moved.then) moved.then(function () { noteReadingPoint(rendition); }, function () {});
        return moved;
    };
    rendition.display = function (target) { return thenNote(originalDisplay(target)); };
    rendition._qrNext = originalNext;
    rendition._qrPrev = originalPrev;
    rendition.next = function () { window._epubUserNavigated = true; releaseHold(); return thenNote(originalNext()); };
    rendition.prev = function () { window._epubUserNavigated = true; releaseHold(); return thenNote(originalPrev()); };

    window.epubBook = book;
    window.epubRendition = rendition;
    window.epubDotNetRef = dotNetRef;

    window.epubNext = () => { try { rendition.next(); } catch (e) {} };
    window.epubPrev = () => { try { rendition.prev(); } catch (e) {} };
}

export function clearTextSelection() {
    window._qrSelectionUiOpen = false;
    try {
        if (window.epubRendition) {
            const contents = window.epubRendition.getContents();
            if (contents && contents.length > 0 && contents[0].window) {
                const selection = contents[0].window.getSelection();
                if (selection) {
                    selection.removeAllRanges();
                }
            }
        }
        if (window.getSelection) {
            window.getSelection().removeAllRanges();
        }
    } catch (e) {}
}

function getFullscreenElement() {
    return document.fullscreenElement || document.webkitFullscreenElement || null;
}

// Pantalla completa real donde el navegador lo permite (web y escritorio). En el WebView de Android y en el iPhone
// no existe: ahí el modo inmersivo solo oculta los controles.
// Devuelve "ok", "unsupported" o el motivo del rechazo (antes el error se tragaba sin más: p. ej. el navegador lo
// rechaza si ya no cuenta como gesto del usuario o si la página está en un iframe sin allowfullscreen).
export async function enterFullscreen() {
    if (getFullscreenElement()) return "ok";
    var el = document.documentElement;
    var request = el.requestFullscreen || el.webkitRequestFullscreen;
    if (!request || document.fullscreenEnabled === false) return "unsupported";
    try {
        await request.call(el, { navigationUI: "hide" });
        return "ok";
    } catch (e) {
        console.warn("[Reader] No se pudo activar la pantalla completa:", e);
        return (e && (e.message || e.name)) || "error";
    }
}

export async function exitFullscreen() {
    try {
        if (document.fullscreenElement && document.exitFullscreen) await document.exitFullscreen();
        else if (document.webkitFullscreenElement && document.webkitExitFullscreen) document.webkitExitFullscreen();
    } catch (e) {
        console.warn("[Reader] No se pudo salir de la pantalla completa:", e);
    }
}

// Tras mostrar u ocultar la cabecera/pie (modo inmersivo, vista de audiolibro) el visor cambia de tamaño sin que cambie
// la ventana: se recalcula la maquetación y se vuelve al mismo punto del libro.
export function resizeEpub() {
    try {
        if (window.epubRendition) applyLayout(true);
    } catch (e) {}
}

// Opciones de maquetación del panel "Aa" (interlineado, ancho de columna, alineación, guionado, dos páginas)
export function setLayoutPrefs(prefs) {
    var before = Object.assign({}, getLayoutPrefs());
    var after = mergeLayoutPrefs(prefs);
    var r = window.epubRendition;
    if (!r) return;
    var layoutChanged = before.measure !== after.measure || before.spread !== after.spread;
    var typographyChanged = before.lineHeight !== after.lineHeight || before.align !== after.align || before.hyphens !== after.hyphens;
    var cfi = getCurrentStartCfi();
    try {
        if (typographyChanged) r.getContents().forEach(applyTypography);
        if (layoutChanged) {
            applyLayout(true, cfi);
        } else if (typographyChanged && cfi) {
            setTimeout(function () { try { r.display(cfi); } catch (e) {} }, 120);
        }
    } catch (e) {
        console.error("Error setting layout prefs:", e);
    }
}

// Índice del libro aplanado (con nivel de anidación) y el capítulo del spine al que apunta cada entrada
export async function getToc() {
    var book = window.epubBook;
    if (!book) return [];
    try {
        await book.loaded.navigation;
        await book.loaded.spine;
    } catch (e) {
        return [];
    }
    var items = [];
    var walk = function (list, level) {
        (list || []).forEach(function (item) {
            items.push({
                label: ((item.label || "").replace(/\s+/g, " ")).trim(),
                href: item.href || "",
                level: level,
                spineIndex: resolveSpineIndex(book, item.href)
            });
            if (item.subitems && item.subitems.length > 0) walk(item.subitems, level + 1);
        });
    };
    try { walk(book.navigation && book.navigation.toc, 0); } catch (e) {}
    return items;
}

function resolveSpineIndex(book, href) {
    if (!href) return -1;
    try {
        var section = book.spine.get(href);
        if (section) return section.index;
    } catch (e) {}
    // El índice puede estar en otra carpeta que el OPF: se compara por nombre de archivo
    var file = href.split("#")[0].split("/").pop();
    var found = -1;
    try {
        book.spine.each(function (s) {
            if (found < 0 && s.href && s.href.split("/").pop() === file) found = s.index;
        });
    } catch (e) {}
    return found;
}

// Ir a una entrada del índice (href) o, si epub.js no la resuelve, a su capítulo
export async function displayHref(href, spineIndex) {
    var r = window.epubRendition;
    if (!r) return false;
    window._epubUserNavigated = true;
    releaseHold();
    try {
        await r.display(href);
        return true;
    } catch (e) {
        if (typeof spineIndex === "number" && spineIndex >= 0) {
            try { await r.display(spineIndex); return true; } catch (e2) {}
        }
    }
    return false;
}

// Ir a una marca o nota (CFI de rango o de punto)
export async function displayCfi(cfi) {
    var r = window.epubRendition;
    if (!r || !cfi) return false;
    window._epubUserNavigated = true;
    releaseHold();
    try {
        await displayExactCfi(r, cfi);
        return true;
    } catch (e) {
        return false;
    }
}

// Ordena CFIs por su posición en el libro (para listar las notas en orden de lectura)
export function sortCfis(cfis) {
    if (!cfis || cfis.length < 2) return cfis || [];
    try {
        var comparer = new ePub.CFI();
        return cfis.slice().sort(function (a, b) {
            try { return comparer.compare(a, b); } catch (e) { return 0; }
        });
    } catch (e) {
        return cfis;
    }
}

export function getVisiblePageText() {
    try {
        if (!window.epubRendition || !window.epubRendition.location) return "";
        var loc = window.epubRendition.location;
        var contents = window.epubRendition.getContents();
        if (!contents || contents.length === 0) return "";
        var doc = contents[0].document;

        if (loc.start && loc.start.cfi && loc.end && loc.end.cfi) {
            try {
                var startRange = contents[0].range(loc.start.cfi);
                var endRange = contents[0].range(loc.end.cfi);
                if (startRange && endRange) {
                    var pageRange = doc.createRange();
                    pageRange.setStart(startRange.startContainer, startRange.startOffset);
                    pageRange.setEnd(endRange.endContainer, endRange.endOffset);
                    var rangeText = pageRange.toString().trim();
                    if (rangeText.length > 10) return rangeText;
                }
            } catch (e) {}
        }

        // Fallback: buscar los elementos visibles en el viewport del iframe
        var win = contents[0].window;
        var paragraphs = doc.querySelectorAll("p, h1, h2, h3, h4, li, blockquote");
        var visibleTexts = [];
        for (var i = 0; i < paragraphs.length; i++) {
            var rect = paragraphs[i].getBoundingClientRect();
            if (rect.right > 0 && rect.left < win.innerWidth && rect.bottom > 0 && rect.top < win.innerHeight) {
                var t = (paragraphs[i].innerText || paragraphs[i].textContent || "").trim();
                if (t.length > 0) visibleTexts.push(t);
            }
        }
        if (visibleTexts.length > 0) return visibleTexts.join(" ");
        return (doc.body.innerText || doc.body.textContent || "").substring(0, 1000);
    } catch (e) {
        return "";
    }
}

export async function navigateToSegmentText(text, fallbackPercentage, spineIndex, chapterHref) {
    if (!window.epubRendition || !window.epubBook) return null;

    // 1. Intentar resaltar en el capítulo actualmente renderizado
    var localCfi = highlightKaraokePhrase(text, true);
    if (localCfi) {
        return localCfi;
    }

    // 2. Si el segmento tiene un capítulo (spineIndex o chapterHref) asignado desde Whisper y no es el actual, navegar a ese capítulo del EPUB
    var currentSpineIndex = (window.epubRendition.location && window.epubRendition.location.start)
        ? window.epubRendition.location.start.index
        : -1;

    if (typeof spineIndex === "number" && spineIndex >= 0 && spineIndex !== currentSpineIndex) {
        try {
            releaseHold();
            await window.epubRendition.display(spineIndex);
            var chapterCfi = highlightKaraokePhrase(text, true);
            if (chapterCfi) return chapterCfi;
        } catch (e) {}
    } else if (chapterHref && typeof chapterHref === "string" && chapterHref.length > 0) {
        try {
            releaseHold();
            await window.epubRendition.display(chapterHref);
            var hrefCfi = highlightKaraokePhrase(text, true);
            if (hrefCfi) return hrefCfi;
        } catch (e) {}
    }

    // 3. Si no está en el capítulo actual y tenemos un porcentaje aproximado, ir a ese porcentaje
    if (typeof fallbackPercentage === "number" && fallbackPercentage >= 0 && window.epubBook.locations && window.epubBook.locations.total > 0) {
        var approxCfi = window.epubBook.locations.cfiFromPercentage(Math.min(1.0, Math.max(0.0, fallbackPercentage)));
        if (approxCfi) {
            releaseHold();
            await window.epubRendition.display(approxCfi);
            var afterMoveCfi = highlightKaraokePhrase(text, true);
            if (afterMoveCfi) return afterMoveCfi;
            return approxCfi;
        }
    }

    return null;
}

// Fuentes del sistema (funcionan sin conexión). "original" respeta la del libro.
const READER_FONTS = {
    serif: 'Georgia, "Noto Serif", "Droid Serif", "Times New Roman", serif',
    // Romana de libro clásica: Charter/Iowan (Apple), Palatino Linotype/Book Antiqua (Windows), URW Palladio (Linux)
    classic: 'Charter, "Bitstream Charter", "Iowan Old Style", "Palatino Linotype", Palatino, "Book Antiqua", "URW Palladio L", P052, serif',
    sans: 'system-ui, -apple-system, "Segoe UI", Roboto, "Noto Sans", Arial, sans-serif'
};

// epub.js limita cada imagen al ancho de la columna en píxeles (con !important), lo que pisa el max-width: 100%
// del libro: una ilustración dentro de un párrafo flotante al 45 % se dibujaba más ancha que él y tapaba el texto.
// Esta regla, más específica, vuelve a limitarla a su contenedor (el alto máximo de epub.js se mantiene).
function applyImageFit(contents) {
    var doc = contents && contents.document;
    if (!doc || !doc.head || doc.getElementById("qr-image-fit")) return;
    var style = doc.createElement("style");
    style.id = "qr-image-fit";
    style.textContent = "body img { max-width: 100% !important; }";
    doc.head.appendChild(style);
}


// La hoja del libro suele fijar la fuente en párrafos y títulos, así que una fuente en <html> no basta:
// se inyecta una regla con !important en cada capítulo (sin tocar el código, que debe seguir siendo monoespaciado)
function applyFontFamily(contents) {
    var doc = contents && contents.document;
    if (!doc || !doc.head) return;
    var style = doc.getElementById("qr-font-family");
    var family = READER_FONTS[window._epubFontFamily];
    if (!family) {
        if (style) style.remove();
        return;
    }
    if (!style) {
        style = doc.createElement("style");
        style.id = "qr-font-family";
        doc.head.appendChild(style);
    }
    style.textContent = "body, body *:not(code):not(pre):not(kbd):not(samp) { font-family: " + family + " !important; }";
}

export function setFontFamily(fontKey) {
    var key = READER_FONTS[fontKey] ? fontKey : "original";
    if (key === window._epubFontFamily) return;
    window._epubFontFamily = key;
    var rendition = window.epubRendition;
    if (!rendition) return;
    try {
        // Otra fuente recoloca el texto en otras columnas: se vuelve al mismo punto del libro, no a la misma página
        var location = rendition.currentLocation();
        var cfi = location && location.start ? location.start.cfi : null;
        rendition.getContents().forEach(applyFontFamily);
        if (cfi) {
            setTimeout(function () {
                try { rendition.display(cfi); } catch (e) {}
            }, 150);
        }
    } catch (e) {
        console.error("Error setting font family:", e);
    }
}

// Otro tamaño recoloca el texto (y cambia el ancho de columna, que se mide en caracteres): se vuelve al mismo punto
// del libro, no a la misma página. Antes se perdía la posición al cambiar la letra.
export function setFontSize(sizePercent) {
    var r = window.epubRendition;
    if (!r) return;
    var cfi = getCurrentStartCfi();
    try {
        getLayoutPrefs().fontSize = sizePercent;
        r.themes.fontSize(`${sizePercent}%`);
        applyLayout(true, cfi);
    } catch (e) {
        console.error("Error setting font size:", e);
        keepPosition(function () {}, 150);
    }
}

export function setTheme(themeName) {
    window._epubCurrentTheme = themeName || "dark";
    if (window.epubRendition) {
        try {
            applyReaderTheme(window.epubRendition, window._epubCurrentTheme);
            // Re-aplicar anotaciones sin color para actualizar el color de subrayado según el tema
            if (window._epubAnnotationsList && window._epubAnnotationsList.length > 0) {
                for (var i = 0; i < window._epubAnnotationsList.length; i++) {
                    var a = window._epubAnnotationsList[i];
                    var color = a.colorHex || a.ColorHex || "";
                    var cfi = a.cfiRange || a.CfiRange || "";
                    if (cfi && (!color || color.length === 0)) {
                        removeAnnotation(cfi);
                        applyAnnotation(cfi, "", !!(a.note || a.Note));
                    }
                }
            }
        } catch (e) {
            console.error("Error setting theme:", e);
        }
    }
}

export function destroyEpub() {
    try {
        window.navigationLocked = false;
        releaseHold();
        window._epubStableCfi = null;
        window._epubReportHeld = null;
        window._karaokeAt = null;
        window._epubLocationsReady = false;
        window.lastKaraokeCfi = null;
        window.currentAudioBookmarkCfi = null;
        window._epubAnnotationsList = [];

        if (window._epubGlobalKeyHandler) {
            document.removeEventListener("keyup", window._epubGlobalKeyHandler);
            window._epubGlobalKeyHandler = null;
        }
        if (window._epubFullscreenHandler) {
            document.removeEventListener("fullscreenchange", window._epubFullscreenHandler);
            document.removeEventListener("webkitfullscreenchange", window._epubFullscreenHandler);
            window._epubFullscreenHandler = null;
        }
        if (window._epubOutsidePointerHandler) {
            document.removeEventListener("pointerdown", window._epubOutsidePointerHandler, true);
            window._epubOutsidePointerHandler = null;
        }
        if (window._epubVisibilityHandler) {
            document.removeEventListener("visibilitychange", window._epubVisibilityHandler);
            window._epubVisibilityHandler = null;
        }
        if (window._epubLayoutResizeHandler) {
            window.removeEventListener("resize", window._epubLayoutResizeHandler);
            window._epubLayoutResizeHandler = null;
        }
        window._qrSelectionUiOpen = false;
        window._epubPrefetch = null;
        if (document.fullscreenElement) {
            try { document.exitFullscreen(); } catch (e) {}
        }
        if (window._epubGlobalMouseUpHandler) {
            window.removeEventListener("mouseup", window._epubGlobalMouseUpHandler);
            window._epubGlobalMouseUpHandler = null;
        }
        if (window.epubRendition) {
            window.epubRendition.destroy();
            window.epubRendition = null;
        }
        if (window.epubBook) {
            window.epubBook.destroy();
            window.epubBook = null;
        }
        window.epubDotNetRef = null;
        window.epubNext = null;
        window.epubPrev = null;
    } catch (e) {}
}

export function nextEpubPage() { if (window.epubNext) window.epubNext(); }
export function prevEpubPage() { if (window.epubPrev) window.epubPrev(); }

export function goToPercentage(pct) {
    if (window.epubBook && window.epubBook.locations && window.epubBook.locations.total > 0) {
        var cfi = window.epubBook.locations.cfiFromPercentage(Math.min(1.0, Math.max(0.0, pct / 100.0)));
        if (cfi && window.epubRendition) {
            // Mover la barra de progreso es una decisión del usuario: cuenta como lectura
            window._epubUserNavigated = true;
            releaseHold();
            window.epubRendition.display(cfi);
            return true;
        }
    }
    return false;
}

export function applyAnnotation(cfiRange, color, hasNote) {
    if (!window.epubRendition || !cfiRange) return;

    var hasColor = !!(color && color.length > 0);
    var onClickMark = () => {
        window._lastMarkClickedTime = Date.now();
        if (window.epubDotNetRef) {
            window.epubDotNetRef.invokeMethodAsync("OnAnnotationClicked", cfiRange).catch(e => {});
        }
    };

    // Si tiene color de resaltado, aplicar highlight
    if (hasColor) {
        try {
            window.epubRendition.annotations.highlight(cfiRange, {}, onClickMark, "", {
                "fill": color,
                "fill-opacity": "0.35"
            });
        } catch (e) {}
    }

    // Si es el 5º tipo ("Sin color / Solo subrayado") O si tiene una nota adjunta, dibujar underline
    if (!hasColor || hasNote) {
        var underlineColor = getUnderlineColorForTheme(color, window._epubCurrentTheme);
        var strokeStyle = {
            "stroke": underlineColor,
            "stroke-width": hasNote ? "3px" : "2.5px",
            "stroke-opacity": "0.95"
        };
        if (hasNote) {
            strokeStyle["stroke-dasharray"] = "3,2";
        }
        try {
            window.epubRendition.annotations.underline(cfiRange, {}, onClickMark, "", strokeStyle);
        } catch (e) {}
    }
}

export function removeAnnotation(cfiRange) {
    if (window.epubRendition && cfiRange) {
        try {
            window.epubRendition.annotations.remove(cfiRange, "highlight");
        } catch (e) {}
        try {
            window.epubRendition.annotations.remove(cfiRange, "underline");
        } catch (e) {}
    }
}

export function applyAllAnnotations(annotationsJson) {
    if (!window.epubRendition) return;
    try {
        var annotations = typeof annotationsJson === "string" ? JSON.parse(annotationsJson) : annotationsJson;
        window._epubAnnotationsList = annotations || [];
        for (var i = 0; i < window._epubAnnotationsList.length; i++) {
            var a = window._epubAnnotationsList[i];
            var color = a.colorHex || a.ColorHex || "";
            var hasNote = !!(a.note || a.Note);
            var cfi = a.cfiRange || a.CfiRange || "";
            if (!cfi) continue;
            removeAnnotation(cfi);
            applyAnnotation(cfi, color, hasNote);
        }
    } catch (e) { console.error("Error applying annotations:", e); }
}

// Con el audio avanzando frase a frase, la siguiente se busca a partir de la anterior. Buscarla desde el principio de la
// página encontraba antes otra igual ya leída (frases cortas repetidas) y el resaltado saltaba atrás.
const KARAOKE_OVERLAP = 12;      // la frase anterior puede haberse alargado de más si la transcripción no coincide
const KARAOKE_SHORT = 20;        // una frase corta que solo aparece mucho más adelante no es esta
const KARAOKE_MAX_AHEAD = 3000;
const KARAOKE_MAX_MISSES = 3;

function findNextPhrase(index, searchStr, at) {
    var match = findSegmentInIndex(index, searchStr, Math.max(at.start + 1, at.end - KARAOKE_OVERLAP));
    var wrong = !match || match.start <= at.start
        || (searchStr.length < KARAOKE_SHORT && match.start > at.end + KARAOKE_MAX_AHEAD);
    if (!wrong) return match;
    // Varias seguidas sin encontrar: se perdió el hilo, la próxima se busca desde la página visible
    if (++at.misses >= KARAOKE_MAX_MISSES) window._karaokeAt = null;
    return null;
}

export function highlightKaraokePhrase(text, autoNavigatePage = true, advancing = false) {
    if (!window.epubRendition) return null;

    var contents = window.epubRendition.getContents();
    if (!contents || contents.length === 0) return null;
    var content = contents[0];
    var doc = content.document;

    // 1. Limpiar marcas de karaoke anteriores
    var prev = doc.querySelectorAll(".karaoke-highlight");
    prev.forEach(el => {
        el.style.backgroundColor = "";
        el.style.borderRadius = "";
        el.style.boxShadow = "";
        el.classList.remove("karaoke-highlight");
    });

    if (window._activeKaraokeCfi) {
        try {
            window.epubRendition.annotations.remove(window._activeKaraokeCfi, "highlight");
        } catch (e) {}
        window._activeKaraokeCfi = null;
    }

    if (!text || text.trim().length === 0) return null;

    var searchStr = normalizeComparable(text);
    if (searchStr.length < 4) return null;

    var index = buildComparableIndex(doc);
    var at = window._karaokeAt;
    var match = advancing && at && at.doc === doc
        ? findNextPhrase(index, searchStr, at)
        : findSegmentInIndex(index, searchStr, getVisibleStartIndex(content, index));

    if (match) {
        window._karaokeAt = { doc: doc, start: match.start, end: match.end, misses: 0 };
        var computedCfi = null;
        var range = null;
        try {
            range = doc.createRange();
            range.setStart(match.startNode, match.startOffset);
            range.setEnd(match.endNode, match.endOffset);
            computedCfi = content.cfiFromRange(range);
        } catch (e) {}

        if (computedCfi) {
            window.lastKaraokeCfi = computedCfi;
            window._activeKaraokeCfi = computedCfi;
            try {
                window.epubRendition.annotations.highlight(computedCfi, {}, () => {}, "karaoke-svg-highlight", {
                    "fill": "#ffc107",
                    "fill-opacity": "0.42"
                });
            } catch (e) {}

            // En lugar de scrollIntoView (que rompe las columnas de epub.js), usar rendition.display si está fuera de la página visible
            if (autoNavigatePage && window._epubHold) window._epubHold.cfi = computedCfi;
            if (autoNavigatePage && !isRangeStartVisible(content, range)) {
                try {
                    window.epubRendition.display(computedCfi);
                } catch (e) {}
            }
            return computedCfi;
        } else if (match.startNode.parentElement) {
            var targetEl = match.startNode.parentElement;
            if (targetEl.tagName !== "SCRIPT" && targetEl.tagName !== "STYLE") {
                targetEl.classList.add("karaoke-highlight");
                targetEl.style.backgroundColor = "rgba(255, 193, 7, 0.35)";
                targetEl.style.borderRadius = "4px";
            }
        }
    }

    return null;
}

export function setAudioBookmark(cfiRange) {
    if (window.epubRendition) {
        if (window.currentAudioBookmarkCfi) {
            try {
                window.epubRendition.annotations.remove(window.currentAudioBookmarkCfi, "underline");
            } catch (e) {}
        }
        if (cfiRange) {
            window.currentAudioBookmarkCfi = cfiRange;
            window.lastKaraokeCfi = cfiRange;
            try {
                window.epubRendition.annotations.underline(cfiRange, {}, () => {
                    // En el móvil un toque llega como touchstart y como click: un solo aviso
                    if (Date.now() - (window._lastAudioMarkTap || 0) < 800) return;
                    window._lastAudioMarkTap = Date.now();
                    window._lastMarkClickedTime = Date.now();
                    if (window.epubDotNetRef) {
                        window.epubDotNetRef.invokeMethodAsync("OnAudioBookmarkClicked").catch(e => {});
                    }
                }, "", {
                    "stroke": "#ff9800",
                    "stroke-width": "4px",
                    "stroke-opacity": "1.0",
                    "stroke-dasharray": "4,4"
                });
            } catch (e) {}
        }
    }
}

export function convertKaraokeToHardMark() {
    if (!window.epubRendition) return null;

    if (window._activeKaraokeCfi) {
        try {
            window.epubRendition.annotations.remove(window._activeKaraokeCfi, "highlight");
        } catch (e) {}
        window._activeKaraokeCfi = null;
    }

    if (window.lastKaraokeCfi) {
        setAudioBookmark(window.lastKaraokeCfi);
    }

    var contents = window.epubRendition.getContents();
    if (contents && contents.length > 0) {
        var prev = contents[0].document.querySelectorAll(".karaoke-highlight");
        prev.forEach(el => {
            el.style.backgroundColor = "";
            el.style.boxShadow = "";
            el.classList.remove("karaoke-highlight");
        });
    }
    return window.lastKaraokeCfi || null;
}

export function clearAudioBookmark() {
    if (window.epubRendition && window.currentAudioBookmarkCfi) {
        try {
            window.epubRendition.annotations.remove(window.currentAudioBookmarkCfi, "underline");
        } catch (e) {}
        window.currentAudioBookmarkCfi = null;
    }
}

export function setNavigationLock(isLocked) {
    window.navigationLocked = isLocked;
}
