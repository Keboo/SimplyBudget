/* global self, caches */
// Retire the previously installed offline worker; new installations do not register one.
self.addEventListener('install', event => event.waitUntil(self.skipWaiting()))

self.addEventListener('activate', event => {
  event.waitUntil((async () => {
    await self.registration.unregister()
    const cacheNames = await caches.keys()
    await Promise.all(cacheNames
      .filter(name => name === `workbox-precache-v2-${self.registration.scope}` || name === 'google-fonts-cache' || name === 'gstatic-fonts-cache')
      .map(name => caches.delete(name)))
    const clients = await self.clients.matchAll({ type: 'window' })
    await Promise.all(clients.map(client => client.navigate(client.url)))
  })())
})
