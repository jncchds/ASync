import { useState } from 'react'
import { Link } from 'react-router-dom'
import {
  cancelFolderDeviceRun, detachFolderDevice, getAlertIncidents, getDevices, getFolders, getStorageBackends, moveFolder, syncFolderDeviceNow,
  type AlertIncident, type Device, type Folder, type FolderDevice, type FolderUsage,
} from '../api'
import ConvertFolderDialog from '../components/ConvertFolderDialog'
import DeleteFolderDialog from '../components/DeleteFolderDialog'
import FolderDeviceForm from '../components/FolderDeviceForm'
import FolderForm from '../components/FolderForm'
import PlainFileBrowser from '../components/PlainFileBrowser'
import PurgeList from '../components/PurgeList'
import RecoveryKeyDialog from '../components/RecoveryKeyDialog'
import SnapshotBrowser from '../components/SnapshotBrowser'
import SyncNowDialog from '../components/SyncNowDialog'
import { Empty, ErrorMessage, Loading } from '../components/ui/Feedback'
import { MoreMenu } from '../components/ui/MoreMenu'
import { StatusPill } from '../components/ui/StatusPill'
import { useAction } from '../hooks/useAction'
import { useAuth } from '../hooks/useAuth'
import { useDialogs } from '../hooks/useDialogs'
import { useResource } from '../hooks/useResource'
import { useSyncEvents } from '../hooks/useSyncEvents'
import { ALERT_KIND_LABELS, alertTone, openByDevice } from '../utils/alerts'
import {
  ALL_COLLECTIONS, collectionCountText, countText, describeCollections, describeMedia, encryptionLabel, EVERYTHING, folderTypeLabel,
} from '../utils/folders'
import { formatBytes, formatDate, formatMinutes, plural, relativeTime } from '../utils/format'

/** What a folder takes on its storage, as last counted: "1.2 GB on storage (3,412 files)", or deduplicated data for backups. */
function FolderSize({ usage, backup, open }: { usage: FolderUsage | null; backup: boolean; open: boolean }) {
  if (usage === null || usage.scannedAt === null)
    return <span className="muted" title={usage?.scanError ?? 'The server counts folders in the background every few hours.'}>size not counted yet</span>
  const pending = usage.pendingBytes > 0 ? `, plus ${formatBytes(usage.pendingBytes)} uploaded since` : ''
  const title = `Counted ${formatDate(usage.scannedAt)}${pending}.${usage.scanError ? `\nThe last count failed: ${usage.scanError}` : ''}`
  return (
    <span title={title}>
      {formatBytes(usage.bytes + usage.pendingBytes)} on storage
      {backup && open
        ? <> ({plural(usage.files, 'file')}{usage.snapshots === null ? '' : usage.snapshots === 0 ? ', no snapshot yet' : `, ${plural(usage.snapshots, 'snapshot')}`})</>
        : backup
        ? usage.dataBytes !== null && <> ({formatBytes(usage.dataBytes)} of data in {plural(usage.snapshots ?? 0, 'snapshot')})</>
        : <> ({plural(usage.files, 'file')}{usage.historyBytes ? `, ${formatBytes(usage.historyBytes)} versions and trash` : ''})</>}
      {usage.scanError && <span className="error-text"> ⚠</span>}
    </span>
  )
}

/**
 * A folder's one state pill: an end-to-end folder not set up yet; then what needs doing or failed (verify; for a Backup folder also freeing space, no
 * recovery key), else when it was last verified. The details are in its title.
 */
