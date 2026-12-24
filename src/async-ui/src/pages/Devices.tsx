import { useState } from 'react'
import { Link } from 'react-router-dom'
import {
  getDevices, getEnrollments, reclaimDevice, renameDevice, revokeDevice, setDeviceMayAddFolders, testDevicePush, type Device,
} from '../api'
import AddDeviceDialog from '../components/AddDeviceDialog'
import DeviceLogDialog from '../components/DeviceLogDialog'
import { Dialog } from '../components/ui/Dialog'
import { Empty, ErrorMessage, Loading } from '../components/ui/Feedback'
import { InfoTip } from '../components/ui/InfoTip'
import { MoreMenu } from '../components/ui/MoreMenu'
import { StatusPill } from '../components/ui/StatusPill'
import { useAction } from '../hooks/useAction'
import { useDialogs } from '../hooks/useDialogs'
import { useResource } from '../hooks/useResource'
import { BROWSE_HINTS, networkText, powerText } from '../utils/devices'
import { formatDate, formatDay, PLATFORM_LABELS, relativeTime } from '../utils/format'

/** Online (its app or agent is connected) or asleep (it can be woken); nothing when offline. */
function PresencePill({ d }: { d: Device }) {
  if (d.browse === 'Offline' || d.browse === 'Revoked') return null
  return d.browse === 'Wakeable'
    ? <StatusPill title={BROWSE_HINTS.Wakeable}>Asleep</StatusPill>
    : <StatusPill tone="success" title={BROWSE_HINTS[d.browse]}>Online</StatusPill>
}

/** Network and battery as the device last reported them (with a sync or a wake-up: phones report nothing in between). */
function ConditionsCell({ d }: { d: Device }) {
  const s = d.status
  if (!s) return <span className="hint" title="Reported with each sync by app versions from 1.3 on">—</span>
  const network = networkText(s)
  const power = powerText(s)
  return (
    <span title={s.reportedAt ? `As of ${formatDate(s.reportedAt)}, its last sync or wake-up` : undefined}>
      {[network, power].filter(Boolean).join(' · ') || '—'}
      {s.reportedAt && <span className="hint row-sub">{relativeTime(s.reportedAt)}</span>}
    </span>
  )
}

