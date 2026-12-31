const DB_NAME = 'QuimeraReaderDB';
const DB_VERSION = 1;

function getDb() {
    return new Promise((resolve, reject) => {
        const request = indexedDB.open(DB_NAME, DB_VERSION);
        request.onupgradeneeded = (event) => {
            const db = event.target.result;
            if (!db.objectStoreNames.contains('books')) {
                db.createObjectStore('books', { keyPath: 'id' });
            }
            if (!db.objectStoreNames.contains('book_files')) {
                db.createObjectStore('book_files', { keyPath: 'id' });
            }
            if (!db.objectStoreNames.contains('sync_queue')) {
                db.createObjectStore('sync_queue', { keyPath: 'id', autoIncrement: true });
            }
        };
        request.onsuccess = () => resolve(request.result);
        request.onerror = () => reject(request.error);
    });
}

// URL blob: creadas por getFileUrl, por "libro:tipo"; el lector las libera al cerrarse (releaseFileUrls)
const objectUrls = new Map();

function revokeUrls(prefix) {
    for (const [key, url] of objectUrls) {
        if (prefix === null || key.startsWith(prefix)) {
            try { URL.revokeObjectURL(url); } catch (e) { }
            objectUrls.delete(key);
        }
    }
}

/** Cambia el registro de archivos de un libro dentro de una transacción. */
async function updateFiles(bookId, change) {
    const db = await getDb();
    return new Promise((resolve, reject) => {
        const tx = db.transaction('book_files', 'readwrite');
        const store = tx.objectStore('book_files');
        const getReq = store.get(bookId);
        getReq.onsuccess = () => {
            const data = getReq.result || { id: bookId };
            change(data);
            store.put(data);
        };
        tx.oncomplete = () => resolve(true);
        tx.onerror = tx.onabort = () => reject(tx.error);
    });
}

/** Safari a veces no sabe guardar un Blob ("Error preparing Blob/File data…"): entonces se guardan sus bytes. */
async function storeBlob(bookId, field, blob) {
    try {
        await updateFiles(bookId, data => { data[field] = blob; });
    } catch (e) {
        if (e && e.name === 'QuotaExceededError') throw e;
        const bytes = await blob.arrayBuffer();
        await updateFiles(bookId, data => { data[field] = { bytes: bytes, type: blob.type }; });
    }
}

const toBlob = stored => stored instanceof Blob ? stored : new Blob([stored.bytes], { type: stored.type });

