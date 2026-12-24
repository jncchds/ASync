import { useEffect, useState } from 'react'
import {
  downloadPlain, emptyPlainTrash, errorMessage, getPlainDirectory, getPlainHistory, getPlainTrash, getPlainVersionedFiles,
  restoreConflicts, restorePlain,
  type Folder, type PlainDirectory, type PlainFileHistory, type PlainRestoreConflict, type PlainRestoreItem, type PlainSource,
  type PlainTrash, type PlainVersionedFile,
} from '../api'
import { useAction } from '../hooks/useAction'
import { useDialogs } from '../hooks/useDialogs'
import { formatBytes, formatDate, plural, relativeTime } from '../utils/format'
import { Crumbs, FileTable } from './FileTable'
import { Empty, ErrorMessage, Loading } from './ui/Feedback'

interface Props {
  folder: Folder
  /** Bumped by the page when a device reports a sync, so the listing follows the storage. */
  refresh: number
}

type Tab = 'files' | 'versions' | 'trash'

/** A restore that hit existing files: what was asked, and which paths are in the way. */
interface PendingConflict { items: PlainRestoreItem[]; conflicts: string[] }

const baseName = (path: string) => path.slice(path.lastIndexOf('/') + 1)

/**
 * The files of a Mirror/TwoWay folder as they are on the storage, with each file's earlier versions and the trash.
 * Restores go through the folder's lease (refused while a device syncs) and the devices then pull the result.
 * Of a Backup folder only the current files, to view and download: its earlier files are in the snapshots.
 */
