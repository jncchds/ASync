import { useState } from 'react'
import { Link } from 'react-router-dom'
import {
  detachFolderDevice, getAlertIncidents, getDevices, getFolders, getStorageBackends, getUsage, syncFolderDeviceNow,
  type AlertIncident, type Device, type Folder, type FolderDevice, type FolderUsage, type MaintenanceStatus,
} from '../api'
import DeleteFolderPanel from '../components/DeleteFolderPanel'
import FolderDeviceForm from '../components/FolderDeviceForm'
import FolderForm from '../components/FolderForm'
import PlainFileBrowser from '../components/PlainFileBrowser'
import PurgeList from '../components/PurgeList'
import RecoveryKeyPanel from '../components/RecoveryKeyPanel'
import SnapshotBrowser from '../components/SnapshotBrowser'
import UsageSummary from '../components/UsageSummary'
import { Empty, ErrorMessage, Loading } from '../components/ui/Feedback'
import { StatusPill } from '../components/ui/StatusPill'
import { useAction } from '../hooks/useAction'
import { useAuth } from '../hooks/useAuth'
import { useDialogs } from '../hooks/useDialogs'
import { useResource } from '../hooks/useResource'
import { useSyncEvents } from '../hooks/useSyncEvents'
import { ALERT_KIND_LABELS, alertTone, openByDevice } from '../utils/alerts'
import {
  ALL_COLLECTIONS, collectionCountText, countText, describeCollections, describeMedia, EVERYTHING, formatWait, kindLabel, modeLabel,
} from '../utils/folders'
import { formatBytes, formatDate, formatMinutes, plural, relativeTime } from '../utils/format'

/** What a folder takes on its storage, as last counted: "1.2 GB · 3,412 files", with versions and trash or deduplicated data. */
function FolderSize({ usage, backup }: { usage: FolderUsage | null; backup: boolean }) {
  if (usage === null || usage.scannedAt === null)
    return <span className="muted" title={usage?.scanError ?? 'The server counts folders in the background every few hours.'}>size not counted yet</span>
  const pending = usage.pendingBytes > 0 ? `, plus ${formatBytes(usage.pendingBytes)} uploaded since` : ''
  const title = `Counted ${formatDate(usage.scannedAt)}${pending}.${usage.scanError ? `\nThe last count failed: ${usage.scanError}` : ''}`
  return (
    <span title={title}>
      {formatBytes(usage.bytes + usage.pendingBytes)} on storage
      {backup
        ? usage.dataBytes !== null && <> ({formatBytes(usage.dataBytes)} of data in {plural(usage.snapshots ?? 0, 'snapshot')}, deduplicated)</>
        : <> ({plural(usage.files, 'file')}{usage.historyBytes ? `, ${formatBytes(usage.historyBytes)} versions and trash` : ''})</>}
      {usage.scanError && <span className="error-text"> ⚠</span>}
    </span>
  )
}

/** The last prune or check of a Backup folder as a pill: green when fine, red when failed, grey when not run or off. */
function MaintenancePill({ status, intervalDays, done, failed, never, off }: {
  status: MaintenanceStatus | null
  intervalDays: number
  done: string
  failed: string
  never: string
  off: string
}) {
  const schedule = intervalDays > 0 ? `Scheduled every ${intervalDays === 1 ? 'day' : plural(intervalDays, 'day')}.` : 'Not scheduled (set in Edit).'
  if (status === null) return <StatusPill title={schedule}>{intervalDays > 0 ? never : off}</StatusPill>
  const title = `${formatDate(status.at)}${status.by ? ` by ${status.by}` : ''}${status.message ? `\n${status.message}` : ''}\n${schedule}`
  return status.ok
    ? <StatusPill tone="success" title={title}>✓ {done} {relativeTime(status.at)}</StatusPill>
    : <StatusPill tone="danger" title={title}>⚠ {failed} {relativeTime(status.at)}</StatusPill>
}

/** Which device form is open: editing a device's settings (deviceId), adding one, or moving a removed device's settings to another (movingFrom). */
type DeviceEdit = { folderId: number; deviceId?: string; movingFrom?: string }

