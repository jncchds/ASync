import { useEffect, useState } from 'react'
import {
  downloadFromSnapshot, errorMessage, getSnapshots, getSnapshotTree,
  type Folder, type Snapshot, type SnapshotTree,
} from '../api'
import { useAction } from '../hooks/useAction'
import { formatBytes, formatDate, plural, relativeTime, shortSnapshotId } from '../utils/format'
import { Crumbs, FileTable } from './FileTable'
import { Empty, ErrorMessage, Loading } from './ui/Feedback'

interface Props {
  folder: Folder
  /** Bumped by the page when a device reports a sync, so new snapshots show up. */
  refresh: number
  onClose: () => void
}

/** Lists a Transport Backup folder's snapshots, walks their directories and downloads files or whole directories. */
export default function SnapshotBrowser({ folder, refresh, onClose }: Props) {
  const [snapshots, setSnapshots] = useState<Snapshot[] | null>(null)
  const [selected, setSelected] = useState<Snapshot | null>(null)
  const [tree, setTree] = useState<SnapshotTree | null>(null)
  const [error, setError] = useState('')
  const opening = useAction()
  const downloads = useAction()

  useEffect(() => {
    getSnapshots(folder.id)
      .then(list => { setSnapshots(list); setError('') })
      .catch(err => setError(errorMessage(err, 'Could not load the snapshots.')))
  }, [folder.id, refresh])

  const open = (snapshot: Snapshot, path: string) => {
    setSelected(snapshot)
    return opening.run(async () => setTree(await getSnapshotTree(folder.id, snapshot.id, path)), { fallback: 'Could not open that directory.' })
  }

  const download = (path: string, zip: boolean, merge = false) => selected &&
    downloads.run(() => downloadFromSnapshot(folder.id, selected.id, path, zip, merge), { fallback: 'Could not start the download.' })

  // Contacts and Calendars folders: an account or calendar as one file to import anywhere.
  const mergeLabel = folder.kind === 'Contacts' ? 'One .vcf' : folder.kind === 'Calendars' ? 'One .ics' : null
  const mergeTitle = folder.kind === 'Contacts' ? 'Every contact of this account in one vCard file' : 'Every event of this calendar in one iCalendar file'

  return (
    <div className="card section">
      <div className="header">
        <h2>🕘 Snapshots of {folder.name}</h2>
        <button type="button" className="secondary small" onClick={onClose}>Close</button>
      </div>
      <ErrorMessage error={error || opening.error || downloads.error} />

      {snapshots === null ? <Loading /> : snapshots.length === 0 ? (
        <Empty>No snapshots yet. They appear after a device's first backup of this folder.</Empty>
      ) : (
        <div className="snapshot-browser">
          <ul className="snapshot-list">
            {snapshots.map(s => {
              const changed = s.filesNew + s.filesChanged
              return (
                <li key={s.id}>
                  <button type="button" className={`choice${selected?.id === s.id ? ' selected' : ''}`} onClick={() => void open(s, '')}>
                    <span className="snap-head">
                      <span>{formatDate(s.time)}</span>
                      <code className="pill" title={`Snapshot ${s.id}`}>{shortSnapshotId(s.id)}</code>
                    </span>
                    <span className="muted">
                      {s.deviceName || s.hostname || 'Removed device'} · {relativeTime(s.time)}
                    </span>
                    <span className="muted">
                      {plural(changed + s.filesUnmodified, 'file')} · {formatBytes(s.bytesProcessed)}
                      {changed > 0 && ` · ${changed} new or changed`}
                      {s.errors > 0 && <span className="error-text"> · {s.errors} unreadable</span>}
                    </span>
                  </button>
                </li>
              )
            })}
          </ul>

          <div className="snapshot-tree">
            {!selected ? <Empty>Choose a snapshot to see its files.</Empty> : (
              <>
                <div className="tree-toolbar">
                  <Crumbs root={folder.name} path={tree?.path ?? ''} onOpen={p => void open(selected, p)} />
                  {tree && <button type="button" className="secondary small" onClick={() => void download(tree.path, true)}>Download as ZIP</button>}
                </div>
                {opening.busy && !tree ? <Loading /> : tree && (
                  <FileTable
                    rows={tree.nodes.map(n => ({ name: n.name, path: n.path, kind: n.type, size: n.size, modified: n.modified, linkTarget: n.linkTarget }))}
                    empty="Empty directory"
                    onOpen={p => void open(selected, p)}
                    actions={n => <>
                      {n.kind === 'File' && <button type="button" className="secondary small" onClick={() => void download(n.path, false)}>Download</button>}
                      {n.kind === 'Directory' && <button type="button" className="secondary small" onClick={() => void download(n.path, true)}>ZIP</button>}
                      {n.kind === 'Directory' && mergeLabel && !n.path.includes('/') && (
                        <button type="button" className="secondary small" title={mergeTitle} onClick={() => void download(n.path, false, true)}>{mergeLabel}</button>
                      )}
                    </>} />
                )}
              </>
            )}
          </div>
        </div>
      )}
    </div>
  )
}
