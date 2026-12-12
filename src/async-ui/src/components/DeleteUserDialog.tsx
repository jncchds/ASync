import { useState } from 'react'
import { deleteUser, getUserDeletionPreview, type AdminUser } from '../api'
import { useAction } from '../hooks/useAction'
import { useResource } from '../hooks/useResource'
import { plural } from '../utils/format'
import PurgeOption from './PurgeOption'
import { Dialog } from './ui/Dialog'
import { ErrorMessage, Loading } from './ui/Feedback'

interface Props {
  user: AdminUser
  onDeleted: (purges: number) => void
  onCancel: () => void
}

/**
 * An admin deleting an account: the dialog lists what goes with it (from the server), and optionally has the
 * server delete the stored data of the user's folders too, after the username is typed.
 */
export default function DeleteUserDialog({ user, onDeleted, onCancel }: Props) {
  const preview = useResource(() => getUserDeletionPreview(user.id), [], 'Could not load what the account holds.')
  const [purge, setPurge] = useState(false)
  const [typed, setTyped] = useState('')
  const action = useAction()
  const ready = !purge || typed.trim() === user.username

  const submit = () => {
    if (!ready) return
    void action.run(async () => onDeleted((await deleteUser(user.id, purge, purge ? user.username : undefined)).purges.length),
      { fallback: 'Could not delete the account.' })
  }

  const p = preview.data
  const folders = p?.folders ?? []
  return (
    <Dialog title={`Delete ${user.username}?`} onSubmit={submit} onClose={onCancel}
      actions={<button type="submit" className="danger" disabled={action.busy || p === null || !ready}>
        {action.busy ? 'Deleting…' : purge ? 'Delete account and data' : 'Delete account'}
      </button>}>
      {p === null ? (!preview.error && <Loading />) : (
        <div className="dialog-message">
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
          <p>
            Shared storage back-ends stay.{' '}
            {folders.length > 0 && !purge && 'The stored data of the folders stays on the storage (a Backup folder’s recovery key still opens it).'}
          </p>
        </div>
      )}

      {folders.length > 0 && (
        <PurgeOption checked={purge} onChange={setPurge} name={user.username} typed={typed} onTyped={setTyped}
          label={<>Also delete the stored data of {folders.length === 1 ? 'the folder' : `all ${folders.length} folders`}</>}>
          Each folder’s directory on its storage is emptied in the background (after its devices have let go).
          Nothing outside those directories is touched.
        </PurgeOption>
      )}

      <ErrorMessage error={preview.error || action.error} />
    </Dialog>
  )
}