export default function PlainFileBrowser({ folder, refresh }: Props) {
  const readOnly = folder.mode === 'Backup'
  const dialogs = useDialogs()
  const [tab, setTab] = useState<Tab>('files')
  const [dir, setDir] = useState<PlainDirectory | null>(null)
  const [path, setPath] = useState('')
  const [versioned, setVersioned] = useState<PlainVersionedFile[] | null>(null)
  const [trash, setTrash] = useState<PlainTrash | null>(null)
  /** The file whose history is open (in the Files or Versions tab). */
  const [historyOf, setHistoryOf] = useState<string | null>(null)
  const [history, setHistory] = useState<PlainFileHistory | null>(null)
  const [conflict, setConflict] = useState<PendingConflict | null>(null)
  const [loadError, setLoadError] = useState('')
  const [done, setDone] = useState<{ message: string; warning: string | null } | null>(null)
  /** Bumped after a restore or an emptied trash, so every view reloads. */
  const [changes, setChanges] = useState(0)
  const action = useAction(() => setChanges(c => c + 1))
  const downloads = useAction()

  const uploaders = folder.mode === 'Mirror'
    ? folder.devices.filter(d => d.direction === 'Upload' && !d.paused).map(d => d.deviceName)
    : []

  useEffect(() => {
    if (tab !== 'files') return
    getPlainDirectory(folder.id, path)
      .then(d => { setDir(d); setLoadError('') })
      .catch(err => setLoadError(errorMessage(err, 'Could not open that directory.')))
  }, [folder.id, tab, path, refresh, changes])

  useEffect(() => {
    if (tab !== 'versions') return
    getPlainVersionedFiles(folder.id)
      .then(v => { setVersioned(v); setLoadError('') })
      .catch(err => setLoadError(errorMessage(err, 'Could not load the versions.')))
  }, [folder.id, tab, refresh, changes])

  useEffect(() => {
    if (tab !== 'trash') return
    getPlainTrash(folder.id)
      .then(t => { setTrash(t); setLoadError('') })
      .catch(err => setLoadError(errorMessage(err, 'Could not load the trash.')))
  }, [folder.id, tab, refresh, changes])

  useEffect(() => {
    if (!historyOf) return
    getPlainHistory(folder.id, historyOf)
      .then(setHistory)
      .catch(err => setLoadError(errorMessage(err, 'Could not load the versions of that file.')))
  }, [folder.id, historyOf, refresh, changes])

  const switchTab = (t: Tab) => {
    setTab(t)
    setHistoryOf(null)
    setConflict(null)
  }

  const openDir = (p: string) => {
    setPath(p)
    setHistoryOf(null)
  }

  const download = (source: PlainSource, p: string, stamp?: string, zip = false) =>
    void downloads.run(() => downloadPlain(folder.id, source, p, stamp, zip), { fallback: 'Could not start the download.' })

  const restore = (items: PlainRestoreItem[], onConflict: PlainRestoreConflict = 'Refuse') => {
    setDone(null)
    return action.run(async () => {
      try {
        const result = await restorePlain(folder.id, items, onConflict)
        setConflict(null)
        const to = result.restoredTo
        setDone({
          message: to.length === 1 ? `Restored “${to[0]}”. The folder's devices pull it on their next sync.`
            : `Restored ${to.length} files. The folder's devices pull them on their next sync.`,
          warning: result.warning,
        })
      } catch (err) {
        const conflicts = restoreConflicts(err)
        if (!conflicts) throw err
        setConflict({ items, conflicts })
      }
    }, { fallback: 'Could not restore.' })
  }

  /** Asks first: a restore puts the file back where it was, for every device of the folder. */
  const askRestore = async (items: PlainRestoreItem[]) => {
    const what = items.length === 1 ? `“${baseName(items[0].path)}”` : plural(items.length, 'file')
    if (await dialogs.confirm({ title: `Restore ${what}?`, message: 'The folder\'s devices pull it on their next sync.', confirmLabel: 'Restore' }))
      await restore(items)
  }

  const emptyTrash = async (files: number) => {
    if (!await dialogs.confirm({
      title: 'Empty the trash?', message: `${plural(files, 'file')} ${files === 1 ? 'is' : 'are'} deleted for good.`, confirmLabel: 'Empty trash', danger: true,
    })) return
    setDone(null)
    await action.run(async () => {
      const { deleted } = await emptyPlainTrash(folder.id)
      setDone({ message: `Deleted ${plural(deleted, 'file')} from the trash for good.`, warning: null })
    }, { fallback: 'Could not empty the trash.' })
  }

  const restoreButton = (items: PlainRestoreItem[], label = 'Restore') =>
    <button type="button" className="secondary small" disabled={action.busy} onClick={() => void askRestore(items)}>{label}</button>

  const historyPanel = historyOf && (
    <div className="panel">
      <div className="tree-toolbar">
        <strong className="crumbs">🕘 Versions of <code>{historyOf}</code></strong>
        <button type="button" className="secondary small" onClick={() => setHistoryOf(null)}>Close</button>
      </div>
      {history?.path !== historyOf ? <Loading /> : (
        <>
          <p className="hint">
            {history.exists
              ? <>Current file: {formatBytes(history.size ?? 0)}{history.modified && <>, modified {formatDate(history.modified)}</>}. Restoring a version keeps the current file as a version.</>
              : <>The file does not exist now (look for it in the trash). Restoring a version puts it back.</>}
          </p>
          {history.versions.length === 0 ? <Empty>No earlier versions.</Empty> : (
            <div className="table-wrap inset">
              <table className="stack">
                <thead><tr><th>Replaced</th><th>Size</th><th>Modified</th><th></th></tr></thead>
                <tbody>
                  {history.versions.map(v => (
                    <tr key={v.stamp}>
                      <td className="title-cell"><span title={formatDate(v.replacedAt)}>{formatDate(v.replacedAt)} <span className="muted">· {relativeTime(v.replacedAt)}</span></span></td>
                      <td data-label="Size" className="muted nowrap"><span>{formatBytes(v.size)}</span></td>
                      <td data-label="Modified" className="muted nowrap">{v.modified ? <span>{formatDate(v.modified)}</span> : null}</td>
                      <td className="actions-cell">
                        <div className="row-actions">
                          <button type="button" className="secondary small" onClick={() => download('Version', history.path, v.stamp)}>Download</button>
                          {restoreButton([{ source: 'Version', path: history.path, stamp: v.stamp }])}
                        </div>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </>
      )}
    </div>
  )

  return (
    <div className="panel plain-browser">

      {readOnly ? (
        <p className="hint">What is on the storage now, also while a backup is still running. Earlier versions and deleted files are under Snapshots.</p>
      ) : <div className="tabs" role="tablist">
        {(['files', 'versions', 'trash'] as Tab[]).map(t => (
          <button key={t} type="button" role="tab" aria-selected={tab === t} className={`tab${tab === t ? ' selected' : ''}`} onClick={() => switchTab(t)}>
            {t === 'files' ? 'Files' : t === 'versions' ? 'Versions' : 'Trash'}
          </button>
        ))}
      </div>}

      {uploaders.length > 0 && (tab !== 'files' || historyOf) && (
        <p className="notice">
          <strong>{uploaders.join(', ')}</strong> upload{uploaders.length === 1 ? 's' : ''} this folder as a mirror. On {uploaders.length === 1 ? 'its' : 'their'} next
          run the storage is made equal to {uploaders.length === 1 ? 'that device\'s' : 'their'} local folder, so a restored file is replaced or deleted
          again. Download the file and copy it onto that device instead, or restore and pause that device first.
        </p>
      )}
      <ErrorMessage error={loadError || action.error || downloads.error} />
      {done && (
        <div>
          <p className="success-msg">{done.message}</p>
          {done.warning && <p className="notice">{done.warning}</p>}
        </div>
      )}
      {conflict && (
        <div className="notice">
          <p>
            {conflict.conflicts.length === 1
              ? <>A file exists at <code>{conflict.conflicts[0]}</code> now.</>
              : <>{conflict.conflicts.length} files exist at their old paths now: {conflict.conflicts.map((c, i) => <span key={c}>{i > 0 && ', '}<code>{c}</code></span>)}.</>}
          </p>
          <div className="actions">
            <button type="button" className="small" disabled={action.busy} onClick={() => void restore(conflict.items, 'Rename')}>Keep both (restore under a new name)</button>
            <button type="button" className="secondary small" disabled={action.busy} onClick={() => void restore(conflict.items, 'Replace')}>Replace (the current file becomes a version)</button>
            <button type="button" className="secondary small" onClick={() => setConflict(null)}>Cancel</button>
          </div>
        </div>
      )}

      {tab === 'files' && (
        <div className="snapshot-tree">
          <div className="tree-toolbar">
            <Crumbs root={folder.name} path={path} onOpen={openDir} />
            {dir && dir.entries.length > 0 && <button type="button" className="secondary small" onClick={() => download('Current', dir.path, undefined, true)}>Download as ZIP</button>}
          </div>
          {historyPanel}
          {!dir ? <Loading /> : (
            <FileTable
              rows={dir.entries.map(e => ({ name: e.name, path: e.path, kind: e.isDirectory ? 'Directory' : 'File', size: e.size, modified: e.modified }))}
              empty={dir.path ? 'Empty directory' : 'No files on the storage yet. They appear after a device syncs this folder.'}
              onOpen={openDir}
              actions={r => {
                const versions = dir.entries.find(e => e.path === r.path)?.versions ?? 0
                return <>
                  {r.kind === 'Directory'
                    ? <button type="button" className="secondary small" onClick={() => download('Current', r.path, undefined, true)}>ZIP</button>
                    : <button type="button" className="secondary small" onClick={() => download('Current', r.path)}>Download</button>}
                  {versions > 0 && !readOnly && (
                    <button type="button" className={`secondary small${historyOf === r.path ? ' active' : ''}`} onClick={() => setHistoryOf(historyOf === r.path ? null : r.path)}>
                      Versions ({versions})
                    </button>
                  )}
                </>
              }} />
          )}
        </div>
      )}

      {tab === 'versions' && (
        <div className="snapshot-tree">
          <p className="hint">Files whose earlier versions are kept (also files that were deleted since). Versions are kept for {folder.versionsKeepDays} days.</p>
          {historyPanel}
          {versioned === null ? <Loading /> : versioned.length === 0 ? (
            <Empty>No earlier versions yet. When a device replaces a file on the storage, the old one is kept here.</Empty>
          ) : (
            <div className="table-wrap">
              <table className="stack">
                <thead><tr><th>File</th><th>Versions</th><th>Last replaced</th><th></th></tr></thead>
                <tbody>
                  {versioned.map(v => (
                    <tr key={v.path}>
                      <td className="title-cell wrap"><span>📄 {v.path}</span></td>
                      <td data-label="Versions" className="muted nowrap"><span>{v.versions} · {formatBytes(v.versionsSize)}</span></td>
                      <td data-label="Last replaced" className="muted nowrap"><span title={formatDate(v.latestReplacedAt)}>{relativeTime(v.latestReplacedAt)}</span></td>
                      <td className="actions-cell">
                        <div className="row-actions">
                          <button type="button" className="secondary small" onClick={() => setHistoryOf(historyOf === v.path ? null : v.path)}>
                            {historyOf === v.path ? 'Hide' : 'Show'}
                          </button>
                        </div>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </div>
      )}

      {tab === 'trash' && (
        <div className="snapshot-tree">
          {trash === null ? <Loading /> : trash.groups.length === 0 ? (
            <Empty>The trash is empty. Files deleted by a device are kept here for {folder.trashKeepDays} days.</Empty>
          ) : (
            <>
              <div className="tree-toolbar">
                <span className="hint">{plural(trash.files, 'file')} · {formatBytes(trash.size)} · kept for {folder.trashKeepDays} days</span>
                <button type="button" className="danger small" disabled={action.busy} onClick={() => void emptyTrash(trash.files)}>Empty trash…</button>
              </div>
              {trash.groups.map(g => (
                <div key={g.deletedAt} className="trash-group">
                  <div className="tree-toolbar">
                    <strong className="small-text">Deleted {formatDate(g.deletedAt)} <span className="muted">· {relativeTime(g.deletedAt)} · {plural(g.items.length, 'file')}</span></strong>
                    {g.items.length > 1 && (
                      <div className="row-actions">{restoreButton(g.items.map(i => ({ source: 'Trash', path: i.path, stamp: i.stamp })), 'Restore all')}</div>
                    )}
                  </div>
                  <div className="table-wrap">
                    <table className="stack">
                      <thead><tr><th>File</th><th>Size</th><th></th></tr></thead>
                      <tbody>
                        {g.items.map(i => (
                          <tr key={`${i.stamp}/${i.path}`}>
                            <td className="title-cell wrap"><span title={i.path}>📄 {baseName(i.path)}{i.path.includes('/') && <span className="muted"> in {i.path.slice(0, i.path.lastIndexOf('/'))}</span>}</span></td>
                            <td data-label="Size" className="muted nowrap"><span>{formatBytes(i.size)}</span></td>
                            <td className="actions-cell">
                              <div className="row-actions">
                                <button type="button" className="secondary small" onClick={() => download('Trash', i.path, i.stamp)}>Download</button>
                                {restoreButton([{ source: 'Trash', path: i.path, stamp: i.stamp }])}
                              </div>
                            </td>
                          </tr>
                        ))}
                      </tbody>
                    </table>
                  </div>
                </div>
              ))}
            </>
          )}
        </div>
      )}
    </div>
  )
}
