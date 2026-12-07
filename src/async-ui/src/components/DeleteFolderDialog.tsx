import { useState } from 'react'
import { deleteFolder, type Folder, type PurgeJob } from '../api'
import { useAction } from '../hooks/useAction'
import PurgeOption from './PurgeOption'
import { Dialog } from './ui/Dialog'
import { ErrorMessage } from './ui/Feedback'

interface Props {
  folder: Folder
  onDeleted: (purge: PurgeJob | null) => void
  onCancel: () => void
}

/**
 * Deleting a folder: by default only syncing stops and the stored data stays (with a warning about what can still
 * open a backup repository). Ticking "also delete the stored data" asks for the folder's name and has the server
 * empty the folder's directory on its storage in the background.
 */
export default function DeleteFolderDialog({ folder, onDeleted, onCancel }: Props) {
  const [purge, setPurge] = useState(false)
  const [typed, setTyped] = useState('')
  const action = useAction()
  const ready = !purge || typed.trim() === folder.name
  const transportBackup = folder.mode === 'Backup' && folder.encryption === 'Transport'

  const submit = () => {
    if (!ready) return
    void action.run(async () => onDeleted(await deleteFolder(folder.id, purge, purge ? folder.name : undefined)),
      { fallback: 'Could not delete the folder.' })
  }

  return (
    <Dialog title={`Delete ${folder.name}?`} onSubmit={submit} onClose={onCancel}
      actions={<button type="submit" className="danger" disabled={action.busy || !ready}>
        {action.busy ? 'Deleting…' : purge ? 'Delete folder and data' : 'Delete folder'}
      </button>}>
      <div className="dialog-message">
        <p>Every device stops syncing it. The files on your devices stay.</p>
        {!purge && (
          <p>
            The stored data stays in <code>{folder.rootPath}</code> on {folder.storageBackendName}.
            {transportBackup && (folder.recoveryKeyCreatedAt
              ? <> <strong>Its recovery key is then the only way to open those backups.</strong></>
              : <> <strong>This folder has no recovery key:</strong> once it is deleted, nothing can open those backups. Make one first (⋯ → Recovery key…) if you may need them.</>)}
            {folder.encryption === 'EndToEnd' && <> Its passphrase or recovery key still opens those backups.</>}
          </p>
        )}
      </div>

      <PurgeOption checked={purge} onChange={setPurge} name={folder.name} typed={typed} onTyped={setTyped} label="Also delete the stored data">
        Everything in <code>{folder.rootPath}</code> on {folder.storageBackendName} is deleted
        {folder.mode === 'Backup' ? ': all snapshots of this backup' : ', including versions and trash'}. Nothing outside that
        directory is touched.
      </PurgeOption>

      <ErrorMessage error={action.error} />
    </Dialog>
  )
}
