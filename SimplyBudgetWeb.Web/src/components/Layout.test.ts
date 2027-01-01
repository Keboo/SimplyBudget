import { afterEach, describe, expect, it, vi } from 'vitest'
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import { createRouter, createMemoryHistory } from 'vue-router'
import { createPinia, disposePinia, type Pinia } from 'pinia'
import { createVuetify } from 'vuetify'
import * as components from 'vuetify/components'
import * as directives from 'vuetify/directives'
import { usePwaInstallStore } from '@/stores/pwaInstall'
import { useSnackbarStore } from '@/stores/snackbar'
import Layout from './Layout.vue'
import appStyles from '@/index.css?raw'

vi.mock('@/stores/auth', () => ({
  useAuthStore: () => ({ isAuthenticated: true, displayName: 'Household reviewer', logout: vi.fn() }),
}))
let pinia: Pinia | undefined
enableAutoUnmount(unmount => afterEach(() => {
  unmount()
  if (pinia) disposePinia(pinia)
  pinia = undefined
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
  document.body.innerHTML = ''
}))

async function mountLayout(path: string, width = 390, theme = 'light', beforeMount?: () => void) {
  vi.stubGlobal('innerWidth', width)
  vi.stubGlobal('visualViewport', { addEventListener: vi.fn(), removeEventListener: vi.fn(), width, height: 844, offsetTop: 0, offsetLeft: 0 })
  pinia = createPinia()
  usePwaInstallStore(pinia)
  beforeMount?.()
  const router = createRouter({
    history: createMemoryHistory(),
    routes: ['/budget', '/history', '/pending-expenses', '/receipts', '/settings', '/import']
      .map(path => ({ path, component: { template: '<div>Page content</div>' } })),
  })
  await router.push(path)
  await router.isReady()
  const wrapper = mount({ components: { Layout }, template: '<v-app><Layout /></v-app>' }, {
    attachTo: document.body,
    global: { plugins: [pinia, router, createVuetify({ components, directives, theme: { defaultTheme: theme } })] },
  })
  await flushPromises()
  return { wrapper, router }
}

describe('install app in the header', () => {
  const installButton = 'header button[aria-label="Install app"]'

  function announceInstallPrompt(prompt: () => Promise<{ outcome: 'accepted' | 'dismissed' }>) {
    const event = Object.assign(new Event('beforeinstallprompt', { cancelable: true }), { prompt })
    window.dispatchEvent(event)
    return event
  }

  it.each([390, 1280])('offers the native prompt in the header at width %i, even if it arrived before mount', async (width) => {
    const prompt = vi.fn().mockResolvedValue({ outcome: 'accepted' })
    const { wrapper } = await mountLayout('/budget', width, 'light', () => {
      expect(announceInstallPrompt(prompt).defaultPrevented).toBe(true)
    })
    const button = wrapper.get(installButton)
    expect(button.element).toBe(wrapper.get('header .v-toolbar__content > :last-child').element)
    expect(prompt).not.toHaveBeenCalled()
    if (width === 1280) expect(button.text()).toBe('Install app')

    await button.trigger('click')
    await flushPromises()
    expect(prompt).toHaveBeenCalledOnce()
    expect(wrapper.find(installButton).exists()).toBe(false)
  })

  it('does not reuse a dismissed prompt, and hides the action if installed from the browser', async () => {
    const { wrapper } = await mountLayout('/budget')
    expect(wrapper.find(installButton).exists()).toBe(false)

    const prompt = vi.fn().mockResolvedValue({ outcome: 'dismissed' })
    announceInstallPrompt(prompt)
    await flushPromises()
    await wrapper.get(installButton).trigger('click')
    await flushPromises()
    expect(prompt).toHaveBeenCalledOnce()
    expect(wrapper.find(installButton).exists()).toBe(false)

    announceInstallPrompt(vi.fn())
    await flushPromises()
    expect(wrapper.find(installButton).exists()).toBe(true)
    window.dispatchEvent(new Event('appinstalled'))
    await flushPromises()
    expect(wrapper.find(installButton).exists()).toBe(false)
  })

  it('notifies the user if the browser fails to open its prompt', async () => {
    const { wrapper } = await mountLayout('/budget')
    announceInstallPrompt(vi.fn().mockRejectedValue(new Error('Prompt not available')))
    await flushPromises()
    await wrapper.get(installButton).trigger('click')
    await flushPromises()
    expect(useSnackbarStore(pinia).messages).toEqual([
      expect.objectContaining({ text: expect.stringContaining('Try installing from your browser menu'), variant: 'error' }),
    ])
  })

  it.each([
    ['iPhone', 'In Safari', 'Add to Home Screen'],
    ['Macintosh', 'In Safari', 'Add to Home Screen'],
    ['Android', 'Open your browser menu', 'Add to Home screen'],
  ])('shows manual home-screen steps for %s with touch when there is no native prompt', async (userAgent, menu, action) => {
    vi.stubGlobal('navigator', { userAgent, maxTouchPoints: 5 })
    const { wrapper } = await mountLayout('/budget')
    await wrapper.get(installButton).trigger('click')
    await flushPromises()
    const dialog = document.querySelector('[role="dialog"][aria-labelledby="install-app-title"]')
    expect(dialog?.textContent).toContain(menu)
    expect(dialog?.textContent).toContain(action)
  })

  it('does not offer installation when launched as a standalone app', async () => {
    vi.spyOn(navigator, 'userAgent', 'get').mockReturnValue('iPad')
    const matchMedia = window.matchMedia.bind(window)
    vi.spyOn(window, 'matchMedia').mockImplementation(query => {
      const result = matchMedia(query)
      if (query === '(display-mode: standalone)') Object.defineProperty(result, 'matches', { value: true })
      return result
    })
    const { wrapper } = await mountLayout('/budget')
    expect(wrapper.find(installButton).exists()).toBe(false)
  })
})