function HealthPill({ f }: { f: Folder }) {
  if (!f.repositoryReady)
    return f.encryption === 'EndToEnd'
      ? <StatusPill tone="warning" title="Set it up on one of its devices: the app asks for a passphrase (or async-cli init-encryption). Keep the passphrase and recovery key safe.">Not set up yet</StatusPill>
      : null
  const files = f.lastFileCheck
  const filesLine = files
    ? 'Stored files checked' + (files.ok ? ' ' : ' (failed) ') + formatDate(files.at) + (files.message ? ': ' + files.message : '')
    : 'Stored files not checked yet'
  if (files && !files.ok)
    return <StatusPill tone="danger" title={filesLine}>⚠ Verify failed</StatusPill>
  if (f.mode !== 'Backup')
    return files ? <StatusPill tone="success" title={filesLine}>✓ Verified {relativeTime(files.at)}</StatusPill> : null
  const by = (s: { by: string | null }) => s.by ? ` by ${s.by}` : ''
  const lines = [
    f.lastCheck ? `Verified${f.lastCheck.ok ? '' : ' (failed)'} ${formatDate(f.lastCheck.at)}${by(f.lastCheck)}${f.lastCheck.message ? `: ${f.lastCheck.message}` : ''}` : 'Not verified yet',
    f.lastPrune ? `Space freed${f.lastPrune.ok ? '' : ' (failed)'} ${formatDate(f.lastPrune.at)}${by(f.lastPrune)}${f.lastPrune.message ? `: ${f.lastPrune.message}` : ''}` : 'Space not freed yet',
    `Verify ${f.checkIntervalDays > 0 ? `every ${plural(f.checkIntervalDays, 'day')}` : 'off'}, free space ${f.pruneIntervalDays > 0 ? `every ${plural(f.pruneIntervalDays, 'day')}` : 'off'} (Edit → Advanced).`,
  ]
  if (f.layout === 'Open') lines.unshift(filesLine)
  const title = lines.join('\n')
  if (f.lastCheck && !f.lastCheck.ok)
    return <StatusPill tone="danger" title={`${title}\nSome backups in this folder may not restore.`}>⚠ Verify failed</StatusPill>
  if (f.lastPrune && !f.lastPrune.ok)
    return <StatusPill tone="warning" title={`${title}\nNothing was lost; it is tried again within a day.`}>⚠ Freeing space failed</StatusPill>
  if (f.encryption === 'Transport' && f.recoveryKeyCreatedAt === null)
    return <StatusPill tone="warning" title={`Its backups can only be read with a key kept in this server's database. Make one: ⋯ → Recovery key….\n${title}`}>No recovery key</StatusPill>
  return f.lastCheck
    ? <StatusPill tone="success" title={title}>✓ Verified {relativeTime(f.lastCheck.at)}</StatusPill>
    : <StatusPill title={title}>Not verified yet</StatusPill>
}

/** Which device dialog is open: editing a device's settings (deviceId), adding one, or moving a removed device's settings to another (movingFrom). */
type DeviceEdit = { folderId: number; deviceId?: string; movingFrom?: string }

