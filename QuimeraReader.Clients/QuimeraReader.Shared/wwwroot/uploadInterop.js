// Subidas desde el navegador (solo web). El navegador manda el File con XMLHttpRequest: informa del progreso real de
// red, no tiene el límite de tiempo del HttpClient de la app y sigue aunque se cambie de página dentro de la app.

const selections = new Map(); // token -> File[] (la selección se copia: el input se reutiliza en la siguiente)
const requests = new Map();   // id de subida -> XMLHttpRequest
let nextToken = 0;

export function snapshot(inputId) {
    const input = document.getElementById(inputId);
    if (!input || !input.files || input.files.length === 0) return null;
    const token = `s${++nextToken}`;
    selections.set(token, Array.from(input.files));
    // Elegir otra vez los mismos archivos vuelve a disparar el cambio
    try { input.value = ''; } catch { /* algunos navegadores no lo permiten */ }
    return token;
}

export function upload(token, index, url, dotnet, id) {
    const files = selections.get(token);
    const file = files && files[index];
    if (!file) return Promise.resolve({ status: 0, body: 'file not found', aborted: false });

    return new Promise(resolve => {
        const xhr = new XMLHttpRequest();
        requests.set(id, xhr);
        let lastReport = 0;

        const done = result => {
            requests.delete(id);
            files[index] = null; // libera la memoria del File en cuanto se terminó
            if (files.every(f => f === null)) selections.delete(token);
            resolve(result);
        };

        xhr.upload.onprogress = e => {
            const now = Date.now();
            if (now - lastReport < 200 && e.loaded < e.total) return;
            lastReport = now;
            dotnet.invokeMethodAsync('OnWebUploadProgress', id, e.loaded, e.total || file.size, false).catch(() => { });
        };
        // Todo enviado: queda la respuesta del servidor (guarda el libro y lee sus metadatos)
        xhr.upload.onload = () => dotnet.invokeMethodAsync('OnWebUploadProgress', id, file.size, file.size, true).catch(() => { });
        xhr.onload = () => done({ status: xhr.status, body: xhr.responseText, aborted: false });
        xhr.onerror = () => done({ status: 0, body: 'network error', aborted: false });
        xhr.ontimeout = () => done({ status: 0, body: 'timeout', aborted: false });
        xhr.onabort = () => done({ status: 0, body: null, aborted: true });

        const form = new FormData();
        form.append('file', file, file.name);
        xhr.open('POST', url, true);
        xhr.withCredentials = true; // la sesión de la web va en la cookie
        xhr.send(form);
    });
}

export function abort(id) {
    const xhr = requests.get(id);
    if (xhr) xhr.abort();
}
