const CACHE_NAME = 'annanext-web-v8';
const SHELL_ASSETS = [
  '/web/',
  '/web/index.html',
  '/web/styles.css',
  '/web/hub-client.js',
  '/web/onebot-client.js',
  '/web/app.js',
  '/web/manifest.json',
  '/web/icon.png'
];

self.addEventListener('install', (event) => {
  event.waitUntil(
    caches.open(CACHE_NAME).then((cache) => cache.addAll(SHELL_ASSETS)).then(() => self.skipWaiting())
  );
});

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches.keys().then((keys) =>
      Promise.all(keys.filter((k) => k !== CACHE_NAME).map((k) => caches.delete(k)))
    ).then(() => self.clients.claim())
  );
});

self.addEventListener('fetch', (event) => {
  const req = event.request;
  if (req.method !== 'GET') return;

  const url = new URL(req.url);
  // Never cache WebSocket upgrades, dynamic media with HMAC tokens, or admin setup endpoints.
  if (url.origin !== self.location.origin) return;
  if (!url.pathname.startsWith('/web/')) return;

  event.respondWith(
    fetch(req)
      .then((resp) => {
        if (resp && resp.status === 200 && resp.type === 'basic') {
          const copy = resp.clone();
          caches.open(CACHE_NAME).then((cache) => cache.put(req, copy));
        }
        return resp;
      })
      .catch(() => caches.match(req).then((cached) => cached || caches.match('/web/index.html')))
  );
});
