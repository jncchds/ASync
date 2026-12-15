import { useState } from 'react'
import {
  createFolder, isConflict, updateFolder,
  type Folder, type FolderEncryption, type FolderKind, type Retention, type SaveFolder, type StorageBackend, type SyncMode,
} from '../api'
import { useAction } from '../hooks/useAction'
import {
  changeCapFor, ENCRYPTION_CHOICES, encryptionLabel, FOLDER_TYPES, folderTypeLabel, formatWait, RETENTION_PRESETS, retentionPreset,
} from '../utils/folders'
import ConflictNotice from './ConflictNotice'
import { Dialog } from './ui/Dialog'
import { ErrorMessage } from './ui/Feedback'
import { InfoTip } from './ui/InfoTip'

/** The wait after local changes: the quiet period's presets (seconds; "Immediately" waits 5 seconds). */
const CHANGE_DELAYS: { seconds: number; label: string }[] = [
  { seconds: 5, label: 'Immediately' },
  { seconds: 60, label: '1 minute' },
  { seconds: 300, label: '5 minutes' },
  { seconds: 900, label: '15 minutes' },
  { seconds: 1800, label: '30 minutes' },
]

/** Where a phone puts each photo in a Photos folder (the server's PathTemplates.Default). */
const DEFAULT_PATH_TEMPLATE = '{yyyy}/{MM}/{name}'

/** How often a device reads the whole folder although it follows recorded changes (hours). */
const FULL_RESCANS: { hours: number; label: string }[] = [
  { hours: 6, label: 'Every 6 hours' },
  { hours: 12, label: 'Twice a day' },
  { hours: 24, label: 'Once a day' },
  { hours: 72, label: 'Every 3 days' },
  { hours: 168, label: 'Once a week' },
]

const RETENTION_FIELDS: { key: keyof Retention; label: string }[] = [
  { key: 'withinHours', label: 'Keep all made within (hours)' },
  { key: 'last', label: 'Newest' },
  { key: 'hourly', label: 'Hourly' },
  { key: 'daily', label: 'Daily' },
  { key: 'weekly', label: 'Weekly' },
  { key: 'monthly', label: 'Monthly' },
  { key: 'yearly', label: 'Yearly' },
]

/** The name and directory a phone folder starts with, replaced while they still hold another type's default. */
const KIND_DEFAULTS: Partial<Record<FolderKind, string>> = { Photos: 'Photos', Contacts: 'Contacts', Calendars: 'Calendars' }

interface Props {
  backends: StorageBackend[]
  /** The folder as currently loaded (live updates replace it while the form is open). */
  existing?: Folder
  /** Called with the saved folder (a new one may carry its recovery key, to be shown once). */
  onSaved: (saved: Folder) => void
  onCancel: () => void
  /** Discard the edits and start again from the latest version (after a 409). */
  onReload: () => void
}

/**
 * Create or edit a folder, in a dialog. The type (mode and kind), encryption, storage and directory are chosen once;
 * the rarely changed settings are under Advanced.
 */