/** Synced and backed-up folders: what they are, where they are stored, and which devices sync them. */
export default function Folders() {
  const { user } = useAuth()
  const dialogs = useDialogs()
  const main = useResource(() => Promise.all([getFolders(), getStorageBackends(), getDevices()]),
    ['config.changed', 'folder.status', 'usage.changed'], 'Could not load folders.')
  // Only open incidents (resolved within the last 0 days = none) and the storage use; failures there must not hide the folders.
  const incidents = useResource(() => getAlertIncidents(0), ['alerts.changed'])
  const usage = useResource(getUsage, ['usage.changed'])
  const [folders, backends, allDevices] = main.data ?? [null, [], []]
  const devices = allDevices.filter(x => !x.revokedAt)
  const [editing, setEditing] = useState<number | 'new' | null>(null)
  const [deviceEdit, setDeviceEdit] = useState<DeviceEdit | null>(null)
  const [browsing, setBrowsing] = useState<number | null>(null)
  /** The recovery-key panel: a new folder's key to show once, or asking for a new key. */
  const [recoveryFor, setRecoveryFor] = useState<{ folderId: number; shown?: string } | null>(null)
  /** Bumped to re-create open forms from the latest data (after a conflict). */
  const [generation, setGeneration] = useState(0)
  /** Bumped when a device reports a sync, so an open snapshot list picks up new snapshots. */
  const [syncReports, setSyncReports] = useState(0)
  /** The folder whose delete panel is open. */
  const [deleting, setDeleting] = useState<number | null>(null)
  const action = useAction(main.reload)

  const live = useSyncEvents(e => { if (e.name === 'folder.status') setSyncReports(n => n + 1) })

  const reload = async () => {
    await main.reload()
    setGeneration(g => g + 1)
  }

  const deleted = (f: Folder) => {
    setDeleting(null)
    if (browsing === f.id) setBrowsing(null)
    if (recoveryFor?.folderId === f.id) setRecoveryFor(null)
    void main.reload()
  }

  const detach = async (f: Folder, d: FolderDevice) => {
    if (await dialogs.confirm({
      title: `Stop syncing ${f.name} on ${d.deviceName}?`, message: 'Its local files stay.', confirmLabel: 'Remove', danger: true,
    })) await action.run(() => detachFolderDevice(f.id, d.deviceId))
  }

  const current = (id: number) => folders?.find(f => f.id === id)
  const editingFolder = typeof editing === 'number' ? current(editing) : undefined
  const browsingFolder = browsing !== null ? current(browsing) : undefined
  const recoveryFolder = recoveryFor !== null ? current(recoveryFor.folderId) : undefined
  const deletingFolder = deleting !== null ? current(deleting) : undefined
  const deviceAlerts = openByDevice(incidents.data ?? [])
  const openCount = incidents.data?.filter(i => !i.resolvedAt).length ?? 0

  return (
    <>
      <div className="header">
        <h1>Folders</h1>
        <div className="header-actions">
          <span className={`live live-${live}`} title="Updates from your devices appear here as they happen.">
            ● {live === 'live' ? 'Live' : live === 'connecting' ? 'Connecting…' : 'Offline'}
          </span>
          {editing === null && <button onClick={() => setEditing('new')} disabled={backends.length === 0}>Add folder</button>}
        </div>
      </div>
      <p className="hint">What your devices sync or back up, and where it is stored.</p>
      {openCount > 0 && (
        <div className="notice danger">
          <strong>{openCount === 1 ? '1 open problem' : `${openCount} open problems`}</strong>: a device is overdue or failing, a check failed, storage is failing or a quota is full.{' '}
          <Link to="/alerts">See alerts</Link>
        </div>
      )}
      <ErrorMessage error={main.error || action.error} />
      {usage.data && folders !== null && folders.length > 0 && <UsageSummary usage={usage.data} onScan={() => void usage.reload()} />}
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
        <RecoveryKeyPanel key={recoveryFolder.id} folder={recoveryFolder} shown={recoveryFor.shown} onClose={() => setRecoveryFor(null)} />
      )}

      {deletingFolder && (
        <DeleteFolderPanel key={deletingFolder.id} folder={deletingFolder} onDeleted={() => deleted(deletingFolder)} onCancel={() => setDeleting(null)} />
      )}
      <PurgeList owner={user?.username} />

      {browsingFolder && (browsingFolder.mode === 'Backup'
        ? <SnapshotBrowser key={browsingFolder.id} folder={browsingFolder} refresh={syncReports} onClose={() => setBrowsing(null)} />
        : <PlainFileBrowser key={browsingFolder.id} folder={browsingFolder} refresh={syncReports} onClose={() => setBrowsing(null)} />)}

      {folders === null ? <Loading /> : folders.length === 0 ? (
        <Empty>No folders yet. Add one, then attach the devices that should sync it.</Empty>
      ) : (
        <div className="card-list section">
          {folders.map(f => {
            const browsable = f.mode === 'Backup' && f.encryption === 'Transport' && f.repositoryReady
            const hasFiles = f.mode !== 'Backup' && f.encryption === 'Transport'
            return (
              <div key={f.id} className="card folder">
                <div className="item-head">
                  <div className="item-main">
                    <div className="item-title">
                      <strong>{f.name}</strong>
                      <StatusPill tone="accent">{modeLabel(f.mode)}</StatusPill>
                      {f.kind !== 'Files' && <StatusPill>{kindLabel(f.kind)}</StatusPill>}
                      {f.mode === 'Backup' && (f.encryption === 'EndToEnd'
                        ? <StatusPill tone="success" title="Only your devices can read these backups">🔒 End-to-end</StatusPill>
                        : <StatusPill title="Encrypted in transit and at rest; the server can show and restore files">Standard encryption</StatusPill>)}
                    </div>
                    <div className="item-meta">
                      <span>{f.storageBackendName}</span>
                      <code>{f.rootPath}</code>
                      <span>every {formatMinutes(f.intervalMinutes)}</span>
                      {f.mode !== 'Backup' && f.changeDelaySeconds > 5 && (
                        <span title={`Syncs once no file changed for ${formatWait(f.changeDelaySeconds)}, at the latest ${formatWait(f.changeMaxDelaySeconds)} after the first change`}>
                          waits {formatWait(f.changeDelaySeconds)} after changes
                        </span>
                      )}
                      <FolderSize usage={f.usage} backup={f.mode === 'Backup'} />
                      <span>folder #{f.id}</span>
                      {f.addedFromDevice && <span title={`Created from the app on ${f.addedFromDevice}, ${formatDate(f.createdAt)}`}>added from {f.addedFromDevice}</span>}
                    </div>
                    {f.excludes.length > 0 && <span className="hint">Excludes: {f.excludes.join(', ')}</span>}
                    {f.mode === 'Backup' && f.repositoryReady && (
                      <div className="pills">
                        <MaintenancePill status={f.lastPrune} intervalDays={f.pruneIntervalDays}
                          done="Space freed" failed="Freeing space failed" never="Space not freed yet" off="Freeing space: off" />
                        <MaintenancePill status={f.lastCheck} intervalDays={f.checkIntervalDays}
                          done="Verified" failed="Verify failed" never="Not verified yet" off="Verifying: off" />
                      </div>
                    )}
                  </div>
                  <div className="row-actions">
                    {browsable && <button className="secondary small" onClick={() => setBrowsing(browsing === f.id ? null : f.id)}>Snapshots</button>}
                    {hasFiles && <button className="secondary small" onClick={() => setBrowsing(browsing === f.id ? null : f.id)}>Files</button>}
                    {browsable && recoveryFor?.folderId !== f.id && (
                      <button className="secondary small" onClick={() => setRecoveryFor({ folderId: f.id })}>Recovery key</button>
                    )}
                    <button className="secondary small" onClick={() => setEditing(f.id)}>Edit</button>
                    <button className="danger small" onClick={() => setDeleting(f.id)}>Delete</button>
                  </div>
                </div>

                {f.mode === 'Backup' && f.lastCheck && !f.lastCheck.ok && (
                  <div className="notice danger">
                    <strong>The last integrity check failed</strong> ({relativeTime(f.lastCheck.at)}{f.lastCheck.by ? `, by ${f.lastCheck.by}` : ''}).{' '}
                    {f.lastCheck.message} Some backups in this folder may not restore. For the full list, run on one of its devices
                    <pre className="command">async-cli check --folder {f.id} --read-data 100</pre>
                  </div>
                )}
                {f.mode === 'Backup' && f.lastPrune && !f.lastPrune.ok && (
                  <div className="notice">
                    Freeing space failed {relativeTime(f.lastPrune.at)}{f.lastPrune.by ? ` (by ${f.lastPrune.by})` : ''}: {f.lastPrune.message}{' '}
                    Nothing was lost; it is tried again within a day.
                  </div>
                )}
                {browsable && f.recoveryKeyCreatedAt === null && (
                  <div className="notice">
                    <strong>No recovery key yet.</strong> This folder's backups can only be read with a key kept in this server's
                    database. <button className="secondary small" onClick={() => setRecoveryFor({ folderId: f.id })}>Make a recovery key</button>{' '}
                    so they can be restored without the server too.
                  </div>
                )}
                {f.mode === 'Backup' && f.encryption === 'EndToEnd' && !f.repositoryReady && (
                  <div className="notice">
                    Not set up yet. On one of your devices, run
                    <pre className="command">async-cli init-encryption --folder {f.id}</pre>
                    It asks for a passphrase and prints a recovery key: keep both safe. Other devices then run{' '}
                    <code>async-cli unlock --folder {f.id}</code>.
                  </div>
                )}
                {f.mode === 'Backup' && f.encryption === 'EndToEnd' && f.repositoryReady && (
                  <p className="hint">
                    The server cannot read end-to-end encrypted backups. Restore them on a device:{' '}
                    <code>async-cli restore --folder {f.id} --target &lt;dir&gt;</code>
                  </p>
                )}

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
                  {deviceEdit?.folderId === f.id ? (
                    <FolderDeviceForm
                      key={`${deviceEdit.deviceId ?? deviceEdit.movingFrom ?? 'new'}-${generation}`}
                      folder={f}
                      devices={devices}
                      existing={f.devices.find(d => d.deviceId === deviceEdit.deviceId)}
                      movingFrom={f.devices.find(d => d.deviceId === deviceEdit.movingFrom)}
                      onSaved={() => { setDeviceEdit(null); void main.reload() }}
                      onCancel={() => setDeviceEdit(null)}
                      onReload={reload}
                    />
                  ) : (
                    <button className="secondary small" onClick={() => setDeviceEdit({ folderId: f.id })}>Add device</button>
                  )}
                </div>
              </div>
            )
          })}
        </div>
      )}
    </>
  )
}

