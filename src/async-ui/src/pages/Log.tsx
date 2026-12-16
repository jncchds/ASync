import { useCallback, useEffect, useRef, useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import { errorMessage, getLog, type LogFilter, type LogLine, type LogPage, type LogSeverity, type LogSourceKind } from '../api'
import { Empty, ErrorMessage, Loading } from '../components/ui/Feedback'
import { InfoTip } from '../components/ui/InfoTip'
import { StatusPill, type Tone } from '../components/ui/StatusPill'
import { formatDate } from '../utils/format'

const PAGE_SIZE = 300
/** Lines the page holds at most while following; "Older lines" fetches dropped ones again. */
const MAX_LINES = 3000
const FOLLOW_MS = 2000

const LEVELS: { value: LogSeverity; label: string; tone: Tone }[] = [
  { value: 'Debug', label: 'Debug', tone: 'neutral' },
  { value: 'Information', label: 'Info', tone: 'accent' },
  { value: 'Warning', label: 'Warning', tone: 'warning' },
  { value: 'Error', label: 'Error', tone: 'danger' },
]

const SOURCE_GROUPS: { kind: LogSourceKind; label: string }[] = [
  { kind: 'User', label: 'People' }, { kind: 'Folder', label: 'Folders' }, { kind: 'Device', label: 'Devices' }, { kind: 'Server', label: 'Server' },
]

/** The time today, or the date and time for older lines. */
function lineTime(iso: string) {
  const at = new Date(iso)
  return at.toDateString() === new Date().toDateString() ? at.toLocaleTimeString() : at.toLocaleString()
}

function Line({ line }: { line: LogLine }) {
  // In the admins' log two people may both have a "laptop": whose it is comes first.
  const source = line.user && line.sourceKind !== 'Server' ? `${line.user}/${line.source}` : line.source
  const level = LEVELS.find(l => l.value === line.level) ?? LEVELS[1]
  return (
    <li className="log-line">
      <time className="muted" dateTime={line.at} title={formatDate(line.at)}>{lineTime(line.at)}</time>
      <StatusPill tone={level.tone}>{level.label.toLowerCase()}</StatusPill>
      <span className="pill log-source" title={source}>{source}</span>
      <div className="log-message">
        <span className={line.level === 'Error' ? 'error-text' : undefined}>{line.message}</span>
        {line.detail && <details><summary className="muted">details</summary><pre>{line.detail}</pre></details>}
      </div>
    </li>
  )
}

/**
 * The log, newest first and following live, like the apps' Activity log. `mine`: what the person's own account, devices and folders did.
 * Otherwise the server's, of every account, with its inner workings (admins only). The one page that polls: log lines have no live event.
 */
export default function Log({ mine = false }: { mine?: boolean }) {
  const [level, setLevel] = useState<LogSeverity>('Information')
  // ?source=device:<id> (the Devices page's link): one device's lines.
  const [params] = useSearchParams()
  const [source, setSource] = useState(() => params.get('source') ?? '')
  const [search, setSearch] = useState('')
  const [text, setText] = useState('')
  const [paused, setPaused] = useState(false)
  const [about, setAbout] = useState<Omit<LogPage, 'lines'> | null>(null)

  // Typing waits a moment, so not every key asks the server.
  useEffect(() => {
    const timer = setTimeout(() => setText(search.trim()), 300)
    return () => clearTimeout(timer)
  }, [search])

  const onPage = useCallback((page: LogPage) => setAbout(page), [])
  const filtered = level !== 'Information' || source !== '' || text !== ''

  return (
    <>
      <div className="header">
        <h1>
          {mine ? 'Log' : 'Server log'}
          <InfoTip>
            {mine ? <>
              What your devices, folders and account did: syncs and their results, large uploads, devices connecting, sign-ins and problems.
              The server keeps its recent lines since it started{about && <> ({formatDate(about.startedAt)})</>}; each device's app has a log of its own.
            </> : <>
              What the server is doing: syncs and their results, devices connecting, uploads, background jobs and problems, of every account.
              It keeps the last {(about?.capacity ?? 5000).toLocaleString()} lines since it started{about && <> ({formatDate(about.startedAt)})</>};
              the full history is in the container's log (<code>docker compose logs async-server</code>).
            </>}
          </InfoTip>
        </h1>
        <button className={paused ? undefined : 'secondary'} onClick={() => setPaused(p => !p)}>{paused ? 'Follow live' : 'Pause'}</button>
      </div>
      <div className="log-filters">
        <select aria-label="Level" value={level} onChange={e => setLevel(e.target.value as LogSeverity)}
          title="This level and above. Debug lines are written only when the server runs with Logging__LogLevel__Default=Debug.">
          {LEVELS.map(l => <option key={l.value} value={l.value}>{l.label}</option>)}
        </select>
        <select aria-label="Source" value={source} onChange={e => setSource(e.target.value)}>
          <option value="">Everything</option>
          {SOURCE_GROUPS.map(g => {
            const sources = about?.sources.filter(s => s.kind === g.kind) ?? []
            return sources.length > 0 && (
              <optgroup key={g.kind} label={g.label}>{sources.map(s => <option key={s.key} value={s.key}>{s.label}</option>)}</optgroup>
            )
          })}
        </select>
        <input type="search" aria-label="Find in messages" placeholder={mine ? 'Find in messages…' : 'Find in messages, or user/device…'} value={search} onChange={e => setSearch(e.target.value)} />
      </div>
      {/* Another filter is another list: it starts over, and answers for the old one are dropped. */}
      <Lines key={JSON.stringify([level, source, text])} mine={mine} level={level} source={source} text={text} paused={paused} onPage={onPage}
        empty={filtered ? 'No log lines that match the filter.' : 'No log lines yet.'} />
    </>
  )
}

interface LinesProps { mine: boolean; level: LogSeverity; source: string; text: string; paused: boolean; onPage: (page: LogPage) => void; empty: string }

function Lines({ mine, level, source, text, paused, onPage, empty }: LinesProps) {
  const [lines, setLines] = useState<LogLine[] | null>(null)
  const [atEnd, setAtEnd] = useState(true)
  const [error, setError] = useState('')
  const [loadingOlder, setLoadingOlder] = useState(false)
  // What the next request continues from; the state above is only for rendering.
  const shown = useRef<{ lines: LogLine[]; startedAt: string } | null>(null)

  const show = useCallback((next: LogLine[], startedAt: string) => {
    shown.current = { lines: next, startedAt }
    setLines(next)
  }, [])

  const fetchPage = useCallback((range: { before?: number; after?: number }) => {
    const filter: LogFilter = { minLevel: level, source: source || undefined, text: text || undefined }
    return getLog(mine, filter, { ...range, limit: PAGE_SIZE })
  }, [mine, level, source, text])

  // The newest lines, then what is new every FOLLOW_MS (not while paused or in a hidden tab); one request at a time.
  useEffect(() => {
    let stopped = false
    let timer: ReturnType<typeof setTimeout> | undefined
    const tick = async () => {
      const current = shown.current
      if (current === null || (!paused && !document.hidden)) {
        try {
          let page = await fetchPage({ after: current?.lines[0]?.id })
          // A restarted server numbers its lines from 1 again, and a full page may have a gap behind it: start over.
          const restart = current !== null && (page.startedAt !== current.startedAt || page.lines.length === PAGE_SIZE)
          if (restart) page = await fetchPage({})
          if (stopped) return
          onPage(page)
          setError('')
          if (current === null || restart) {
            show(page.lines, page.startedAt)
            setAtEnd(page.lines.length < PAGE_SIZE)
          } else if (page.lines.length > 0) {
            // Older lines may have arrived meanwhile: add to what is shown now.
            const all = [...page.lines, ...(shown.current?.lines ?? [])]
            show(all.slice(0, MAX_LINES), page.startedAt)
            if (all.length > MAX_LINES) setAtEnd(false)
          }
        } catch (err) {
          if (stopped) return
          setError(errorMessage(err, 'Could not load the log.'))
        }
      }
      timer = setTimeout(() => void tick(), FOLLOW_MS)
    }
    void tick()
    return () => { stopped = true; clearTimeout(timer) }
  }, [fetchPage, onPage, paused, show])

  const loadOlder = async () => {
    const current = shown.current
    const oldest = current?.lines.at(-1)
    if (!current || !oldest) return
    setLoadingOlder(true)
    try {
      const page = await fetchPage({ before: oldest.id })
      // The list started over meanwhile (the server restarted): these lines belong to the old one.
      if (shown.current?.startedAt !== page.startedAt || shown.current.lines.at(-1)?.id !== oldest.id) return
      show([...shown.current.lines, ...page.lines], page.startedAt)
      setAtEnd(page.lines.length < PAGE_SIZE)
    } catch (err) {
      setError(errorMessage(err, 'Could not load the log.'))
    } finally {
      setLoadingOlder(false)
    }
  }

  return (
    <>
      <ErrorMessage error={error} />
      {lines === null ? !error && <Loading /> : lines.length === 0 ? <Empty>{empty}</Empty> : (
        <>
          <ul className="card log-lines">{lines.map(l => <Line key={l.id} line={l} />)}</ul>
          {!atEnd && (
            <div className="actions log-older">
              <button className="secondary" disabled={loadingOlder} onClick={() => void loadOlder()}>{loadingOlder ? 'Loading…' : 'Older lines'}</button>
            </div>
          )}
        </>
      )}
    </>
  )
}
