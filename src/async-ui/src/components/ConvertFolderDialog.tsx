import { useState } from 'react'
import { convertFolder, type Folder, type FolderEncryption } from '../api'
import { useAction } from '../hooks/useAction'
import { ENCRYPTION_CHOICES, encryptionLabel } from '../utils/folders'
import { Dialog } from './ui/Dialog'
import { ErrorMessage } from './ui/Feedback'

interface Props {
  folder: Folder
  /** Started; `recoveryKey`: the folder now has the server's key, and this is its recovery key (shown once). */
  onStarted: (recoveryKey: string | null) => void
  onCancel: () => void
}

/**
 * Convert…: a backup repository becomes an open-layout folder (its files as they are on the storage, every snapshot kept), or an
 * open-layout folder changes its encryption in place. The server runs it in the background; a job that involves end-to-end
 * encryption runs on one of the folder's devices. The folder's devices pause it meanwhile.
 */
export default function ConvertFolderDialog({ folder, onStarted, onCancel }: Props) {
  const repository = folder.layout === 'Repository'
  const choices = ENCRYPTION_CHOICES.filter(c => repository
    ? c.value === folder.encryption || c.value === 'None'
    : c.value !== folder.encryption && (c.value === 'None' || folder.encryption === 'None') && (!c.backupOnly || folder.mode === 'Backup'))
  const [encryption, setEncryption] = useState<FolderEncryption>(choices[0]?.value ?? 'None')
  const action = useAction()
  const onDevice = folder.encryption === 'EndToEnd' || encryption === 'EndToEnd'

  const submit = () => void action.run(async () => onStarted((await convertFolder(folder.id, { encryption })).recoveryKey),
    { fallback: 'Could not start the conversion.' })

  return (
    <Dialog title={`Convert ${folder.name}`} onSubmit={submit} onClose={onCancel}
      actions={<button type="submit" disabled={action.busy || choices.length === 0}>{action.busy ? 'Starting…' : 'Convert'}</button>}>
      <div className="dialog-message">
        {repository ? (
          <p>
            This backup is a repository: its files are only readable through ASync. Converted, <code>{folder.rootPath}</code> holds
            the newest snapshot's files as they are, and every snapshot stays in <code>.async/history</code>, nothing uploaded again.
          </p>
        ) : (
          <p>
            Now: {encryptionLabel(folder.encryption) || 'not encrypted'}. Every file is rewritten on the storage, under its new name.
          </p>
        )}
      </div>
      <div className="form-row">
        <label className="full">
          Encryption afterwards
          <select value={encryption} onChange={e => setEncryption(e.target.value as FolderEncryption)}>
            {choices.map(c => <option key={c.value} value={c.value}>{c.label}{repository && c.value === folder.encryption ? ' (as now)' : ''}</option>)}
          </select>
        </label>
      </div>
      {!repository && folder.encryption === 'None' && encryption !== 'None' && (
        <p className="hint">
          The history keeps its keys: earlier versions were readable by anyone with the storage while the folder was unencrypted,
          and stay so for whoever copied them then.
        </p>
      )}
      <p className="hint">
        {onDevice
          ? <>A device runs it: on one of the folder's devices, run <code>async-cli convert --folder {folder.id}</code>.</>
          : 'The server runs it in the background; this card shows how far it is.'}
        {' '}The folder's devices pause it until it is done.
      </p>
      <ErrorMessage error={action.error} />
    </Dialog>
  )
}