/** One device of a folder: its settings as pills, what it syncs, its last sync, and Sync now / Edit / Remove. */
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
  const gone = !devices.some(x => x.id === d.deviceId)
  /** Sync now: what the server said (the device was told, woken, or could not be reached). */
  const [syncNote, setSyncNote] = useState<string | null>(null)
  const sync = useAction()

  const syncNow = async () => {
    setSyncNote(null)
    let text = ''
    if (await sync.run(async () => { text = await syncFolderDeviceNow(f.id, d.deviceId) }, { fallback: 'Could not reach the device.' })) setSyncNote(text)
  }

  return (
    <tr>
      <td className="title-cell">
        <span>{d.deviceName}{gone && <> <StatusPill tone="danger"
          title="This device was removed from your account and no longer syncs. If the app was reinstalled on it, use Reclaim… on the Devices page to bring it back with its backups; or move its settings to another device, or remove it here.">Removed device</StatusPill></>}
          {d.paused && <> <StatusPill tone="warning">Paused</StatusPill></>}
          {d.conditions.unmeteredOnly && <> <StatusPill title="Runs by itself only on Wi-Fi (unmetered networks)">Wi-Fi only</StatusPill></>}
          {d.conditions.chargingOnly && <> <StatusPill title="Runs by itself only while charging">Charging</StatusPill></>}
          {d.conditions.batteryNotLow && <> <StatusPill title="Does not run by itself on a low battery">Battery not low</StatusPill></>}
          {d.excludes.length > 0 && <> <StatusPill title={'Ignored on this device: ' + d.excludes.join('  ')}>Ignores {d.excludes.length}</StatusPill></>}
          {alert && <> <StatusPill tone={alertTone(alert.kind)} title={alert.detail}>⚠ {ALERT_KIND_LABELS[alert.kind]}</StatusPill></>}
        </span>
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
        <td data-label="Direction" className="nowrap"><StatusPill>{d.direction === 'Download' ? '⬇ Download' : '⬆ Upload'}</StatusPill></td>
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
          <span className="hint" title={formatDate(d.changesWaitingUntil)}>
            <StatusPill>Changes waiting</StatusPill> syncs {relativeTime(d.changesWaitingUntil)}
          </span>
        )}
        {syncNote && <span className="hint success-text">{syncNote}</span>}
        {sync.error && <span className="hint error-text">{sync.error}</span>}
      </td>
      <td className="actions-cell">
        <div className="row-actions">
          {gone
            ? <button className="secondary small" onClick={onMove}
                title={`Give another device ${d.deviceName}'s folder path, ignore list and settings; ${d.deviceName} leaves the folder`}>Move to…</button>
            : <>
                <button className="secondary small" onClick={() => void syncNow()} disabled={sync.busy || d.paused}
                  title={d.paused ? 'Paused on this device: resume it first' : `Ask ${d.deviceName} to sync this folder now (its run conditions do not apply)`}>
                  {sync.busy ? 'Asking…' : 'Sync now'}
                </button>
                <button className="secondary small" onClick={onEdit}>Edit</button>
              </>}
          <button className="danger small" onClick={onRemove}>Remove</button>
        </div>
      </td>
    </tr>
  )
}
