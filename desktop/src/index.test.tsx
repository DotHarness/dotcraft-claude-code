import { act, cleanup, render, screen } from '@testing-library/react'
import type { ComponentType } from 'react'
import { expect, it } from 'vitest'
import { activate } from './index'

it('shows blocked extra usage after a turn and clears the notice when the limit is lifted', async () => {
  const context = { minimalChrome: false, provider: { id: 'subscription', backendId: 'claude-code' } }
  const surfaces = new Map<string, ComponentType<{ context: typeof context }>>()
  const notifications = new Map<string, () => void>()
  let limitReachedKind: string | null = null
  let dispose: (() => void) | undefined
  void activate({
    environment: { locale: 'en' },
    effect: (start: () => () => void) => { dispose = start() },
    appServer: {
      request: async () => ({ available: true, limitReachedKind }),
      onNotification: (method: string, listener: () => void) => {
        notifications.set(method, listener)
        return () => notifications.delete(method)
      }
    },
    ui: { add: (name: string, component: ComponentType<{ context: typeof context }>) => surfaces.set(name, component) }
  } as never)

  try {
    const Notice = surfaces.get('composer.before')!
    await act(async () => { render(<Notice context={context} />) })
    expect(screen.queryByRole('status')).toBeNull()

    limitReachedKind = 'extra_usage'
    await act(async () => notifications.get('turn/failed')?.())
    expect(screen.getByRole('status')).toBeTruthy()

    limitReachedKind = null
    await act(async () => notifications.get('turn/completed')?.())
    expect(screen.queryByRole('status')).toBeNull()
  } finally {
    cleanup()
    dispose?.()
  }
})
