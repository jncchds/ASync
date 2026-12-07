import { getPurges, type PurgeStatus } from '../api'
import { useResource } from '../hooks/useResource'
import { formatBytes, plural, relativeTime } from '../utils/format'
import { ErrorMessage } from './ui/Feedback'
import { StatusPill, type Tone } from './ui/StatusPill'

const STATUS: Record<PurgeStatus, { label: string; tone: Tone }> = {
  Pending: { label: 'Queued', tone: 'neutral' },
  Waiting: { label: 'Waiting', tone: 'warning' },
  Running: { label: 'Deleting…', tone: 'accent' },
  Done: { label: 'Done', tone: 'success' },
  Failed: { label: 'Failed', tone: 'danger' },
}

/**
 * The purges of deleted folders' stored data that this person started: removing a large folder takes a while, so the server
 * does it in the background and this list follows it (the server sends `purge.changed` when one starts, progresses or ends).
 * `owner` limits the list to that person's folders (the Folders page); otherwise it also shows the purges of accounts an admin
 * deleted.
 */
export default function PurgeList({ owner }: { owner?: string }) {
  const { data } = useResource(getPurges, ['purge.changed'])
  const jobs = (data ?? []).filter(j => owner === undefined || j.ownerName === owner)

  if (jobs.length === 0) return null
  return (
    <section className="card section">
      <h2>Deleting stored data</h2>
      <ul className="purge-list">
        {jobs.map(j => (
          <li key={j.id}>
            <div className="purge-head">
              <strong>{j.folderName}</strong>
              {owner === undefined && j.ownerName && <span className="muted"> ({j.ownerName})</span>}
              <StatusPill tone={STATUS[j.status].tone}>{STATUS[j.status].label}</StatusPill>
            </div>
            <div className="hint">
              {plural(j.filesDeleted, 'file')}, {formatBytes(j.bytesDeleted)} removed
              {j.finishedAt ? ` · finished ${relativeTime(j.finishedAt)}` : ` · started ${relativeTime(j.createdAt)}`}
              {j.filesLeft > 0 && ` · ${j.filesLeft.toLocaleString()} left`}
            </div>
            {j.status === 'Failed' ? <ErrorMessage error={j.message} /> : j.message && <div className="hint">{j.message}</div>}
          </li>
        ))}
      </ul>
    </section>
  )
}