export default function Devices() {
  const dialogs = useDialogs()
  // A device coming online, going offline, joining or changing its settings.
  const list = useResource(() => Promise.all([getDevices(), getEnrollments()]), ['device.status'], 'Could not load devices.')
  const [devices, enrollments] = list.data ?? [null, []]
  const [adding, setAdding] = useState(false)
  const [notice, setNotice] = useState('')
  /** The device whose Details… or Reclaim… dialog is open. */
  const [details, setDetails] = useState<string | null>(null)
  const [reclaiming, setReclaiming] = useState<string | null>(null)
  /** The device whose Log… is open. */
  const [logging, setLogging] = useState<string | null>(null)
  const action = useAction(list.reload)

  const rename = async (device: Device) => {
    const name = (await dialogs.prompt({
      title: `Rename ${device.name}`, label: 'Device name', initial: device.name, validate: v => v.trim() ? null : 'Enter a name.',
    }))?.trim()
    if (name && name !== device.name) await action.run(() => renameDevice(device.id, name))
  }

  const revoke = async (device: Device) => {
    if (await dialogs.confirm({
      title: `Remove ${device.name}?`, message: 'It stops syncing at once. To use it again, add it again.', confirmLabel: 'Remove', danger: true,
    })) await action.run(() => revokeDevice(device.id))
  }

  const wake = async (device: Device) => {
    setNotice('')
    if (await action.run(() => testDevicePush(device.id), { fallback: 'The wake-up could not be sent.' }))
      setNotice(`Wake-up sent to "${device.name}": it syncs its folders now.`)
  }

  const active = devices?.filter(d => !d.revokedAt) ?? []
  // A reinstall folded into the device it reclaimed is not a device of its own any more.
  const removed = devices?.filter(d => d.revokedAt && !d.replacedById) ?? []
  /** What a reinstall can reclaim: the other devices on the same system, in use or removed. */
  const earlierFor = (d: Device) => (devices ?? []).filter(x => x.id !== d.id && x.platform === d.platform && !x.replacedById)
  const detailsOf = active.find(x => x.id === details)
  const reclaimOf = active.find(x => x.id === reclaiming)
  const logOf = active.find(x => x.id === logging)

  return (
    <>
      <div className="header">
        <h1>Devices</h1>
        <button onClick={() => setAdding(true)} disabled={!devices}>Add device</button>
      </div>

      <ErrorMessage error={list.error || action.error} />
      {notice && <p className="success-msg">{notice}</p>}

      {adding && devices && (
        <AddDeviceDialog devices={devices} enrollments={enrollments} onChanged={() => void list.reload()} onClose={() => { setAdding(false); void list.reload() }} />
      )}
      {detailsOf && <DetailsDialog key={detailsOf.id} device={detailsOf} onClose={() => setDetails(null)}
        onChanged={allowed => list.setData(l => l && [l[0].map(d => d.id === detailsOf.id ? { ...d, mayAddFolders: allowed } : d), l[1]])} />}
      {logOf && <DeviceLogDialog key={logOf.id} device={logOf} onClose={() => setLogging(null)} />}
      {reclaimOf && (
        <ReclaimDialog key={reclaimOf.id} device={reclaimOf} choices={earlierFor(reclaimOf)} onCancel={() => setReclaiming(null)}
          onReclaimed={earlier => {
            setReclaiming(null)
            setNotice(`"${earlier.name}" was reclaimed. The app connects as it within a few seconds; its folders follow.`)
            void list.reload()
          }} />
      )}

      {devices === null ? <Loading /> : active.length === 0 ? (
        <Empty>No devices yet. Use <strong>Add device</strong> to connect a phone, computer or server.</Empty>
      ) : (
        <div className="table-wrap">
          <table className="stack">
            <thead><tr><th>Name</th><th>Platform</th><th>Last seen</th><th>Network and battery</th><th></th></tr></thead>
            <tbody>
              {active.map(d => (
                <tr key={d.id}>
                  <td className="title-cell"><span>{d.name}{d.requiredVersion && <> <StatusPill tone="danger" title={"Its app (" + (d.appVersion ?? "?") + ") is too old for this server, which needs " + d.requiredVersion + " or newer. It does not sync until it is updated."}>Update needed</StatusPill></>}<span className="hint row-sub" title={formatDate(d.createdAt)}>added {formatDay(d.createdAt)}</span></span></td>
                  <td data-label="Platform"><StatusPill>{PLATFORM_LABELS[d.platform]}</StatusPill></td>
                  <td data-label="Last seen" className="nowrap" title={d.lastSeenAt ? formatDate(d.lastSeenAt) : undefined}>
                    <span>{d.lastSeenAt ? relativeTime(d.lastSeenAt) : 'Never'} <PresencePill d={d} /></span>
                  </td>
                  <td data-label="Network and battery"><ConditionsCell d={d} /></td>
                  <td className="actions-cell">
                    <div className="row-actions">
                      <button className="secondary small" onClick={() => void rename(d)}>Rename</button>
                      <MoreMenu items={[
                        { label: 'Details…', onClick: () => setDetails(d.id) },
                        { label: 'Log…', onClick: () => setLogging(d.id), title: `What ASync wrote into its log on ${d.name}` },
                        d.push?.enabled && { label: 'Send wake-up', onClick: () => void wake(d), title: `Wakes ${d.name} through ${d.push.host}; it syncs its folders` },
                        earlierFor(d).length > 0 && { label: 'Reclaim…', onClick: () => setReclaiming(d.id),
                          title: `After reinstalling the app: make ${d.name} the device it was before, with its folders and backups` },
                        { label: 'Remove…', danger: true, onClick: () => void revoke(d) },
                      ]} />
                    </div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}

      {removed.length > 0 && (
        <details className="section">
          <summary className="muted">Removed devices ({removed.length})</summary>
          <ul className="plain-list">
            {removed.map(d => (
              <li key={d.id} className="muted">{d.name} · {PLATFORM_LABELS[d.platform]} · removed {formatDate(d.revokedAt!)}</li>
            ))}
          </ul>
        </details>
      )}
    </>
  )
}

/** What the table leaves out: the app version, how the server wakes it, and whether it may add folders. */
function DetailsDialog({ device: d, onChanged, onClose }: { device: Device; onChanged: (mayAddFolders: boolean) => void; onClose: () => void }) {
  const action = useAction()
  const push = d.push

  const toggle = async (allowed: boolean) => {
    onChanged(allowed) // shown at once; the page reloads on device.status either way
    if (!await action.run(() => setDeviceMayAddFolders(d.id, allowed))) onChanged(!allowed)
  }

  return (
    <Dialog title={d.name} onClose={onClose}>
      <dl>
        <dt>Platform</dt><dd>{PLATFORM_LABELS[d.platform]}</dd>
        <dt>App version</dt><dd>{d.appVersion ?? '—'}{d.requiredVersion && <span className="hint error-text">Too old for this server: it needs {d.requiredVersion} or newer. The device does not sync until it is updated.</span>}</dd>
        <dt>Added</dt><dd title={formatDate(d.createdAt)}>{formatDay(d.createdAt)}</dd>
        <dt>Network</dt><dd>{(d.status && networkText(d.status)) ?? '—'}</dd>
        <dt>Battery</dt><dd>{(d.status && powerText(d.status)) ?? '—'}</dd>
        {d.status?.reportedAt && <><dt>Reported</dt><dd title={formatDate(d.status.reportedAt)}>{relativeTime(d.status.reportedAt)}, with its last sync or wake-up</dd></>}
        <dt>Sync attempts</dt>
        <dd>
          <Link to={`/log?source=device:${d.id}`}>In your log</Link>
          <InfoTip>
            Every sync, also those that did not start (waiting for Wi-Fi or the charger, another device busy) and every wake-up,
            with what started it and the network and battery then.
          </InfoTip>
        </dd>
        <dt>Wake-ups</dt>
        <dd>
          {!push ? (d.platform === 'Android' || d.platform === 'IOS' ? 'None: it syncs on its own schedule' : '—') : (
            <>
              {push.type === 'Apns' ? 'Apple push' : 'UnifiedPush'}
              {push.enabled ? <> through {push.host}</>
                : push.type === 'Apns' ? ', not sent by this server (APNs needs Push__Mode=Direct with an APNs key)'
                : ', off on this server (Push__Mode=None)'}
              {push.lastWakeAt && (
                <span className={`hint${push.lastWakeOk === false ? ' error-text' : ''}`} title={formatDate(push.lastWakeAt)}>
                  Last wake-up {relativeTime(push.lastWakeAt)}{push.lastWakeError ? `: ${push.lastWakeError}` : ''}
                </span>
              )}
            </>
          )}
        </dd>
      </dl>
      <label className="checkbox">
        <input type="checkbox" checked={d.mayAddFolders} disabled={action.busy} onChange={e => void toggle(e.target.checked)} />
        May add folders from its app
        <InfoTip>
          It may create folders of yours and add itself to them, on storage you may use. Nothing more: not other devices, storage
          settings or your account. Off for devices added with a reusable code.
        </InfoTip>
      </label>
      <ErrorMessage error={action.error} />
    </Dialog>
  )
}

/** A reinstall taking the place of the device it was before: which one, then Reclaim. */
function ReclaimDialog({ device: d, choices, onReclaimed, onCancel }: {
  device: Device; choices: Device[]; onReclaimed: (earlier: Device) => void; onCancel: () => void
}) {
  const action = useAction()
  // The same name first (a reinstall usually keeps it), else the one seen longest ago.
  const [earlierId, setEarlierId] = useState(() =>
    (choices.find(x => x.name === d.name) ?? [...choices].sort((a, b) => (a.lastSeenAt ?? '').localeCompare(b.lastSeenAt ?? ''))[0])?.id ?? '')
  const earlier = choices.find(x => x.id === earlierId)

  const reclaim = () => {
    if (earlier) void action.run(() => reclaimDevice(d.id, earlier.id), { fallback: 'The device could not be reclaimed.' })
      .then(ok => { if (ok) onReclaimed(earlier) })
  }

  return (
    <Dialog title={`Reclaim a device with ${d.name}`} onSubmit={reclaim} onClose={onCancel}
      actions={<button type="submit" disabled={!earlier || action.busy}>{action.busy ? 'Reclaiming…' : 'Reclaim'}</button>}>
      <div className="dialog-message">
        After a reinstall, {d.name} shows up as a new device. Reclaiming makes it the device it was before: the same folders,
        paths and settings, and its backups continue. This new entry goes away.
        {earlier && !earlier.revokedAt && ` If ${earlier.name} is still installed somewhere else, that installation stops syncing.`}
      </div>
      <label>
        {d.name} is a reinstall of
        <select value={earlierId} onChange={e => setEarlierId(e.target.value)}>
          {choices.map(x => (
            <option key={x.id} value={x.id}>
              {x.name} · {x.revokedAt ? `removed ${formatDay(x.revokedAt)}`
                : x.lastSeenAt ? `last seen ${relativeTime(x.lastSeenAt)}` : 'never seen'} · added {formatDay(x.createdAt)}
            </option>
          ))}
        </select>
      </label>
      <ErrorMessage error={action.error} />
    </Dialog>
  )
}
