import type { DesktopPluginComposerSurfaceContext, DesktopPluginHost } from '@dotcraft/plugin'

export const BACKEND_ID = 'claude-code'
const REFRESH_INTERVAL_MS = 5 * 60_000

export interface ClaudeLimit {
  readonly kind: string
  readonly resetAt: string | null
}

export function claudeProviderId({ provider }: DesktopPluginComposerSurfaceContext): string | null {
  return provider?.backendId === BACKEND_ID ? provider.id : null
}

export interface UsageFeed {
  get(providerId: string): ClaudeLimit | null
  watch(providerId: string, listener: () => void): () => void
}

export function startUsageFeed(host: DesktopPluginHost): UsageFeed & { dispose(): void } {
  const limits = new Map<string, ClaudeLimit>()
  const listeners = new Map<string, Set<() => void>>()
  const pending = new Set<string>()

  async function refresh(providerId: string): Promise<void> {
    if (pending.has(providerId)) return
    pending.add(providerId)
    try {
      const result = await host.appServer.request('provider/auth/usage', { providerId }, 30_000)
      if (result.available && result.limitReachedKind) {
        const window = result.limitReachedKind === 'seven_day' ? result.secondary : result.primary
        limits.set(providerId, { kind: result.limitReachedKind, resetAt: window?.resetAt ?? null })
      } else {
        limits.delete(providerId)
      }
      for (const listener of listeners.get(providerId) ?? []) listener()
    } catch {
      return
    } finally {
      pending.delete(providerId)
    }
  }

  const refreshWatched = (): void => {
    for (const providerId of listeners.keys()) void refresh(providerId)
  }
  const stops = [
    host.appServer.onNotification('turn/completed', refreshWatched),
    host.appServer.onNotification('turn/failed', refreshWatched)
  ]
  const timer = setInterval(refreshWatched, REFRESH_INTERVAL_MS)

  return {
    get: (providerId) => limits.get(providerId) ?? null,
    watch(providerId, listener) {
      const set = listeners.get(providerId) ?? new Set()
      listeners.set(providerId, set)
      set.add(listener)
      if (set.size === 1) void refresh(providerId)
      return () => {
        set.delete(listener)
        if (set.size === 0) listeners.delete(providerId)
      }
    },
    dispose() {
      clearInterval(timer)
      for (const stop of stops) stop()
      listeners.clear()
    }
  }
}
