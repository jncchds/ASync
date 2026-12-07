import { useCallback, useEffect, useRef, useState } from 'react'
import { errorMessage } from '../api'

type Key = string | number

/**
 * One kind of action (a save, a test, a row's Remove): `run` clears the error, marks it busy (with an optional key, such as
 * the row's id), awaits the request, then `after` (usually the page's reload). A failure keeps the server's message in
 * `error`. Resolves true when the request succeeded.
 */
export function useAction(after?: () => unknown) {
  const [busyKey, setBusyKey] = useState<Key | null>(null)
  const [error, setError] = useState('')
  const then = useRef(after)
  useEffect(() => { then.current = after }, [after])

  const run = useCallback(async (fn: () => Promise<unknown>, options: { key?: Key; fallback?: string } = {}) => {
    setBusyKey(options.key ?? '')
    setError('')
    try {
      await fn()
      await then.current?.()
      return true
    } catch (err) {
      setError(errorMessage(err, options.fallback))
      return false
    } finally {
      setBusyKey(null)
    }
  }, [])

  return { run, error, setError, busy: busyKey !== null, busyKey }
}
