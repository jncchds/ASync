import { useEffect, useRef, useSyncExternalStore } from 'react'
import type { HubConnection } from '@microsoft/signalr'
import { getAccessToken } from '../api'

/** Every message of /hubs/sync (see SyncEvents on the server). */
export interface SyncEvent { seq: number; name: string; args: unknown[] }

export type LiveState = 'connecting' | 'live' | 'offline'

type Listener = (event: SyncEvent) => void

// One connection for the whole page, opened while anything listens. After a reconnect every listener gets a synthetic
// `reconnected` event, because events sent while offline are lost.
const listeners = new Set<Listener>()
const stateListeners = new Set<() => void>()
let state: LiveState = 'connecting'
let connection: HubConnection | null = null
let retry: ReturnType<typeof setTimeout> | undefined
let idle: ReturnType<typeof setTimeout> | undefined

const RECONNECTED: SyncEvent = { seq: 0, name: 'reconnected', args: [] }

function setState(next: LiveState) {
  state = next
  stateListeners.forEach(l => l())
}

const emit = (event: SyncEvent) => listeners.forEach(l => l(event))

/** The SignalR client, loaded with the first listener rather than with the app. */
let signalr: typeof import('@microsoft/signalr') | null = null
let loading = false

async function connect() {
  if (!signalr) {
    loading = true
    try { signalr = await import('@microsoft/signalr') } catch { setState('offline'); return } finally { loading = false }
    if (listeners.size === 0 || connection) return
  }
  const { HubConnectionBuilder, LogLevel } = signalr
  const c = new HubConnectionBuilder()
    .withUrl('/hubs/sync', { accessTokenFactory: async () => (await getAccessToken()) ?? '' })
    .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
    .configureLogging(LogLevel.Warning)
    .build()
  c.on('event', emit)
  c.onreconnecting(() => setState('connecting'))
  c.onreconnected(() => { setState('live'); emit(RECONNECTED) })
  // Automatic reconnects give up after the last delay; keep trying every 30 seconds after that.
  c.onclose(() => {
    if (connection !== c) return
    setState('offline')
    retry = setTimeout(() => void start(c, true), 30_000)
  })
  connection = c
  void start(c, false)
}

async function start(c: HubConnection, again: boolean) {
  try {
    await c.start()
    if (connection !== c) return
    setState('live')
    if (again) emit(RECONNECTED)
  } catch {
    if (connection !== c || c.state !== signalr?.HubConnectionState.Disconnected) return
    setState('offline')
    retry = setTimeout(() => void start(c, true), 30_000)
  }
}

function subscribe(listener: Listener): () => void {
  listeners.add(listener)
  clearTimeout(idle)
  if (!connection && !loading) void connect()
  return () => {
    listeners.delete(listener)
    // Moving to another page unsubscribes and subscribes again: keep the connection for that moment.
    idle = setTimeout(() => {
      if (listeners.size > 0 || !connection) return
      const c = connection
      connection = null
      clearTimeout(retry)
      setState('connecting')
      c.stop().catch(() => {})
    }, 1000)
  }
}

function subscribeState(listener: () => void) {
  stateListeners.add(listener)
  return () => { stateListeners.delete(listener) }
}

/** Listens to the server's live events (SignalR /hubs/sync) while the component is mounted; returns the connection state. */
export function useSyncEvents(onEvent?: Listener): LiveState {
  const handler = useRef(onEvent)
  useEffect(() => { handler.current = onEvent }, [onEvent])
  useEffect(() => subscribe(e => handler.current?.(e)), [])
  return useSyncExternalStore(subscribeState, () => state)
}
