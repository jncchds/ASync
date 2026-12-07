import { useState } from 'react'
import { deleteUser, getUserDeletionPreview, type AdminUser } from '../api'
import { useAction } from '../hooks/useAction'
import { useDialogs } from '../hooks/useDialogs'
import { useResource } from '../hooks/useResource'
import { plural } from '../utils/format'
import PurgeOption from './PurgeOption'
import { ErrorMessage, Loading } from './ui/Feedback'

interface Props {
  user: AdminUser
  onDeleted: (purges: number) => void
  onCancel: () => void
}

/**
 * An admin deleting an account: the panel lists what goes with it (from the server), and optionally has the
 * server delete the stored data of the user's folders too, after the username is typed.
 */
export default function DeleteUserPanel({ user, onDeleted, onCancel }: Props) {
  const preview = useResource(() => getUserDeletionPreview(user.id), [], 'Could not load what the account holds.')
  const [purge, setPurge] = useState(false)
  const action = useAction()
  const dialogs = useDialogs()

  const submit = async (e: React.FormEvent) => {
    e.preventDefault()
    if (purge && !await dialogs.confirm({
      title: `Delete ${user.username} and their data?`, confirmLabel: 'Delete account and data', danger: true, typeToConfirm: user.username,
      message: <p>The stored data of every folder of {user.username} is deleted for good.</p>,
    })) return
    await action.run(async () => onDeleted((await deleteUser(user.id, purge, purge ? user.username : undefined)).purges.length),
      { fallback: 'Could not delete the account.' })
  }

  const p = preview.data
  const folders = p?.folders ?? []
  return (
    <form className="card section delete-panel" onSubmit={submit}>
      <div className="header">
        <h2>Delete {user.username}</h2>
        <button type="button" className="secondary small" onClick={onCancel}>Cancel</button>
      </div>

      {p === null ? (!preview.error && <Loading />) : (
        <>
          <p>This removes the account and everything that belongs to it:</p>
          <ul className="removes">
            <li>{plural(p.devices, 'device')}: removed at once; agents that are running stop.</li>
            <li>{plural(folders.length, 'folder')}{folders.length > 0 && <>: {folders.join(', ')}</>}</li>
            <li>
              {plural(p.storageBackends.length, 'personal storage back-end')}
              {p.storageBackends.length > 0 && <>: {p.storageBackends.join(', ')} (with their credentials)</>}
            </li>
            <li>{plural(p.alertChannels, 'alert channel')}{p.openIncidents > 0 && `, ${plural(p.openIncidents, 'open alert')}`}</li>
            <li>{plural(p.enrollmentCodes, 'unused enrollment code')}, {plural(p.sessions, 'browser session')}</li>
          </ul>
          <p className="hint">
            Shared storage back-ends stay.{' '}
            {folders.length > 0 && !purge && 'The stored data of the folders stays on the storage (a Backup folder’s recovery key still opens it).'}
          </p>

          {folders.length > 0 && (
            <PurgeOption checked={purge} onChange={setPurge}
              label={<>Also delete the stored data of {folders.length === 1 ? 'the folder' : `all ${folders.length} folders`}</>}>
              Each folder’s directory on its storage is emptied in the background (after its devices have let go).
              Nothing outside those directories is touched.
            </PurgeOption>
          )}
        </>
      )}

      <ErrorMessage error={preview.error || action.error} />
      <div className="actions">
        <button type="submit" className="danger" disabled={action.busy || p === null}>
          {action.busy ? 'Deleting…' : purge ? 'Delete account and data' : 'Delete account'}
        </button>
      </div>
    </form>
  )
}
