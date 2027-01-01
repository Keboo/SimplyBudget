import { defineStore } from 'pinia'
import { computed, onScopeDispose, ref, shallowRef } from 'vue'
import { useSnackbarStore } from './snackbar'

interface BeforeInstallPromptEvent extends Event {
  prompt(): Promise<{ outcome: 'accepted' | 'dismissed' }>
}

declare global {
  interface WindowEventMap {
    beforeinstallprompt: BeforeInstallPromptEvent
  }
}

export const usePwaInstallStore = defineStore('pwaInstall', () => {
  const snackbar = useSnackbarStore()
  const displayMode = window.matchMedia('(display-mode: standalone)')
  const standalone = ref(displayMode.matches)
  const launchedFromHomeScreen = 'standalone' in navigator && navigator.standalone === true
  const isIos = /iPhone|iPad|iPod/.test(navigator.userAgent)
    || (navigator.userAgent.includes('Macintosh') && navigator.maxTouchPoints > 1)
  const manualMode = isIos ? 'ios' : /Android/.test(navigator.userAgent) ? 'android' : null

  const installed = ref(false)
  const installing = ref(false)
  const deferredPrompt = shallowRef<BeforeInstallPromptEvent>()
  const mode = computed(() => {
    if (installed.value || standalone.value || launchedFromHomeScreen) return null
    return deferredPrompt.value ? 'native' : manualMode
  })

  function markInstalled() {
    installed.value = true
    deferredPrompt.value = undefined
  }

  const listeners = new AbortController()
  const options = { signal: listeners.signal }
  window.addEventListener('beforeinstallprompt', event => {
    event.preventDefault()
    deferredPrompt.value = event
  }, options)
  window.addEventListener('appinstalled', markInstalled, options)
  displayMode.addEventListener('change', event => {
    standalone.value = event.matches
  }, options)
  onScopeDispose(() => listeners.abort())

  async function promptInstall() {
    const event = deferredPrompt.value
    if (mode.value !== 'native' || !event || installing.value) return

    installing.value = true
    try {
      if ((await event.prompt()).outcome === 'accepted') markInstalled()
    } catch {
      snackbar.enqueueSnackbar('Could not open the install prompt. Try installing from your browser menu.', { variant: 'error' })
    } finally {
      if (deferredPrompt.value === event) deferredPrompt.value = undefined
      installing.value = false
    }
  }

  return { mode, installing, promptInstall }
})
