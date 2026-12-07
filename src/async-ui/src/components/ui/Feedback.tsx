import type { ReactNode } from 'react'

/** Shown while something loads (or a device is being asked). */
export function Loading({ children = 'Loading…' }: { children?: ReactNode }) {
  return <div className="loading">{children}</div>
}

/** What an empty list says. */
export function Empty({ children }: { children: ReactNode }) {
  return <p className="empty">{children}</p>
}

/** A failed request's message; nothing when there is none. */
export function ErrorMessage({ error }: { error: ReactNode }) {
  return error ? <p className="error-msg" role="alert">{error}</p> : null
}
