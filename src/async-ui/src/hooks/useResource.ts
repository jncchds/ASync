import { useCallback, useEffect, useRef, useState } from 'react'
import { errorMessage } from '../api'
import { useSyncEvents, type SyncEvent } from './useSyncEvents'

/**
 * Loads data when the component mounts and again on any of the named live events (and after a reconnect, when events may
 * have been missed). `data` stays null until the first answer; a failed reload keeps the last data and sets `error`.
 */
export function useResource<T>(fetcher: () => Promise<T>, events: readonly string[] = [], fallback = 'Could not load.') {
  const [data, setData] = useState<T | null>(null)
  const [error, setError] = useState('')
  const fetch = useRef(fetcher)
  useEffect(() => { fetch.current = fetcher }, [fetcher])

  const reload = useCallback(async () => {
    try {
      setData(await fetch.current())
      setError('')
    } catch (err) {
      setError(errorMessage(err, fallback))
    }
  }, [fallback])

  useEffect(() => { void reload() }, [reload])

  const names = events.join(' ')
  useSyncEvents(useCallback((e: SyncEvent) => {
    if (e.name === 'reconnected' || names.split(' ').includes(e.name)) void reload()
  }, [names, reload]))

  return { data, error, reload, setData }
}
