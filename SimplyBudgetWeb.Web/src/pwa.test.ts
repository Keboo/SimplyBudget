/// <reference types="node" />

import { readFileSync, existsSync } from 'node:fs'
import { runInNewContext } from 'node:vm'
import { describe, expect, it, vi } from 'vitest'

describe('home-screen shortcut', () => {
  it('provides a manifest with existing install icons', () => {
    const manifest = JSON.parse(readFileSync('public/manifest.webmanifest', 'utf8'))
    expect(manifest.start_url).toBe('/')
    expect(manifest.display).toBe('standalone')
    for (const size of ['192x192', '512x512']) {
      const icon = manifest.icons.find((entry: { sizes: string }) => entry.sizes === size)
      expect(icon?.type).toBe('image/png')
      expect(existsSync(`public${icon?.src}`)).toBe(true)
    }
  })

  it('retires the old worker and its caches without intercepting requests', async () => {
    const listeners: Record<string, (event: { waitUntil: (promise: Promise<void>) => void }) => void> = {}
    const navigate = vi.fn().mockResolvedValue(undefined)
    const unregister = vi.fn().mockResolvedValue(true)
    const removeCache = vi.fn().mockResolvedValue(true)
    const skipWaiting = vi.fn().mockResolvedValue(undefined)
    runInNewContext(readFileSync('public/sw.js', 'utf8'), {
      self: {
        addEventListener: (type: string, handler: typeof listeners[string]) => { listeners[type] = handler },
        skipWaiting,
        registration: { unregister, scope: 'https://example.test/' },
        clients: { matchAll: vi.fn().mockResolvedValue([{ url: 'https://example.test/', navigate }]) },
      },
      caches: {
        keys: vi.fn().mockResolvedValue(['workbox-precache-v2-https://example.test/', 'google-fonts-cache', 'gstatic-fonts-cache', 'workbox-precache-v2-https://example.test/other/']),
        delete: removeCache,
      },
    })

    listeners.install({ waitUntil: vi.fn() })
    expect(skipWaiting).toHaveBeenCalledOnce()
    let activation!: Promise<void>
    listeners.activate({ waitUntil: promise => { activation = promise } })
    await activation
    expect(unregister).toHaveBeenCalledOnce()
    expect(removeCache.mock.calls.map(([name]) => name)).toEqual([
      'workbox-precache-v2-https://example.test/', 'google-fonts-cache', 'gstatic-fonts-cache',
    ])
    expect(navigate).toHaveBeenCalledWith('https://example.test/')
    expect(listeners.fetch).toBeUndefined()
  })
})
