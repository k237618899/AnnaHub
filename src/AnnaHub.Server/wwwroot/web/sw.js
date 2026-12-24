const CACHE_NAME = 'annanext-web-v15';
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

self.addEventListener('push', (event) => {
  let payload = { title: 'AnnaNext', body: '你有一則新訊息', chat_id: '', url: '/web/' };
  if (event.data) {
    try {
      const parsed = event.data.json();
      if (parsed && typeof parsed === 'object') {
        payload = Object.assign(payload, parsed);
      }
    } catch {
      payload.body = event.data.text() || payload.body;
    }
  }

  event.waitUntil(
    self.registration.showNotification(payload.title || 'AnnaNext', {
      body: payload.body || '',
      icon: '/web/icon.png',
      badge: '/web/icon.png',
      tag: payload.chat_id || 'annahub',
      renotify: true,
      data: {
        url: payload.url || '/web/',
        chat_id: payload.chat_id || ''
      }
    })
  );
});

self.addEventListener('notificationclick', (event) => {
  event.notification.close();
  const data = event.notification.data || {};
  const targetUrl = data.url || '/web/';
  const chatId = data.chat_id || '';

  event.waitUntil(
    self.clients.matchAll({ type: 'window', includeUncontrolled: true }).then((clients) => {
      for (const c of clients) {
        if (c.url && c.url.indexOf('/web/') !== -1 && 'focus' in c) {
          if (chatId) {
            c.postMessage({ type: 'open_chat', chat_id: chatId });
          }
          return c.focus();
        }
      }
      if (self.clients.openWindow) {
        return self.clients.openWindow(targetUrl);
      }
      return undefined;
    })
  );
});
