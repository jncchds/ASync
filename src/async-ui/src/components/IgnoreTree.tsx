import { useCallback, useEffect, useMemo, useState } from 'react'
import { browseDevice, errorMessage, type BrowseEntry } from '../api'
import { cleanPatterns, ExcludeRules, patternFor, samePattern } from '../utils/excludes'
import { formatBytes, plural } from '../utils/format'
import { Dialog } from './ui/Dialog'
import { ErrorMessage } from './ui/Feedback'
import { InfoTip } from './ui/InfoTip'

interface Props {
  deviceId: string
  deviceName: string
  /** The folder's path on the device: the tree's top. Empty: only the patterns can be edited. */
  root: string
  /** What every device ignores (the folder's excludes): shown, not changed here. */
  folderExcludes: string[]
  /** What this device ignores. */
  value: string[]
  onChange: (patterns: string[]) => void
  /** The device is asleep: the first listing wakes it and may take up to 30 seconds. */
  waking?: boolean
}

interface DirState {
  loading: boolean
  entries?: BrowseEntry[]
  more?: number
  error?: string
}

const MAX_PATTERNS = 200

/**
 * What one device ignores in a folder: the folder's files and folders as the device lists them, each ticked while it
 * syncs (untick to ignore it with everything inside), and the patterns themselves (a preset's, typed ones). Entries another
 * pattern ignores (a wildcard, the folder's excludes, an ignored folder above) are unticked and locked. Folders are listed when
 * opened, over the device's live connection.
 */
export default function IgnoreDialog({ value, onDone, onClose, note, ...rest }: Omit<Props, 'onChange'> & {
  /** Why the tree cannot be listed (the device is offline…): shown above the patterns. */
  note?: string
  onDone: (patterns: string[]) => void
  onClose: () => void
}) {
  const [draft, setDraft] = useState(value)
  return (
    <Dialog title={`What ${rest.deviceName} ignores`} picker onSubmit={() => onDone(draft)} onClose={onClose}
      actions={<button type="submit">Done</button>}>
      {note && <p className="hint">{note}</p>}
      <IgnoreTree {...rest} value={draft} onChange={setDraft} />
    </Dialog>
  )
}