/** Synced and backed-up folders: what they are, where they are stored, and which devices sync them. */
export default function Folders() {
  const { user } = useAuth()
  const dialogs = useDialogs()
  const main = useResource(() => Promise.all([getFolders(), getStorageBackends(), getDevices()]),
    ['config.changed', 'folder.status', 'usage.changed'], 'Could not load folders.')
  // Open incidents only (resolved within the last 0 days = none), for the device rows; a failure there must not hide the folders.
  const incidents = useResource(() => getAlertIncidents(0), ['alerts.changed'])
  const [folders, backends, allDevices] = main.data ?? [null, [], []]
  const devices = allDevices.filter(x => !x.revokedAt)
  const [editing, setEditing] = useState<number | 'new' | null>(null)
  const [deviceEdit, setDeviceEdit] = useState<DeviceEdit | null>(null)
  /** The folder whose files or snapshots are open. */
  const [browsing, setBrowsing] = useState<{ id: number; view: 'files' | 'snapshots' } | null>(null)
  /** The recovery-key dialog: a new folder's key to show once, or asking for a new key. */
  const [recoveryFor, setRecoveryFor] = useState<{ folderId: number; shown?: string } | null>(null)
  /** Bumped to re-create open forms from the latest data (after a conflict). */
  const [generation, setGeneration] = useState(0)
  /** Bumped when a device reports a sync, so an open snapshot list picks up new snapshots. */
  const [syncReports, setSyncReports] = useState(0)
  const [deleting, setDeleting] = useState<number | null>(null)
  const [converting, setConverting] = useState<number | null>(null)
  const action = useAction(main.reload)

  const live = useSyncEvents(e => { if (e.name === 'folder.status') setSyncReports(n => n + 1) })

  const reload = async () => {
    await main.reload()
    setGeneration(g => g + 1)
  }

  const detach = async (f: Folder, d: FolderDevice) => {
    if (await dialogs.confirm({
      title: `Stop syncing ${f.name} on ${d.deviceName}?`, message: 'Its local files stay.', confirmLabel: 'Remove', danger: true,
    })) await action.run(() => detachFolderDevice(f.id, d.deviceId))
  }

  const move = async (f: Folder) => {
    if (await dialogs.confirm({
      title: `Move ${f.name} on the storage?`,
      message: `Its files go from ${f.location} to ${f.moveTo} on ${f.storageBackendName}. The move waits for running syncs; the folder's devices then pause until it is done. They upload nothing again.${f.encryption !== 'None' ? ' If you noted the location with the recovery key, note the new one.' : ''}`,
      confirmLabel: 'Move',
    })) await action.run(() => moveFolder(f.id))
  }

  const current = (id: number | null | undefined) => id == null ? undefined : folders?.find(f => f.id === id)
  const editingFolder = typeof editing === 'number' ? current(editing) : undefined
  const recoveryFolder = current(recoveryFor?.folderId)
  const deletingFolder = current(deleting)
  const convertingFolder = current(converting)
  const deviceFolder = current(deviceEdit?.folderId)
  const deviceAlerts = openByDevice(incidents.data ?? [])

  return (
    <>
      <div className="header">
        <h1>Folders</h1>
        <div className="header-actions">
          <span className={`live live-${live}`} title="Updates from your devices appear here as they happen.">
            ● {live === 'live' ? 'Live' : live === 'connecting' ? 'Connecting…' : 'Offline'}
          </span>
          <button onClick={() => setEditing('new')} disabled={backends.length === 0}>Add folder</button>
        </div>
      </div>
      <ErrorMessage error={main.error || action.error} />
      {folders !== null && backends.length === 0 && (
        <p className="hint">First <Link to="/storage">add storage</Link> where your folders will be kept.</p>
      )}

      {editing !== null && (editing === 'new' || editingFolder) && (
        <FolderForm
          key={`${editing}-${generation}`}
          backends={backends}
          existing={editingFolder}
          onSaved={saved => {
            setEditing(null)
            if (saved.recoveryKey) setRecoveryFor({ folderId: saved.id, shown: saved.recoveryKey })
            void main.reload()
          }}
          onCancel={() => setEditing(null)}
          onReload={reload}
        />
      )}
      {recoveryFor && recoveryFolder && (
        <RecoveryKeyDialog key={recoveryFolder.id} folder={recoveryFolder} shown={recoveryFor.shown} onClose={() => setRecoveryFor(null)} />
      )}
      {convertingFolder && (
        <ConvertFolderDialog key={convertingFolder.id} folder={convertingFolder} onCancel={() => setConverting(null)} onStarted={recoveryKey => {
          setConverting(null)
          if (recoveryKey) setRecoveryFor({ folderId: convertingFolder.id, shown: recoveryKey })
          void main.reload()
        }} />
      )}
      {deletingFolder && (
        <DeleteFolderDialog key={deletingFolder.id} folder={deletingFolder} onCancel={() => setDeleting(null)} onDeleted={() => {
          setDeleting(null)
          if (browsing?.id === deletingFolder.id) setBrowsing(null)
          void main.reload()
        }} />
      )}
      {deviceEdit && deviceFolder && (
        <FolderDeviceForm
          key={`${deviceEdit.folderId}-${deviceEdit.deviceId ?? deviceEdit.movingFrom ?? 'new'}-${generation}`}
          folder={deviceFolder}
          devices={devices}
          existing={deviceFolder.devices.find(d => d.deviceId === deviceEdit.deviceId)}
          movingFrom={deviceFolder.devices.find(d => d.deviceId === deviceEdit.movingFrom)}
          onSaved={() => { setDeviceEdit(null); void main.reload() }}
          onCancel={() => setDeviceEdit(null)}
          onReload={reload}
        />
      )}
      <PurgeList owner={user?.username} />

      {folders === null ? <Loading /> : folders.length === 0 ? (
        <Empty>No folders yet. Add one, then attach the devices that should sync it.</Empty>
      ) : (
        <div className="card-list">
          {folders.map(f => {
            // The files on the storage and the snapshots of backups, unless end-to-end: the server can show them.
            const browsable = f.encryption !== 'EndToEnd' && (f.mode !== 'Backup' || f.repositoryReady)
            const views = !browsable ? [] : f.mode !== 'Backup' ? ['files' as const]
              : f.layout === 'Open' ? ['files' as const, 'snapshots' as const] : ['snapshots' as const]
            const view = browsing?.id === f.id ? browsing.view : null
            return (
              <div key={f.id} className="card folder">
                <div className="item-head">
                  <div className="item-main">
                    <div className="item-title">
                      <strong>{f.name}</strong>
                      <StatusPill tone="accent">{folderTypeLabel(f.mode, f.kind)}{encryptionLabel(f.encryption) && ` · ${encryptionLabel(f.encryption)}`}</StatusPill>
                      <HealthPill f={f} />
                      <ConversionPill f={f} />
                    </div>
                    <div className="item-meta">
                      <span>{f.storageBackendName}</span>
                      <code>{f.location}</code>
                      <span>every {formatMinutes(f.intervalMinutes)}</span>
                      <FolderSize usage={f.usage} backup={f.mode === 'Backup'} open={f.layout === 'Open'} />
                    </div>
                  </div>
                  <div className="row-actions">
                    {views.map(v => (
                      <button key={v} className={`secondary small${view === v ? ' active' : ''}`} aria-expanded={view === v}
                        onClick={() => setBrowsing(view === v ? null : { id: f.id, view: v })}>{v === 'files' ? 'Files' : 'Snapshots'}</button>
                    ))}
                    <button className="secondary small" onClick={() => setEditing(f.id)}>Edit</button>
                    <MoreMenu items={[
                      f.encryption === 'Transport' && browsable && { label: 'Recovery key…', onClick: () => setRecoveryFor({ folderId: f.id }) },
                      !f.conversion?.running && (f.repositoryReady || f.mode !== 'Backup') && { label: 'Convert…', onClick: () => setConverting(f.id) },
                      !f.conversion?.running && f.moveTo !== null && { label: 'Move on the storage…', onClick: () => void move(f) },
                      { label: 'Delete folder…', danger: true, onClick: () => setDeleting(f.id) },
                    ]} />
                  </div>
                </div>

                {view === 'snapshots' && <SnapshotBrowser folder={f} refresh={syncReports} />}
                {view === 'files' && <PlainFileBrowser folder={f} refresh={syncReports} />}

                <div className="folder-devices">
                  {f.devices.length === 0 ? (
                    <p className="hint">No devices yet: nothing syncs until you add one.</p>
                  ) : (
                    <div className="table-wrap inset">
                      <table className="stack">
                        <thead><tr><th>Device</th><th>{f.kind !== 'Files' ? 'Backs up' : 'Folder on the device'}</th>{f.mode === 'Mirror' && <th>Direction</th>}<th>Last sync</th><th></th></tr></thead>
                        <tbody>
                          {f.devices.map(d => (
                            <DeviceRow key={d.deviceId} folder={f} member={d} devices={devices} alert={deviceAlerts.get(`${f.id}:${d.deviceId}`)}
                              onEdit={() => setDeviceEdit({ folderId: f.id, deviceId: d.deviceId })}
                              onMove={() => setDeviceEdit({ folderId: f.id, movingFrom: d.deviceId })}
                              onRemove={() => void detach(f, d)} />
                          ))}
                        </tbody>
                      </table>
                    </div>
                  )}
                  <button className="secondary small" onClick={() => setDeviceEdit({ folderId: f.id })}>Add device</button>
                </div>
              </div>
            )
          })}
        </div>
      )}
    </>
  )
}