export default function FolderForm({ backends, existing, onSaved, onCancel, onReload }: Props) {
  const [startRevision] = useState(existing?.revision)
  const [name, setName] = useState(existing?.name ?? '')
  const [mode, setMode] = useState<SyncMode>(existing?.mode ?? 'Backup')
  const [encryption, setEncryption] = useState<FolderEncryption>(existing?.encryption ?? 'None')
  const [kind, setKind] = useState<FolderKind>(existing?.kind ?? 'Files')
  const [backendId, setBackendId] = useState<number>(existing?.storageBackendId ?? backends[0]?.id ?? 0)
  const [rootPath, setRootPath] = useState(existing?.rootPath ?? '')
  const [interval, setIntervalMinutes] = useState(existing?.intervalMinutes ?? 60)
  const [excludes, setExcludes] = useState((existing?.excludes ?? []).join('\n'))
  const [retention, setRetention] = useState<Retention>(existing?.retention ?? RETENTION_PRESETS[0].retention)
  const [customRetention, setCustomRetention] = useState(() => retentionPreset(existing?.retention ?? RETENTION_PRESETS[0].retention) === null)
  const [versionsDays, setVersionsDays] = useState(existing?.versionsKeepDays ?? 30)
  const [trashDays, setTrashDays] = useState(existing?.trashKeepDays ?? 30)
  const [pruneDays, setPruneDays] = useState(existing?.pruneIntervalDays ?? 7)
  const [checkDays, setCheckDays] = useState(existing?.checkIntervalDays ?? 30)
  const [checkPercent, setCheckPercent] = useState(existing?.checkReadDataPercent ?? 10)
  const [changeDelay, setChangeDelay] = useState(existing?.changeDelaySeconds ?? 5)
  const [changeCap, setChangeCap] = useState(existing?.changeMaxDelaySeconds ?? changeCapFor(existing?.changeDelaySeconds ?? 5))
  const [fullRescan, setFullRescan] = useState(existing?.fullRescanHours ?? 12)
  const [pathTemplate, setPathTemplate] = useState(existing?.pathTemplate ?? DEFAULT_PATH_TEMPLATE)
  const [takeOver, setTakeOver] = useState(false)
  const [takeOverKey, setTakeOverKey] = useState('')
  const action = useAction()
  const [conflict, setConflict] = useState(false)

  const changedElsewhere = existing !== undefined && existing.revision !== startRevision
  const canTakeOver = encryption === 'Transport'

  const chooseType = (m: SyncMode, k: FolderKind) => {
    setMode(m)
    setKind(k)
    if (m !== 'Backup' && encryption === 'EndToEnd') setEncryption('None')
    // A phone folder's name and directory, unless something of one's own was typed.
    const defaults = ['', ...Object.values(KIND_DEFAULTS)]
    const next = KIND_DEFAULTS[k] ?? ''
    if (defaults.includes(name.trim())) setName(next)
    if (defaults.map(d => d.toLowerCase()).includes(rootPath.trim())) setRootPath(next.toLowerCase())
  }

  const save = async () => {
    setConflict(false)
    const req: SaveFolder = {
      name: name.trim(), mode, encryption, kind, storageBackendId: backendId, rootPath: rootPath.trim(),
      intervalMinutes: interval,
      excludes: excludes.split('\n').map(x => x.trim()).filter(Boolean),
      retention, versionsKeepDays: versionsDays, trashKeepDays: trashDays,
      pruneIntervalDays: pruneDays, checkIntervalDays: checkDays, checkReadDataPercent: checkPercent,
      changeDelaySeconds: changeDelay, changeMaxDelaySeconds: changeCap, fullRescanHours: fullRescan,
      pathTemplate: kind === 'Photos' && pathTemplate.trim() !== DEFAULT_PATH_TEMPLATE ? pathTemplate.trim() : undefined,
      expectedRevision: startRevision,
      recoveryKey: !existing && canTakeOver && takeOver ? takeOverKey.trim() : undefined,
    }
    let saved = null as Folder | null
    await action.run(async () => {
      try { saved = await (existing ? updateFolder(existing.id, req) : createFolder(req)) } catch (err) {
        if (!isConflict(err)) throw err
        setConflict(true)
      }
    }, { fallback: 'Could not save the folder.' })
    if (saved) onSaved(saved)
  }

  const sub = existing && <>
    {folderTypeLabel(existing.mode, existing.kind)}
    {encryptionLabel(existing.encryption) && ` · ${encryptionLabel(existing.encryption)}`}
    {' · '}{existing.storageBackendName} / <code>{existing.rootPath}</code>
  </>

  return (
    <Dialog title={existing ? `Edit ${existing.name}` : 'Add folder'} sub={sub} wide onSubmit={() => void save()} onClose={onCancel}
      actions={<button type="submit" disabled={action.busy || backends.length === 0}>{existing ? 'Save' : 'Add folder'}</button>}>
      {!existing && (
        <div className="type-picker compact">
          {FOLDER_TYPES.map(t => (
            <button type="button" key={t.label} className={`choice${t.mode === mode && t.kind === kind ? ' selected' : ''}`}
              onClick={() => chooseType(t.mode, t.kind)}>
              <strong>{t.label}</strong>
              <span className="muted">{t.blurb}</span>
            </button>
          ))}
        </div>
      )}

      <div className="form-row">
        <label>
          Name
          <input value={name} onChange={e => setName(e.target.value)} required maxLength={100} placeholder="Documents" />
        </label>
        {!existing && (
          <>
            <label>
              Storage
              <select value={backendId} onChange={e => setBackendId(Number(e.target.value))} required>
                {backends.map(b => <option key={b.id} value={b.id}>{b.name}{b.shared ? ' (shared)' : ''}</option>)}
              </select>
            </label>
            <label>
              Directory on the storage
              <InfoTip>Folders on one storage never share a directory, nor one inside another. It cannot change later.</InfoTip>
              <input value={rootPath} onChange={e => setRootPath(e.target.value)} required placeholder="documents" />
            </label>
          </>
        )}
        <label>
          Sync every (minutes)
          <input type="number" min={1} max={44640} value={interval} onChange={e => setIntervalMinutes(Number(e.target.value))} required />
        </label>
        {!existing && (
          <label className="full">
            Encryption
            <InfoTip>{ENCRYPTION_CHOICES.find(c => c.value === encryption)?.hint}</InfoTip>
            <select value={encryption} onChange={e => setEncryption(e.target.value as FolderEncryption)}>
              {ENCRYPTION_CHOICES.map(c =>
                <option key={c.value} value={c.value}>{c.label}</option>)}
            </select>
          </label>
        )}
      </div>

      <details className="advanced">
        <summary>Advanced</summary>
        <div className="form-row">
          {kind === 'Photos' && (
            <label className="full">
              Where photos go
              <InfoTip>
                Parts: {'{yyyy} {MM} {dd} {name} {stem} {ext} {type} {album} {device}'}. For a Nextcloud upload folder, for
                example <code>InstantUpload/Camera/{'{yyyy}'}/{'{MM}'}/{'{name}'}</code>. Photos already stored keep their place.
              </InfoTip>
              <input value={pathTemplate} onChange={e => setPathTemplate(e.target.value)} spellCheck={false}
                placeholder={DEFAULT_PATH_TEMPLATE} />
            </label>
          )}
          {mode !== 'Backup' && (
            <label>
              Wait after changes
              <InfoTip>Syncs once no file changed for this long, at the latest {formatWait(changeCap)} after the first change.</InfoTip>
              <select value={changeDelay} onChange={e => { const q = Number(e.target.value); setChangeDelay(q); setChangeCap(changeCapFor(q)) }}>
                {!CHANGE_DELAYS.some(d => d.seconds === changeDelay) && <option value={changeDelay}>{formatWait(changeDelay)}</option>}
                {CHANGE_DELAYS.map(d => <option key={d.seconds} value={d.seconds}>{d.label}</option>)}
              </select>
            </label>
          )}
          {kind === 'Files' && (
            <label>
              Read the whole folder
              <InfoTip>Devices look only at what changed; this often they read through everything, to catch what watching cannot see.</InfoTip>
              <select value={fullRescan} onChange={e => setFullRescan(Number(e.target.value))}>
                {!FULL_RESCANS.some(r => r.hours === fullRescan) && <option value={fullRescan}>Every {fullRescan} hours</option>}
                {FULL_RESCANS.map(r => <option key={r.hours} value={r.hours}>{r.label}</option>)}
              </select>
            </label>
          )}
          {mode === 'Backup' ? (
            <>
              <label className="full">
                Snapshots to keep <span className="muted">(per device)</span>
                <select value={customRetention ? 'custom' : retentionPreset(retention) ?? 'custom'}
                  onChange={e => {
                    const preset = RETENTION_PRESETS.find(p => p.id === e.target.value)
                    setCustomRetention(!preset)
                    if (preset) setRetention(preset.retention)
                  }}>
                  {RETENTION_PRESETS.map(p => <option key={p.id} value={p.id}>{p.label}</option>)}
                  <option value="custom">Custom</option>
                </select>
              </label>
              <label>
                Free space every (days)
                <input type="number" min={0} max={3650} value={pruneDays} onChange={e => setPruneDays(Number(e.target.value))} title="0 = never" />
              </label>
              <label>
                Verify every (days)
                <input type="number" min={0} max={3650} value={checkDays} onChange={e => setCheckDays(Number(e.target.value))} title="0 = never" />
              </label>
              <label>
                Data read back per verify (%)
                <input type="number" min={0} max={100} value={checkPercent} onChange={e => setCheckPercent(Number(e.target.value))} />
              </label>
            </>
          ) : (
            <>
              <label>
                Keep old versions (days)
                <input type="number" min={0} max={3650} value={versionsDays} onChange={e => setVersionsDays(Number(e.target.value))} />
              </label>
              <label>
                Keep deleted files (days)
                <input type="number" min={0} max={3650} value={trashDays} onChange={e => setTrashDays(Number(e.target.value))} />
              </label>
            </>
          )}
        </div>
        {mode === 'Backup' && customRetention && (
          <div className="form-row compact">
            {RETENTION_FIELDS.map(f => (
              <label key={f.key}>
                {f.label}
                <input type="number" min={0} value={retention[f.key] ?? ''}
                  onChange={e => setRetention(r => ({ ...r, [f.key]: f.key === 'withinHours' && e.target.value === '' ? null : Number(e.target.value) }))} />
              </label>
            ))}
          </div>
        )}
        {kind === 'Files' && (
          <label>
            Exclude <span className="muted">(one pattern per line, like .gitignore)</span>
            <textarea rows={3} value={excludes} onChange={e => setExcludes(e.target.value)} placeholder={'node_modules/\n*.tmp'} />
          </label>
        )}
        {!existing && canTakeOver && (
          <>
            <label className="checkbox">
              <input type="checkbox" checked={takeOver} onChange={e => setTakeOver(e.target.checked)} />
              The directory already holds backups from an earlier ASync server: take them over
            </label>
            {takeOver && (
              <label>
                Their recovery key
                <input value={takeOverKey} onChange={e => setTakeOverKey(e.target.value)} required autoComplete="off" spellCheck={false}
                  placeholder="ABCD-EFGH-…" />
              </label>
            )}
          </>
        )}
      </details>

      {changedElsewhere && !conflict && <p className="hint warning-text">This folder was changed elsewhere since you opened it.</p>}
      {conflict && <ConflictNotice onReload={onReload} />}
      <ErrorMessage error={action.error} />
    </Dialog>
  )
}