describe('phone navigation', () => {
  it.each([
    ['/budget', 'Budget'],
    ['/history', 'More'],
    ['/pending-expenses', 'Pending Expenses'],
    ['/receipts', 'Receipts'],
    ['/settings', 'More'],
    ['/import', 'More'],
  ])('keeps only the current destination active on %s, even while More is open', async (path, label) => {
    const { wrapper } = await mountLayout(path)
    const activeLabels = () => wrapper.findAll('.phone-navigation .v-btn--active')
      .map(button => button.attributes('aria-label'))
    expect(activeLabels()).toEqual([label])

    await wrapper.get('[aria-label="More"]').trigger('click')
    await flushPromises()
    expect(activeLabels()).toEqual([label])
  })

  it('shows the main destinations directly and keeps Expenses and account controls in More', async () => {
    const { wrapper, router } = await mountLayout('/budget?month=2026-02')
    expect(wrapper.findAll('.phone-navigation .v-btn').map(button => button.attributes('aria-label')))
      .toEqual(['Budget', 'Pending Expenses', 'Receipts', 'More'])
    const pending = wrapper.get<HTMLAnchorElement>('[aria-label="Pending Expenses"]')
    expect(pending.attributes('href')).toBe('/pending-expenses?month=2026-02')
    await pending.trigger('click')
    await flushPromises()
    await vi.waitFor(() => expect(router.currentRoute.value.fullPath).toBe('/pending-expenses?month=2026-02'))
    expect(wrapper.get('header').text()).toBe('Pending Expenses')
    expect(pending.classes()).toContain('v-btn--active')
    await wrapper.get('[aria-label="More"]').trigger('click')
    await flushPromises()
    const dialog = document.querySelector('[role="dialog"]')!
    const expenses = dialog.querySelector<HTMLAnchorElement>('a[href="/history?month=2026-02"]')
    expect(expenses?.textContent).toContain('Expenses')
    expect(dialog.textContent).toContain('Household reviewer')
    expect(dialog.textContent).toContain('Sign out')
    expect(dialog.querySelector('a[href="/settings"]')).not.toBeNull()
    expect(dialog.querySelector('a[href="/import"]')).not.toBeNull()
    expenses!.click()
    await flushPromises()
    await vi.waitFor(() => expect(router.currentRoute.value.fullPath).toBe('/history?month=2026-02'))
    expect(wrapper.get('[aria-label="More"]').classes()).toContain('v-btn--active')
    await wrapper.get('[aria-label="More"]').trigger('click')
    await flushPromises()
    document.querySelector<HTMLAnchorElement>('a[href="/settings"]')!.click()
    await flushPromises()
    await vi.waitFor(() => expect(router.currentRoute.value.path).toBe('/settings'))
    expect(wrapper.get('header').text()).toBe('Settings')
  })
})

describe('dark navigation link colors', () => {
  it.each([390, 1280])('does not give inactive navigation links the text-link color at width %i', async (width) => {
    const { wrapper } = await mountLayout('/receipts', width, 'dark')
    const style = document.createElement('style')
    style.textContent = appStyles
    document.body.appendChild(style)
    const textLink = document.createElement('a')
    textLink.href = '/help'
    textLink.textContent = 'Help'
    wrapper.element.appendChild(textLink)
    const textLinkRules = Array.from(style.sheet!.cssRules)
      .filter((rule): rule is CSSStyleRule => rule instanceof CSSStyleRule
        && rule.style.color !== '' && textLink.matches(rule.selectorText))
    expect(textLinkRules.length).toBeGreaterThan(0)

    if (width === 390) {
      await wrapper.get('[aria-label="More"]').trigger('click')
      await flushPromises()
    }

    const inactiveLinks = document.querySelectorAll('a.v-btn:not(.v-btn--active), a.v-list-item:not(.v-list-item--active)')
    expect(inactiveLinks.length).toBeGreaterThan(0)
    for (const link of inactiveLinks) {
      for (const rule of textLinkRules) {
        expect(link.matches(rule.selectorText), link.textContent ?? '').toBe(false)
      }
    }
  })
})
