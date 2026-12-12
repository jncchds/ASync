import type { ReactNode } from 'react'
import { formatBytes, formatDate } from '../utils/format'

/** The path from a folder's top: its name, then each directory ("a/b/c"), each a link back up. */
export function Crumbs({ root, path, onOpen }: { root: string; path: string; onOpen: (path: string) => void }) {
  const parts = path.split('/').filter(Boolean)
  return (
    <nav className="crumbs">
      <button type="button" className="link" onClick={() => onOpen('')}>{root}</button>
      {parts.map((c, i) => (
        <span key={i}>
          {' / '}
          <button type="button" className="link" onClick={() => onOpen(parts.slice(0, i + 1).join('/'))}>{c}</button>
        </span>
      ))}
    </nav>
  )
}

export interface FileRow {
  name: string
  path: string
  kind: 'File' | 'Directory' | 'Symlink'
  size: number
  modified: string | null
  linkTarget?: string | null
}

/** A directory's entries: directories open, files show their size; `actions` adds each row's buttons. */
export function FileTable({ rows, empty, onOpen, actions }: {
  rows: FileRow[]
  empty: ReactNode
  onOpen: (path: string) => void
  actions: (row: FileRow) => ReactNode
}) {
  return (
    <div className="table-wrap">
      <table className="stack">
        <thead><tr><th>Name</th><th>Size</th><th>Modified</th><th></th></tr></thead>
        <tbody>
          {rows.length === 0 && <tr><td colSpan={4} className="muted">{empty}</td></tr>}
          {rows.map(r => (
            <tr key={r.name}>
              <td className="title-cell">
                {r.kind === 'Directory'
                  ? <button type="button" className="link" onClick={() => onOpen(r.path)}>📁 {r.name}</button>
                  : r.kind === 'Symlink'
                    ? <span className="muted" title={r.linkTarget ?? undefined}>↪ {r.name}</span>
                    : <span>📄 {r.name}</span>}
              </td>
              <td data-label="Size" className="muted nowrap">{r.kind === 'File' ? <span>{formatBytes(r.size)}</span> : null}</td>
              <td data-label="Modified" className="muted nowrap">{r.modified ? <span>{formatDate(r.modified)}</span> : null}</td>
              <td className="actions-cell"><div className="row-actions">{actions(r)}</div></td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  )
}