/** A conversion under way: how far it is, or why it stopped. */
function ConversionPill({ f }: { f: Folder }) {
  const c = f.conversion
  if (!c?.running) return null
  const moving = c.kind === 'Location'
  const share = c.total > 0 ? ` ${Math.floor(100 * c.done / c.total)}%` : ''
  return c.error
    ? <StatusPill tone="danger" title={`${c.step}\n${c.error}\nIt is tried again${c.runBy === 'device' ? ' when async-cli convert runs again' : ' every minute'}.`}>{moving ? 'Move stopped' : 'Conversion stopped'}</StatusPill>
    : <StatusPill tone="warning" title={`${c.step}. The folder's devices pause it until it is done.`}>{moving ? 'Moving' : 'Converting'}{share}</StatusPill>
}

/** "Wi-Fi · charging": the run conditions as one pill, or nothing. */
function ConditionsPill({ d }: { d: FolderDevice }) {
  const c = d.conditions
  const parts = [c.unmeteredOnly && 'Wi-Fi', c.chargingOnly && 'charging', c.batteryNotLow && 'battery not low'].filter(Boolean) as string[]
  if (parts.length === 0) return null
  const text = parts.join(' · ')
  return <StatusPill title={`Runs by itself only: ${text}`}>{text.charAt(0).toUpperCase() + text.slice(1)}</StatusPill>
}

