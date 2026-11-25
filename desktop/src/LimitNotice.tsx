import type { DesktopPluginHost } from '@dotcraft/plugin'
import { useEffect, useState, useSyncExternalStore, type JSX } from 'react'
import { formatDuration, stringsFor, type Strings } from './i18n'
import type { ClaudeLimit, UsageFeed } from './usage'

export function LimitNotice({ host, feed, providerId }: { host: DesktopPluginHost; feed: UsageFeed; providerId: string }): JSX.Element | null {
  const [, setRevision] = useState(0)
  useEffect(() => feed.watch(providerId, () => setRevision((value) => value + 1)), [feed, providerId])
  const limit = feed.get(providerId)
  if (!limit) return null
  return <ReachedLimit limit={limit} strings={stringsFor(host.environment.locale)} />
}

function ReachedLimit({ limit, strings }: { limit: ClaudeLimit; strings: Strings }): JSX.Element {
  const now = useSyncExternalStore(watchClock, currentTime)
  const remaining = limit.resetAt ? Date.parse(limit.resetAt) - now : NaN
  const resets = Number.isFinite(remaining) ? formatDuration(Math.max(0, remaining), strings) : null
  const message = limit.kind === 'extra_usage'
    ? strings.extraUsageBlocked(resets)
    : strings.limitReached(limit.kind === 'seven_day' ? strings.weekly : strings.session,
      limit.kind === 'five_hour' || limit.kind === 'seven_day' ? resets : null)

  return (
    <div className="claude-code-limit-notice" role="status">
      <svg width={14} height={14} viewBox="8 14 48 36" aria-hidden="true" className="claude-code-mark">
        <path fill="#D77757" d="M14 18h36v12h6v6h-6v6H14v-6H8v-6h6ZM17 42h3v6h-3Zm6 0h3v6h-3Zm15 0h3v6h-3Zm6 0h3v6h-3Z" />
        <path fill="#000" d="M20 24h3v6h-3Zm21 0h3v6h-3Z" />
      </svg>
      <span>{message}</span>
    </div>
  )
}

const CLOCK_INTERVAL_MS = 30_000

function watchClock(notify: () => void): () => void {
  const id = setInterval(notify, CLOCK_INTERVAL_MS)
  return () => clearInterval(id)
}

function currentTime(): number {
  return Math.floor(Date.now() / CLOCK_INTERVAL_MS) * CLOCK_INTERVAL_MS
}
