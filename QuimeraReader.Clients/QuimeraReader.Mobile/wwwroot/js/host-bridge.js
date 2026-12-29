// Puente entre la página y el host nativo de MAUI (sobre todo Android). Sin dependencias de los componentes de Shared:
// observa el DOM (tema, lector, <audio>) y llama a métodos [JSInvokable] estáticos de QuimeraReader.Mobile.HostBridge.
// El host llama a window.qrHost.back() y window.qrHost.media.command() con EvaluateJavascript.
(function () {
    var ASSEMBLY = 'QuimeraReader.Mobile';

    function invoke(method) {
        var args = Array.prototype.slice.call(arguments, 1);
        // Mientras se ve la pantalla de carga .NET puede no estar conectado a la página: una llamada en ese hueco lanza
        // una excepción allí, se pierde el primer dibujado y la app se quedaba en el logo hasta cerrarla
        if (document.querySelector('.qr-boot')) return Promise.reject(new Error('not ready'));
        try {
            if (!window.DotNet || !window.DotNet.invokeMethodAsync) return Promise.reject(new Error('not ready'));
            return window.DotNet.invokeMethodAsync.apply(window.DotNet, [ASSEMBLY, method].concat(args));
        } catch (e) {
            // Blazor aún no arrancó ("No call dispatcher has been set"): se reintenta en el siguiente cambio
            return Promise.reject(e);
        }
    }

    // ---------------------------------------------------------------- Botón Atrás de Android
    // WebView.GoBack() del host se salta entradas de pushState creadas sin gesto del usuario (intervención de Chromium);
    // history.back() desde la página no, así que el host delega aquí.
    var READER_OVERLAYS = '.rd-panel, .rd-drawer, .annotation-dialog, .quick-selection-pill, .reader-content.immersive-mode';

    function isRoot() {
        var path = location.pathname.replace(/\/+$/, '');
        return path === '' || path === '/index.html';
    }

    function back() {
        // Menú lateral abierto: Atrás lo cierra, igual que tocar fuera
        var menuBackdrop = document.querySelector('.qr-sidebar-backdrop');
        if (menuBackdrop) {
            menuBackdrop.click();
            return 'closed';
        }
        // Lista de pistas del audiolibro abierta: se cierra con su propio fondo (no responde a Esc)
        var playlist = document.querySelector('.playlist-drawer');
        var playlistBackdrop = playlist && playlist.previousElementSibling;
        if (playlistBackdrop && playlistBackdrop.classList.contains('position-fixed')) {
            playlistBackdrop.click();
            return 'closed';
        }
        // Con un panel del lector abierto (o en modo inmersivo), Atrás lo cierra: el lector ya lo hace con Esc
        if (window._epubGlobalKeyHandler && document.querySelector(READER_OVERLAYS)) {
            document.dispatchEvent(new KeyboardEvent('keyup', { key: 'Escape', bubbles: true }));
            return 'closed';
        }
        if (isRoot()) return 'root';
        if (window.navigation && window.navigation.canGoBack === false) {
            // Sin historial (p. ej. la app se abrió directamente en otra página): se vuelve a la biblioteca
            if (window.Blazor && window.Blazor.navigateTo) window.Blazor.navigateTo('/', { replaceHistoryEntry: true });
            else location.replace('/');
            return 'home';
        }
        history.back();
        return 'back';
    }

    // ---------------------------------------------------------------- Barras del sistema (color, iconos, inmersivo)
    function parseColor(value) {
        var m = /rgba?\(([^)]+)\)/.exec(value || '');
        if (!m) return null;
        var p = m[1].split(/[\s,\/]+/).filter(Boolean).map(parseFloat);
        if (p.length < 3) return null;
        if (p.length > 3 && p[3] === 0) return null; // transparente
        return p;
    }

    function backgroundOf(el) {
        for (; el && el.nodeType === 1; el = el.parentElement) {
            var c = parseColor(getComputedStyle(el).backgroundColor);
            if (c) return c;
        }
        return null;
    }

    function hex(n) {
        var s = Math.max(0, Math.min(255, Math.round(n))).toString(16);
        return s.length < 2 ? '0' + s : s;
    }

    function chromeState() {
        var reader = document.querySelector('.reader-content');
        var immersive = !!(reader && reader.classList.contains('immersive-mode'));
        // Arriba manda la cabecera de la app (o el lector, con su tema: claro, sepia, oscuro...)
        var top = (reader && (reader.querySelector('.rd-header') || reader)) ||
            document.querySelector('.qr-header, .rz-header') || document.body;
        var c = backgroundOf(top) || backgroundOf(document.body) ||
            (document.documentElement.getAttribute('data-theme') === 'light' ? [244, 244, 242] : [22, 20, 15]);
        // Abajo, la barra de navegación inferior de la app si existe
        var bottomEl = reader ? (reader.querySelector('.player-controls.d-flex') || reader) : document.querySelector('.mobile-bottom-nav');
        var b = (bottomEl && backgroundOf(bottomEl)) || c;
        function light(rgb) { return (0.299 * rgb[0] + 0.587 * rgb[1] + 0.114 * rgb[2]) / 255 > 0.6; }
        return {
            top: '#' + hex(c[0]) + hex(c[1]) + hex(c[2]),
            topLight: light(c),
            bottom: '#' + hex(b[0]) + hex(b[1]) + hex(b[2]),
            bottomLight: light(b),
            immersive: immersive
        };
    }

    var lastChrome = '';
    var chromeTimer = 0;

    function syncChrome() {
        var s = chromeState();
        var key = JSON.stringify(s);
        if (key === lastChrome) return;
        invoke('SetSystemChrome', s.top, s.topLight, s.bottom, s.bottomLight, s.immersive)
            .then(function () { lastChrome = key; })
            .catch(function () { /* se reintenta en el próximo cambio o en el sondeo de arranque */ });
    }

    function scheduleChrome() {
        clearTimeout(chromeTimer);
        // Dos pasadas: los temas cambian con transición CSS y el color final llega un poco después
        chromeTimer = setTimeout(function () {
            syncChrome();
            chromeTimer = setTimeout(syncChrome, 450);
        }, 60);
    }

    // ---------------------------------------------------------------- Audio en segundo plano
    var media = { active: false, lastReport: 0 };

    function currentAudio() {
        var list = document.querySelectorAll('audio');
        for (var i = 0; i < list.length; i++) if (list[i].currentSrc || list[i].src) return list[i];
        return null;
    }

    function mediaTitle() {
        var el = document.querySelector('.rd-title, .reader-title, .rd-immersive-top');
        var t = (el && el.textContent || '').trim();
        if (!t) t = (document.title || '').replace(/\s*[-|·–]\s*QuimeraReader\s*$/i, '').trim();
        return t || 'QuimeraReader';
    }

    function mediaSubtitle() {
        // playerInterop.js rellena navigator.mediaSession (el WebView de Android no lo muestra): se reutiliza
        var md = navigator.mediaSession && navigator.mediaSession.metadata;
        if (md && md.artist) return md.artist;
        var el =document.querySelector('.rd-track-title, .track-title, .playlist-item.active, .rd-immersive-footer-chapter');
        return (el && el.textContent || '').trim();
    }

    function reportMedia(a, force) {
        if (!a) return;
        var playing = !a.paused && !a.ended;
        if (!playing && !media.active) return; // nada que mostrar hasta el primer play
        var now = Date.now();
        if (!force && now - media.lastReport < 1000) return;
        media.lastReport = now;
        media.active = true;
        invoke('OnMediaState', {
            playing: playing,
            position: a.currentTime || 0,
            duration: isFinite(a.duration) ? a.duration : 0,
            rate: a.playbackRate || 1,
            title: mediaTitle(),
            subtitle: mediaSubtitle()
        }).catch(function () {});
    }

    function stopMedia() {
        if (!media.active) return;
        media.active = false;
        invoke('OnMediaStopped').catch(function () {});
    }

    ['play', 'playing', 'pause', 'ended', 'seeked', 'ratechange', 'loadedmetadata'].forEach(function (type) {
        document.addEventListener(type, function (e) {
            if (e.target && e.target.tagName === 'AUDIO') reportMedia(e.target, true);
        }, true);
    });
    // De vez en cuando se resincroniza la posición (la pantalla de bloqueo la extrapola con la velocidad)
    document.addEventListener('timeupdate', function (e) {
        if (e.target && e.target.tagName === 'AUDIO' && Date.now() - media.lastReport > 15000) reportMedia(e.target, true);
    }, true);

    function mediaCommand(cmd, arg) {
        var a = currentAudio();
        if (!a) return 'none';
        switch (cmd) {
            case 'play': a.play().catch(function () {}); break;
            case 'pause': a.pause(); break;
            case 'toggle': if (a.paused) a.play().catch(function () {}); else a.pause(); break;
            case 'seekBy': a.currentTime = Math.max(0, Math.min((a.duration || Infinity), a.currentTime + (arg || 0))); break;
            case 'seekTo': a.currentTime = Math.max(0, arg || 0); break;
        }
        return 'ok';
    }

    // ---------------------------------------------------------------- Observador común
    var observer = new MutationObserver(function () {
        scheduleChrome();
        // Se cerró el lector (ya no hay <audio>): se quita la notificación
        if (media.active && !currentAudio()) stopMedia();
    });

    function start() {
        observer.observe(document.documentElement, {
            attributes: true, attributeFilter: ['class', 'data-theme', 'style'], subtree: true, childList: true
        });
        scheduleChrome();
        // Hasta que Blazor arranca no se puede llamar a .NET: se reintenta unos segundos
        var tries = 0;
        var poll = setInterval(function () {
            if (lastChrome || ++tries > 40) { clearInterval(poll); return; }
            syncChrome();
        }, 500);
    }

    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start);
    else start();

    if (window.matchMedia) {
        var mq = window.matchMedia('(prefers-color-scheme: dark)');
        if (mq.addEventListener) mq.addEventListener('change', scheduleChrome);
    }

    window.qrHost = {
        back: back,
        lang: function () { return document.documentElement.getAttribute('lang') || 'es'; },
        syncChrome: function () { lastChrome = ''; syncChrome(); },
        media: { command: mediaCommand }
    };
})();