window.quimeraIndexedDb = {
    /** Libera las URL blob: de un libro (al salir del lector). Sin bookId, todas. */
    releaseFileUrls: function(bookId) {
        revokeUrls(bookId === undefined || bookId === null ? null : bookId + ':');
    },

    saveBook: async function(bookJson) {
        const db = await getDb();
        return new Promise((resolve, reject) => {
            const tx = db.transaction('books', 'readwrite');
            const store = tx.objectStore('books');
            store.put(JSON.parse(bookJson));
            tx.oncomplete = () => resolve(true);
            tx.onerror = () => reject(tx.error);
        });
    },
    
    getBook: async function(bookId) {
        const db = await getDb();
        return new Promise((resolve, reject) => {
            const tx = db.transaction('books', 'readonly');
            const store = tx.objectStore('books');
            const request = store.get(bookId);
            request.onsuccess = () => resolve(request.result ? JSON.stringify(request.result) : null);
            request.onerror = () => reject(tx.error);
        });
    },

    getAllBooks: async function() {
        const db = await getDb();
        return new Promise((resolve, reject) => {
            const tx = db.transaction('books', 'readonly');
            const store = tx.objectStore('books');
            const request = store.getAll();
            request.onsuccess = () => resolve(JSON.stringify(request.result || []));
            request.onerror = () => reject(tx.error);
        });
    },

    deleteBook: async function(bookId) {
        revokeUrls(bookId + ':');
        const db = await getDb();
        return new Promise((resolve, reject) => {
            const tx = db.transaction(['books', 'book_files'], 'readwrite');
            tx.objectStore('books').delete(bookId);
            tx.objectStore('book_files').delete(bookId);
            tx.oncomplete = () => resolve(true);
            tx.onerror = () => reject(tx.error);
        });
    },

    downloadFileToDb: async function(bookId, fileType, url) {
        if (!url || url.startsWith('blob:')) return url;
        revokeUrls(bookId + ':' + fileType);
        try {
            const response = await fetch(url);
            if (!response.ok) return url; // la URL original = no se descargó
            await storeBlob(bookId, fileType, await response.blob());
            return 'blob:' + bookId + ':' + fileType;
        } catch (e) {
            console.error('Error downloading to indexeddb', e);
            return url;
        }
    },

    saveFile: async function(bookId, fileType, arrayBuffer, mimeType) {
        revokeUrls(bookId + ':' + fileType); // la URL anterior apuntaba al archivo viejo
        await storeBlob(bookId, fileType, new Blob([arrayBuffer], { type: mimeType }));
        return true;
    },

    getFileUrl: async function(bookId, fileType) {
        const db = await getDb();
        return new Promise((resolve, reject) => {
            const tx = db.transaction('book_files', 'readonly');
            const store = tx.objectStore('book_files');
            const request = store.get(bookId);
            
            request.onsuccess = () => {
                if (request.result && request.result[fileType]) {
                    // Una URL por archivo y libro, reutilizada mientras siga abierto: antes cada llamada creaba otra
                    // (unos 90 MB de audio por libro) y ninguna se liberaba
                    const key = bookId + ':' + fileType;
                    const cached = objectUrls.get(key);
                    if (cached) { resolve(cached); return; }
                    const url = URL.createObjectURL(toBlob(request.result[fileType]));
                    objectUrls.set(key, url);
                    resolve(url);
                } else {
                    resolve(null);
                }
            };
            request.onerror = () => reject(tx.error);
        });
    },
    
    // ---- Páginas de cómics (y otros libros de páginas) sin conexión: "page0", "page1"… y su índice en "pagesIndex" ----

    /** Guarda el índice de páginas (JSON) una vez bajadas todas: marca el libro como completo. */
    savePagesIndex: async function(bookId, indexJson) {
        const db = await getDb();
        return new Promise((resolve, reject) => {
            const tx = db.transaction('book_files', 'readwrite');
            const store = tx.objectStore('book_files');
            const getReq = store.get(bookId);
            getReq.onsuccess = () => {
                const data = getReq.result || { id: bookId };
                data.pagesIndex = indexJson;
                const putReq = store.put(data);
                putReq.onsuccess = () => resolve(true);
                putReq.onerror = () => reject(putReq.error);
            };
            getReq.onerror = () => reject(getReq.error);
        });
    },

    /** Qué páginas hay ya guardadas (para seguir una descarga interrumpida) y si el índice está. */
    getPagesState: async function(bookId) {
        const db = await getDb();
        return new Promise((resolve, reject) => {
            const request = db.transaction('book_files', 'readonly').objectStore('book_files').get(bookId);
            request.onsuccess = () => {
                const data = request.result || {};
                const pages = Object.keys(data).filter(k => /^page\d+$/.test(k) && data[k]).map(k => parseInt(k.substring(4)));
                resolve({ index: data.pagesIndex || null, pages: pages });
            };
            request.onerror = () => reject(request.error);
        });
    },

    /** El índice y una URL blob: por página, o null si el libro no está completo. */
    getPageSet: async function(bookId) {
        const db = await getDb();
        return new Promise((resolve, reject) => {
            const request = db.transaction('book_files', 'readonly').objectStore('book_files').get(bookId);
            request.onsuccess = () => {
                const data = request.result;
                if (!data || !data.pagesIndex) { resolve(null); return; }
                const count = JSON.parse(data.pagesIndex).pageCount;
                const urls = [];
                for (let i = 0; i < count; i++) {
                    const blob = data['page' + i];
                    if (!blob) { resolve(null); return; }
                    const key = bookId + ':page' + i;
                    let url = objectUrls.get(key);
                    if (!url) { url = URL.createObjectURL(toBlob(blob)); objectUrls.set(key, url); }
                    urls.push(url);
                }
                resolve({ index: data.pagesIndex, urls: urls });
            };
            request.onerror = () => reject(request.error);
        });
    },

    deletePages: async function(bookId) {
        revokeUrls(bookId + ':page');
        const db = await getDb();
        return new Promise((resolve, reject) => {
            const tx = db.transaction('book_files', 'readwrite');
            const store = tx.objectStore('book_files');
            const getReq = store.get(bookId);
            getReq.onsuccess = () => {
                const data = getReq.result;
                if (!data) { resolve(true); return; }
                for (const key of Object.keys(data)) if (/^page\d+$/.test(key) || key === 'pagesIndex') delete data[key];
                const putReq = store.put(data);
                putReq.onsuccess = () => resolve(true);
                putReq.onerror = () => reject(putReq.error);
            };
            getReq.onerror = () => reject(getReq.error);
        });
    },

    // Sync Queue logic
    enqueueSync: async function(actionJson) {
        const db = await getDb();
        return new Promise((resolve, reject) => {
            const tx = db.transaction('sync_queue', 'readwrite');
            const store = tx.objectStore('sync_queue');
            store.add(JSON.parse(actionJson));
            tx.oncomplete = () => resolve(true);
            tx.onerror = () => reject(tx.error);
        });
    },
    
    getSyncQueue: async function() {
        const db = await getDb();
        return new Promise((resolve, reject) => {
            const tx = db.transaction('sync_queue', 'readonly');
            const store = tx.objectStore('sync_queue');
            const request = store.getAll();
            request.onsuccess = () => resolve(JSON.stringify(request.result || []));
            request.onerror = () => reject(tx.error);
        });
    },
    
    dequeueSync: async function(id) {
        const db = await getDb();
        return new Promise((resolve, reject) => {
            const tx = db.transaction('sync_queue', 'readwrite');
            const store = tx.objectStore('sync_queue');
            store.delete(id);
            tx.oncomplete = () => resolve(true);
            tx.onerror = () => reject(tx.error);
        });
    }
};

