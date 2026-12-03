// Tema de la app (claro/oscuro) e idioma del documento. Se carga SIN defer en el <head> de los tres hosts
// (Web, Mobile, Desktop), justo donde debe ir la hoja de estilos de Radzen: la inserta aquí mismo para que el
// orden de carga sea bootstrap → Radzen → tokens.css → app.css y no se descargue el tema que no se usa.
//
// - Siempre escribe data-theme y data-bs-theme en <html> (Bootstrap 5.3 usa data-bs-theme).
// - Sin preferencia guardada sigue a prefers-color-scheme (y sus cambios en vivo); si el sistema no dice nada, oscuro.
// - toggleTheme() devuelve el tema nuevo y lo guarda en localStorage("theme").
(function () {
    var KEY = 'theme';
    var root = document.documentElement;
    var RADZEN = {
        light: '_content/Radzen.Blazor/css/default.css',
        dark: '_content/Radzen.Blazor/css/dark.css'
    };
    var THEME_COLOR = { light: '#f4f4f2', dark: '#16140f' };

    function readStored() {
        try {
            var t = localStorage.getItem(KEY);
            return t === 'light' || t === 'dark' ? t : null;
        } catch (e) {
            return null;
        }
    }

    function systemTheme() {
        return window.matchMedia && window.matchMedia('(prefers-color-scheme: light)').matches ? 'light' : 'dark';
    }

    var radzenLink = null;

    function swapRadzen(theme) {
        var href = RADZEN[theme];
        if (!radzenLink || radzenLink.getAttribute('href') === href) return;
        // La hoja nueva se añade al lado y la vieja se quita al cargar la nueva: sin parpadeo de componentes sin estilo
        var old = radzenLink;
        var next = old.cloneNode(false);
        next.setAttribute('href', href);
        next.onload = next.onerror = function () {
            if (old.parentNode) old.parentNode.removeChild(old);
        };
        old.parentNode.insertBefore(next, old.nextSibling);
        radzenLink = next;
    }

    function apply(theme) {
        root.setAttribute('data-theme', theme);
        root.setAttribute('data-bs-theme', theme);
        swapRadzen(theme);
        var meta = document.querySelector('meta[name="theme-color"]');
        if (meta) meta.setAttribute('content', THEME_COLOR[theme]);
        return theme;
    }

    var initial = readStored() || systemTheme();

    radzenLink = document.createElement('link');
    radzenLink.rel = 'stylesheet';
    radzenLink.id = 'radzen-theme';
    radzenLink.href = RADZEN[initial];
    var here = document.currentScript;
    if (here && here.parentNode) {
        here.parentNode.insertBefore(radzenLink, here.nextSibling);
    } else {
        document.head.appendChild(radzenLink);
    }
    apply(initial);

    if (window.matchMedia) {
        var mq = window.matchMedia('(prefers-color-scheme: light)');
        var onSystemChange = function () {
            if (!readStored()) apply(mq.matches ? 'light' : 'dark');
        };
        if (mq.addEventListener) mq.addEventListener('change', onSystemChange);
        else if (mq.addListener) mq.addListener(onSystemChange);
    }

    window.themeManager = {
        getTheme: function () {
            return root.getAttribute('data-theme') || 'dark';
        },
        setTheme: function (theme) {
            if (theme !== 'light' && theme !== 'dark') return this.getTheme();
            try { localStorage.setItem(KEY, theme); } catch (e) { /* almacenamiento bloqueado: solo esta sesión */ }
            return apply(theme);
        },
        toggleTheme: function () {
            return this.setTheme(this.getTheme() === 'dark' ? 'light' : 'dark');
        },
        // Compatibilidad: antes cada index.html la llamaba al cargar
        initTheme: function () {
            return apply(readStored() || systemTheme());
        }
    };

    // Idioma del documento (<html lang>). Valor inicial desde la preferencia guardada; el servicio de traducciones
    // puede llamar a qrDocument.setLanguage(code) al cambiar de idioma.
    window.qrDocument = {
        isVisible: function () {
            return document.visibilityState !== 'hidden';
        },
        setLanguage: function (code) {
            if (code && /^[a-z]{2,3}(-[A-Za-z0-9]{2,8})?$/.test(code)) root.setAttribute('lang', code);
        }
    };
    try {
        var lang = localStorage.getItem('preferredLanguage');
        if (lang && /^[a-z]{2,3}(-[A-Za-z0-9]{2,8})?$/.test(lang)) root.setAttribute('lang', lang);
    } catch (e) { /* sin almacenamiento: queda el lang del HTML */ }
})();
