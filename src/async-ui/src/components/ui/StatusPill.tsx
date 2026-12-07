import type { ReactNode } from 'react'

export type Tone = 'neutral' | 'accent' | 'success' | 'warning' | 'danger'

/** A small rounded label; the tone says whether it is fine, needs attention or failed. */
export function StatusPill({ tone = 'neutral', title, children }: { tone?: Tone; title?: string; children: ReactNode }) {
  return <span className={tone === 'neutral' ? 'pill' : `pill pill-${tone}`} title={title}>{children}</span>
}