window.quimeraNetwork = {
    isOnline: function() {
        return navigator.onLine;
    },
    /** false si no hay red o si la página salió del dispositivo porque el servidor no contestó (service worker). */
    startedOnline: function() {
        return navigator.onLine && document.documentElement.dataset.server !== 'down';
    },
    registerListener: function(dotNetRef) {
        window.addEventListener('online', () => dotNetRef.invokeMethodAsync('OnNetworkStateChangedJS', true));
        window.addEventListener('offline', () => dotNetRef.invokeMethodAsync('OnNetworkStateChangedJS', false));
    }
};

// Últimas respuestas del servidor (WebResponseCache). Base aparte: no obliga a migrar la de los libros.
window.quimeraResponseCache = (() => {
    const STORE = 'responses';
    const MAX_ENTRIES = 600, MAX_BYTES = 60 * 1024 * 1024, PRUNE_EVERY = 40;
    let opening = null, writes = 0;

    const open = () => opening ??= new Promise((resolve, reject) => {
        const request = indexedDB.open('QuimeraReaderCache', 1);
        request.onupgradeneeded = () => request.result.createObjectStore(STORE, { keyPath: 'key' }).createIndex('at', 'at');
        request.onsuccess = () => {
            const db = request.result;
            db.onversionchange = () => { db.close(); opening = null; };
            db.onclose = () => { opening = null; }; // iOS la cierra con la app en segundo plano
            resolve(db);
        };
        request.onerror = () => { opening = null; reject(request.error); };
    });

    const run = async (mode, action) => {
        const db = await open();
        return new Promise((resolve, reject) => {
            const tx = db.transaction(STORE, mode);
            const request = action(tx.objectStore(STORE));
            tx.oncomplete = () => resolve(request?.result);
            tx.onerror = tx.onabort = () => reject(tx.error);
        });
    };

    // Fuera las menos recientes hasta quedar dentro de los límites
    const prune = () => run('readwrite', store => {
        let count = 0, bytes = 0;
        store.index('at').openCursor(null, 'prev').onsuccess = e => {
            const cursor = e.target.result;
            if (!cursor) return;
            count++; bytes += cursor.value.body.byteLength;
            if (count > MAX_ENTRIES || bytes > MAX_BYTES) cursor.delete();
            cursor.continue();
        };
    });

    return {
        get: async key => (await run('readonly', store => store.get(key)))?.body ?? null,
        set: async (key, body) => {
            await run('readwrite', store => store.put({ key, body, at: Date.now() }));
            if (++writes % PRUNE_EVERY === 0) await prune();
        },
        remove: key => run('readwrite', store => store.delete(key)).then(() => { }),
        /** Al cambiar de usuario. Las portadas las guarda el service worker. */
        clear: async () => {
            if ('caches' in window) caches.delete('qr-covers').catch(() => { });
            await run('readwrite', store => store.clear());
        }
    };
})();