/** The tree and the patterns (the dialog's body). */
function IgnoreTree({ deviceId, deviceName, root, folderExcludes, value, onChange, waking }: Props) {
  const [dirs, setDirs] = useState<Record<string, DirState>>({})
  const [open, setOpen] = useState<Set<string>>(new Set())
  const [newPattern, setNewPattern] = useState('')
  const [error, setError] = useState('')
  const rules = useMemo(() => new ExcludeRules([...folderExcludes, ...value]), [folderExcludes, value])

  const load = useCallback(async (path: string) => {
    setDirs(d => ({ ...d, [path]: { loading: true } }))
    try {
      const listing = await browseDevice(deviceId, path)
      setDirs(d => ({ ...d, [path]: { loading: false, entries: listing.entries, more: listing.more } }))
    } catch (err) {
      setDirs(d => ({ ...d, [path]: { loading: false, error: errorMessage(err, `${deviceName} did not list the folder.`) } }))
    }
  }, [deviceId, deviceName])

  const top = root.trim()
  // A path typed in the form: listed once typing pauses.
  useEffect(() => {
    const timer = setTimeout(() => {
      setDirs({})
      setOpen(new Set())
      if (top) void load(top)
    }, 400)
    return () => clearTimeout(timer)
  }, [top, load])

  const toggleOpen = (rel: string, path: string) => {
    const next = new Set(open)
    if (next.has(rel)) next.delete(rel)
    else {
      next.add(rel)
      if (!dirs[path]) void load(path)
    }
    setOpen(next)
  }

  /** Untick: its own pattern, replacing those of entries inside it. Tick: drop its own pattern. */
  const setSynced = (rel: string, synced: boolean) => {
    const own = patternFor(rel)
    if (synced) onChange(value.filter(p => !samePattern(p, own)))
    else {
      const kept = value.filter(p => !p.toLowerCase().startsWith(own.toLowerCase() + '/'))
      onChange(kept.some(p => samePattern(p, own)) ? kept : [...kept, own])
    }
  }

  const add = () => {
    const pattern = newPattern.trim()
    if (!pattern) return
    setNewPattern('')
    if (value.includes(pattern)) return
    if (value.length >= MAX_PATTERNS) { setError(`At most ${MAX_PATTERNS} patterns.`); return }
    setError('')
    onChange(cleanPatterns([...value, pattern]))
  }

  const renderDir = (path: string, rel: string, parentIgnored: boolean, depth: number): React.ReactNode => {
    const state = dirs[path]
    if (!state || state.loading)
      return <li className="ignore-note">{waking && depth === 0 ? `Waking ${deviceName}…` : 'Reading…'}</li>
    if (state.error) return <li className="ignore-note error-msg">{state.error}</li>
    const entries = [...(state.entries ?? [])].sort((a, b) =>
      Number(b.kind === 'Directory') - Number(a.kind === 'Directory') || a.name.localeCompare(b.name, undefined, { sensitivity: 'base' }))
    if (entries.length === 0) return <li className="ignore-note">Empty.</li>
    return (
      <>
        {entries.map(e => {
          const childRel = rel ? `${rel}/${e.name}` : e.name
          const own = patternFor(childRel)
          const by = parentIgnored ? null : rules.matchedBy(childRel)
          const mine = by !== null && value.some(p => samePattern(p, own))
          const synced = !parentIgnored && by === null
          const locked = parentIgnored || (by !== null && !mine)
          const note = parentIgnored ? 'inside an ignored folder'
            : by !== null && !mine ? (folderExcludes.includes(by) && !value.includes(by) ? `ignored on every device by ${by}` : `ignored by ${by}`)
            : null
          const isDir = e.kind === 'Directory' && e.path !== null && !e.unreadable
          const expanded = isDir && open.has(childRel)
          return (
            <li key={childRel}>
              <div className={`ignore-row${synced ? '' : ' ignored'}`}>
                {isDir
                  ? <button type="button" className="ignore-twisty" onClick={() => toggleOpen(childRel, e.path!)} aria-expanded={expanded}
                    aria-label={`${expanded ? 'Close' : 'Open'} ${e.name}`}>{expanded ? '▾' : '▸'}</button>
                  : <span className="ignore-twisty" />}
                <label className="ignore-label" title={locked ? note ?? '' : synced ? 'Synced: untick to ignore' : 'Ignored: tick to sync'}>
                  <input type="checkbox" checked={synced} disabled={locked} onChange={ev => setSynced(childRel, ev.target.checked)} />
                  <span aria-hidden="true">{e.kind === 'Directory' ? '📁' : e.kind === 'Symlink' ? '↪' : '📄'}</span>
                  <span className="picker-name">{e.name}</span>
                </label>
                {note && <span className="hint ignore-why">{note}</span>}
                {e.kind === 'File' && e.size !== null && <span className="hint ignore-size">{formatBytes(e.size)}</span>}
              </div>
              {expanded && <ul className="ignore-list">{renderDir(e.path!, childRel, !synced, depth + 1)}</ul>}
            </li>
          )
        })}
        {(state.more ?? 0) > 0 && (
          <li className="ignore-note">… and {state.more} more (type a pattern for those)</li>
        )}
      </>
    )
  }

  return (
    <div className="picker-body">
      <p className="hint">
        Ticked files and folders sync. Untick one to ignore it on {deviceName}, with everything inside it. Other devices are not affected.
      </p>
      {top
        ? <ul className="scroll-list ignore-list">{renderDir(top, '', false, 0)}</ul>
        : <p className="hint">Choose the folder on the device first to tick what to ignore; patterns can be typed below.</p>}
      <div className="ignore-patterns">
        <strong className="small-text">
          {value.length === 0 ? `Nothing is ignored on ${deviceName}.` : `${plural(value.length, 'pattern')} ignored on ${deviceName}:`}
          <InfoTip label="How patterns work">
            No slash: that name anywhere (*.tmp). Starting with /: from the folder's top. * stays in one folder, ** spans folders. Case is ignored.
          </InfoTip>
        </strong>
        {value.length > 0 && (
          <ul className="pattern-chips">
            {value.map(p => (
              <li key={p} className="pill">
                <code>{p}</code>
                <button type="button" className="link" onClick={() => onChange(value.filter(x => x !== p))} aria-label={`Stop ignoring ${p}`}>✕</button>
              </li>
            ))}
          </ul>
        )}
        <span className="input-with-button">
          <input value={newPattern} onChange={e => setNewPattern(e.target.value)} placeholder="Add a pattern: *.tmp, node_modules, /Videos/raw"
            onKeyDown={e => { if (e.key === 'Enter') { e.preventDefault(); add() } }} />
          <button type="button" className="secondary small" onClick={add} disabled={!newPattern.trim()}>Add</button>
        </span>
        {folderExcludes.length > 0 && (
          <span className="hint">Every device also ignores (the folder's settings): <code>{folderExcludes.join('  ')}</code></span>
        )}
        <ErrorMessage error={error} />
      </div>
    </div>
  )
}
