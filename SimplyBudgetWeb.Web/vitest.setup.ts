class ResizeObserverStub {
  observe() {}
  unobserve() {}
  disconnect() {}
}

globalThis.ResizeObserver ??= ResizeObserverStub as unknown as typeof ResizeObserver

const matchMedia = window.matchMedia.bind(window)
window.matchMedia = (query) => {
  const result = matchMedia(query)
  const minWidth = /^\(min-width: (\d+)px\)$/.exec(query)
  if (minWidth) {
    // jsdom's media queries don't see the innerWidth stub used by responsive tests.
    const breakpoint = Number(minWidth[1])
    Object.defineProperty(result, 'matches', { get: () => window.innerWidth >= breakpoint })
  }
  return result
}
