// En desarrollo no se guarda nada: los cambios se verían una recarga tarde. Al publicar lo sustituye service-worker.published.js.
self.addEventListener('install', () => self.skipWaiting());