/** One device of a folder: its state and conditions as two pills at most, what it syncs, its last sync, and Sync now / Edit / ⋯. */
function DeviceRow({ folder: f, member: d, devices, alert, onEdit, onMove, onRemove }: {
  folder: Folder
  member: FolderDevice
  devices: Device[]
  alert: AlertIncident | undefined
  onEdit: () => void
  onMove: () => void
  onRemove: () => void
}) {
  // Removed on the Devices page (adding a computer or phone again makes a new device): it no longer syncs.
  const device = devices.find(x => x.id === d.deviceId)
  const gone = !device
  /** Sync now: what the server said (the device was told, woken, or could not be reached). */
  const [syncNote, setSyncNote] = useState<string | null>(null)
  /** The last Sync now kept some run conditions: if the device then waits for them, the row says so plainly. */
  const [keptConditions, setKeptConditions] = useState(false)
  const [choosing, setChoosing] = useState(false)
  const sync = useAction()
  const stop = useAction()
  const hasConditions = d.conditions.unmeteredOnly || d.conditions.chargingOnly || d.conditions.batteryNotLow
  const running = !!d.runningSince

  /** Sync now: at once without run conditions; otherwise the choice of which to ignore. */
  const syncNow = async () => {
    setSyncNote(null)
    setKeptConditions(false)
    if (hasConditions) { setChoosing(true); return }
    let text = ''
    if (await sync.run(async () => { text = await syncFolderDeviceNow(f.id, d.deviceId) }, { fallback: 'Could not reach the device.' })) setSyncNote(text)
  }

  const stopRun = async () => {
    setSyncNote(null)
    let text = ''
    if (await stop.run(async () => { text = await cancelFolderDeviceRun(f.id, d.deviceId) }, { fallback: 'Could not reach the device.' })) setSyncNote(text)
  }

  const state = gone
    ? <StatusPill tone="danger" title="Removed from your account; it no longer syncs. After a reinstall, use Reclaim… on Devices; or move its settings to another device, or remove it here.">Removed device</StatusPill>
    : running ? <StatusPill tone="accent" title={`Since ${formatDate(d.runningSince!)}`}>{f.mode === 'Backup' ? 'Backing up' : 'Syncing'}</StatusPill>
    : alert ? <StatusPill tone={alertTone(alert.kind)} title={alert.detail}>⚠ {ALERT_KIND_LABELS[alert.kind]}</StatusPill>
    : d.paused ? <StatusPill tone="warning">Paused</StatusPill>
    : d.waiting ? <StatusPill title={d.waiting}>Waiting</StatusPill>
    : null

  return (
    <tr>
      <td className="title-cell">
        <span>{d.deviceName}{state && <> {state}</>}{!gone && <> <ConditionsPill d={d} /></>}</span>
      </td>
      <td data-label={f.kind !== 'Files' ? 'Backs up' : 'Folder'} className="wrap">
        {f.kind === 'Contacts' || f.kind === 'Calendars'
          ? <span>
              {describeCollections(f.kind, d.collections ?? ALL_COLLECTIONS)}
              {d.collectionCounts && (
                <span className="hint">
                  {collectionCountText(f.kind, d.collectionCounts)} · {formatBytes(d.collectionCounts.bytes)} in the last snapshot
                </span>
              )}
            </span>
          : f.kind === 'Photos'
          ? <span>
              {describeMedia(d.media ?? EVERYTHING)}
              {d.mediaCounts && (
                <span className="hint">
                  {countText(d.mediaCounts.photos, d.mediaCounts.videos)} · {formatBytes(d.mediaCounts.bytes)} in the last snapshot
                </span>
              )}
            </span>
          : <code title={d.localPath}>{d.localPath}</code>}
      </td>
      {f.mode === 'Mirror' && (
        <td data-label="Direction" className="nowrap"><span>{d.direction === 'Download' ? '⬇ Download' : '⬆ Upload'}</span></td>
      )}
      <td data-label="Last sync" className="wrap">
        {d.lastSyncAt === null ? <span className="muted">Never</span> : (
          <span title={`${formatDate(d.lastSyncAt)}${d.lastSyncMessage ? `\n${d.lastSyncMessage}` : ''}`}>
            <span className={`status-line ${d.lastSyncOk ? 'success-text' : 'error-text'}`}>
              <span className="dot">●</span>{relativeTime(d.lastSyncAt)}
            </span>
            {d.lastSyncMessage && <span className="hint">{d.lastSyncMessage}</span>}
          </span>
        )}
        {d.changesWaitingUntil && (
          <span className="hint" title={formatDate(d.changesWaitingUntil)}>Changes waiting: syncs {relativeTime(d.changesWaitingUntil)}</span>
        )}
        {keptConditions && d.waiting && !running
          ? <span className="hint error-text">Did not start: {d.waiting}. It syncs by itself once that holds, or use Sync now and ignore it.</span>
          : d.waiting && !running && <span className="hint">{d.waiting}</span>}
        {syncNote && !(keptConditions && d.waiting) && <span className="hint success-text">{syncNote}</span>}
        {sync.error && <span className="hint error-text">{sync.error}</span>}
        {stop.error && <span className="hint error-text">{stop.error}</span>}
        {choosing && (
          <SyncNowDialog folder={f} member={d} device={device}
            onSent={(text, keeps) => { setChoosing(false); setSyncNote(text); setKeptConditions(keeps) }}
            onCancel={() => setChoosing(false)} />
        )}
      </td>
      <td className="actions-cell">
        <div className="row-actions">
          {gone
            ? <button className="secondary small" onClick={onMove}
                title={`Give another device ${d.deviceName}'s folder path, ignore list and settings; ${d.deviceName} leaves the folder`}>Move to…</button>
            : <>
                {running
                  ? <button className="danger small" onClick={() => void stopRun()} disabled={stop.busy}
                      title={`Stop this run on ${d.deviceName}: what was transferred stays, and it continues when next due`}>
                      {stop.busy ? 'Stopping…' : 'Stop'}
                    </button>
                  : <button className="secondary small" onClick={() => void syncNow()} disabled={sync.busy || d.paused}
                      title={d.paused ? 'Paused on this device: resume it first'
                        : hasConditions ? `Ask ${d.deviceName} to sync this folder now; choose which run conditions to ignore`
                        : `Ask ${d.deviceName} to sync this folder now`}>
                      {sync.busy ? 'Asking…' : hasConditions ? 'Sync now…' : 'Sync now'}
                    </button>}
                <button className="secondary small" onClick={onEdit}>Edit</button>
              </>}
          <MoreMenu items={[{ label: 'Remove from folder…', danger: true, onClick: onRemove }]} />
        </div>
      </td>
    </tr>
  )
}
