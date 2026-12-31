// Guarda la web en el dispositivo para que abra sin conexión. Con servidor manda siempre el servidor:
// - Al entrar se pide index.html. Si es el mismo que el guardado, todo lo demás sale del dispositivo; si es otro
//   (el servidor se actualizó), todo sale del servidor. Nunca se mezclan archivos de dos versiones.
// - Si el servidor no contesta, se abre lo guardado.
// Los datos de /api no pasan por aquí (los guarda la app), salvo las portadas.
self.importScripts('./service-worker-assets.js');

const SHELL_PREFIX = 'qr-shell-';
const SHELL = SHELL_PREFIX + self.assetsManifest.version;
const COVERS = 'qr-covers';
const MAX_COVERS = 1500;
const NAVIGATION_TIMEOUT = 4000; // lo mismo que espera la app antes de dar por caído al servidor
const PARALLEL_DOWNLOADS = 6;

const EXCLUDED = [
    /\.pdb$/, /\.map$/, /\.woff$/, /\/LICENSE$/, /^service-worker/,
    // Temas y variantes que la app no usa (20 MB): solo hacen falta los que ponen index.html y theme.js
    /^_content\/Radzen\.Blazor\/css\/(?!(default|dark)\.css$)/,
    /^lib\/bootstrap\/(?!dist\/css\/bootstrap\.min\.css$)/
];
const FINGERPRINTED = /^_framework\/.*\.[a-z0-9]{10,}\.[a-z]+$/;
const COVER_PATH = /\/api\/media\/books\/\d+\/cover$/i;

const scope = new URL('./', self.location).href;
const indexUrl = new URL('index.html', scope).href;
const assets = self.assetsManifest.assets.filter(a => !EXCLUDED.some(p => p.test(a.url)));
const assetUrls = new Set(assets.map(a => new URL(a.url, scope).href));

// Páginas abiertas con el index.html guardado: sus archivos salen del dispositivo sin preguntar
const pagesFromDevice = new Set();

self.addEventListener('install', event => event.waitUntil(install()));
self.addEventListener('activate', event => event.waitUntil(activate()));
self.addEventListener('fetch', event => {
    const request = event.request;
    if (request.method !== 'GET') return;
    const url = new URL(request.url);
    if (url.origin !== self.location.origin) return;

    if (COVER_PATH.test(url.pathname)) {
        if (request.mode !== 'navigate') event.respondWith(cover(event, url));
        return;
    }
    if (url.pathname.toLowerCase().startsWith('/api/')) return;

    const file = url.origin + url.pathname; // sin ?v=: la versión ya la lleva el nombre de la caché
    if (request.mode === 'navigate') event.respondWith(page(event));
    else if (assetUrls.has(file)) event.respondWith(asset(event, file));
});

async function install() {
    const cache = await caches.open(SHELL);
    const pending = [];
    for (const item of assets) if (!await cache.match(new URL(item.url, scope).href)) pending.push(item);

    // La comprobación de integridad evita guardar una mezcla si el servidor se actualiza a mitad: la instalación
    // falla entera, sigue valiendo lo anterior y se reintenta en la próxima visita
    const worker = async () => {
        for (let item = pending.shift(); item; item = pending.shift()) {
            const url = new URL(item.url, scope).href;
            const fixed = FINGERPRINTED.test(item.url);
            const saved = fixed ? await caches.match(url) : null;
            if (saved) { await cache.put(url, saved); continue; }
            const response = await fetch(new Request(url, { integrity: item.hash, cache: fixed ? 'default' : 'no-cache' }));
            if (!response.ok) throw new Error(`${item.url}: ${response.status}`);
            await cache.put(url, response);
        }
    };
    await Promise.all(Array.from({ length: PARALLEL_DOWNLOADS }, worker));
    await self.skipWaiting();
}

async function activate() {
    const old = (await caches.keys()).filter(k => (k.startsWith(SHELL_PREFIX) && k !== SHELL) || k.startsWith('offline-cache-'));
    await Promise.all(old.map(k => caches.delete(k)));
    await self.clients.claim();
}

async function page(event) {
    const cache = await caches.open(SHELL);
    const saved = await cache.match(indexUrl);
    if (!saved) return fetch(event.request);

    const remember = () => { if (event.resultingClientId) pagesFromDevice.add(event.resultingClientId); };
    // La página ya sabe que el servidor no contesta: la app no vuelve a esperar por lo mismo (quimeraNetwork.startedOnline)
    const withoutServer = async () => {
        remember();
        const html = (await saved.text()).replace('<html ', '<html data-server="down" ');
        return new Response(html, { headers: { 'Content-Type': 'text/html; charset=utf-8' } });
    };
    let timer;
    const timeout = new Promise(resolve => { timer = setTimeout(resolve, NAVIGATION_TIMEOUT, null); });
    try {
        const response = await Promise.race([fetch(event.request), timeout]);
        // Sin respuesta, o un proxy que contesta por un servidor caído
        if (!response || response.status >= 500) return await withoutServer();
        if (response.ok && await response.clone().text() === await saved.clone().text()) remember();
        return response;
    } catch {
        return await withoutServer();
    } finally {
        clearTimeout(timer);
    }
}

async function asset(event, file) {
    const cache = await caches.open(SHELL);
    if (pagesFromDevice.has(event.clientId)) {
        const saved = await cache.match(file);
        if (saved) return saved;
    }
    try {
        const response = await fetch(event.request);
        if (response.status < 500) return response;
        return await cache.match(file) || response;
    } catch (error) {
        const saved = await cache.match(file);
        if (saved) return saved;
        throw error;
    }
}

async function cover(event, url) {
    const cache = await caches.open(COVERS);
    // Con ?v= la dirección cambia si cambia la portada: la guardada siempre es la buena
    if (url.searchParams.has('v')) {
        const saved = await cache.match(url.href);
        if (saved) return saved;
    }
    try {
        const response = await fetch(event.request);
        if (response.ok && response.type === 'basic') event.waitUntil(saveCover(cache, url.href, response.clone()));
        return response;
    } catch (error) {
        const other = await cache.match(url.href, { ignoreSearch: true }); // la misma portada en otro tamaño
        if (other) return other;
        throw error;
    }
}

let coversSaved = 0;
async function saveCover(cache, url, response) {
    try {
        await cache.put(url, response);
        if (++coversSaved % 50 !== 0) return;
        const keys = await cache.keys(); // de la más antigua a la más nueva
        await Promise.all(keys.slice(0, Math.max(0, keys.length - MAX_COVERS)).map(k => cache.delete(k)));
    } catch { /* sin espacio: la portada se ve igual, solo que no queda guardada */ }
}
