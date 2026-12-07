import { useState } from 'react'
import { useNavigate } from 'react-router-dom'
import {
  getDevices, getEnrollments, reclaimDevice, renameDevice, revokeDevice, revokeEnrollment, setDeviceMayAddFolders, testDevicePush,
  type Device,
} from '../api'
import AddDevicePanel from '../components/AddDevicePanel'
import DeviceFolderPicker from '../components/DeviceFolderPicker'
import { Empty, ErrorMessage, Loading } from '../components/ui/Feedback'
import { StatusPill } from '../components/ui/StatusPill'
import { useAction } from '../hooks/useAction'
import { useDialogs } from '../hooks/useDialogs'
import { useResource } from '../hooks/useResource'
import { BROWSE_HINTS, BROWSE_LABELS, canBrowse } from '../utils/devices'
import { formatDate, formatDay, PLATFORM_LABELS, relativeTime } from '../utils/format'

export default function Devices() {
  const dialogs = useDialogs()
  // A device coming online, going offline, joining or changing its browsing setting.
  const list = useResource(() => Promise.all([getDevices(), getEnrollments()]), ['device.status'], 'Could not load devices.')
  const [devices, enrollments] = list.data ?? [null, []]
  const [adding, setAdding] = useState(false)
  const [approveCode, setApproveCode] = useState('')
  const [notice, setNotice] = useState('')
  /** The device whose files are open (Browse…). */
  const [browsing, setBrowsing] = useState<string | null>(null)
  /** The reinstall whose Reclaim… panel is open. */
  const [reclaiming, setReclaiming] = useState<string | null>(null)
  const action = useAction(list.reload)
  const navigate = useNavigate()

  const rename = async (device: Device) => {
    const name = (await dialogs.prompt({
      title: `Rename ${device.name}`, label: 'Device name', initial: device.name, validate: v => v.trim() ? null : 'Enter a name.',
    }))?.trim()
    if (name && name !== device.name) await action.run(() => renameDevice(device.id, name))
  }

  const toggleAddFolders = (device: Device, allowed: boolean) => {
    // Shown at once; the list is reloaded either way (also by the device.status event).
    list.setData(l => l && [l[0].map(d => d.id === device.id ? { ...d, mayAddFolders: allowed } : d), l[1]])
    void action.run(() => setDeviceMayAddFolders(device.id, allowed)).then(ok => { if (!ok) void list.reload() })
  }

  const revoke = async (device: Device) => {
    if (await dialogs.confirm({
      title: `Remove ${device.name}?`, message: 'It stops syncing at once. To use it again, add it again.', confirmLabel: 'Remove', danger: true,
    })) await action.run(() => revokeDevice(device.id))
  }

  const testPush = async (device: Device) => {
    setNotice('')
    if (await action.run(() => testDevicePush(device.id), { fallback: 'The wake-up could not be sent.' }))
      setNotice(`Wake-up sent to "${device.name}": it syncs its folders now.`)
    else void list.reload()
  }

  const active = devices?.filter(d => !d.revokedAt) ?? []
  // A reinstall folded into the device it reclaimed is not a device of its own any more.
  const removed = devices?.filter(d => d.revokedAt && !d.replacedById) ?? []
  /** What a reinstall can reclaim: the other devices on the same system, in use or removed. */
  const earlierFor = (d: Device) => (devices ?? []).filter(x => x.id !== d.id && x.platform === d.platform && !x.replacedById)
  const reclaimDeviceOf = active.find(x => x.id === reclaiming)
  const browsingDevice = active.find(x => x.id === browsing)

  return (
    <>
      <div className="header">
        <h1>Devices</h1>
        {!adding && <button onClick={() => setAdding(true)}>Add device</button>}
      </div>

      <ErrorMessage error={list.error || action.error} />
      {notice && <p className="success-msg">{notice}</p>}

      {adding && devices && <AddDevicePanel devices={devices} onClose={() => { setAdding(false); void list.reload() }} />}

      {active.length > 0 && (
        <p className="hint">
          <strong>Adds folders:</strong> the device may create folders of yours and add itself to your folders from its app,
          on storage you may use. Nothing more: not other devices, storage settings or your account. On for phones and
          computers added with a one-time code or approved here; off for devices added with a reusable code (scripted agents).
        </p>
      )}

      {devices === null ? <Loading /> : active.length === 0 ? (
        <Empty>No devices yet. Use <strong>Add device</strong> to connect a phone, computer or server.</Empty>
      ) : (
        <div className="table-wrap">
          <table className="stack">
            <thead>
              <tr><th>Name</th><th>Platform</th><th>Version</th><th>Last seen</th><th>Wake-ups</th><th title="May add folders from its app">Adds folders</th><th></th></tr>
            </thead>
            <tbody>
              {active.map(d => (
                <tr key={d.id}>
                  <td className="title-cell"><span>{d.name}<span className="hint row-sub" title={formatDate(d.createdAt)}>added {formatDay(d.createdAt)}</span></span></td>
                  <td data-label="Platform"><StatusPill>{PLATFORM_LABELS[d.platform]}</StatusPill></td>
                  <td data-label="Version" className="muted nowrap"><span>{d.appVersion ?? '—'}</span></td>
                  <td data-label="Last seen" className="nowrap" title={d.lastSeenAt ? formatDate(d.lastSeenAt) : undefined}>
                    <span>
                      {d.lastSeenAt ? relativeTime(d.lastSeenAt) : 'Never'}
                      {/* Online now, and whether its folders can be browsed from here (the folder form's Browse…). */}
                      {d.browse !== 'Offline' && d.browse !== 'Revoked' && (
                        <span className="hint" title={BROWSE_HINTS[d.browse]}>
                          <StatusPill tone={d.browse === 'Available' ? 'success' : d.browse === 'Wakeable' ? 'neutral' : 'warning'}>{BROWSE_LABELS[d.browse]}</StatusPill>
                        </span>
                      )}
                    </span>
                  </td>
                  <td data-label="Wake-ups" className="wrap"><WakeUps device={d} onTest={() => void testPush(d)} /></td>
                  <td data-label="Adds folders" className="nowrap">
                    <label className="checkbox" title={d.mayAddFolders
                      ? `${d.name} may create folders of yours and add itself to your folders from its app.`
                      : `${d.name} cannot add folders; its app says to allow it here.`}>
                      <input type="checkbox" checked={d.mayAddFolders} aria-label={`${d.name} may add folders`}
                        onChange={e => toggleAddFolders(d, e.target.checked)} />
                      <span>{d.mayAddFolders ? 'Allowed' : 'Off'}</span>
                    </label>
                  </td>
                  <td className="actions-cell stacked">
                    <div className="row-actions">
                      <button className="secondary small" onClick={() => setBrowsing(b => b === d.id ? null : d.id)} disabled={!canBrowse(d.browse)}
                        title={canBrowse(d.browse) ? `Look through the files on ${d.name}` : BROWSE_HINTS[d.browse]} aria-expanded={browsing === d.id}>
                        Browse…
                      </button>
                      {earlierFor(d).length > 0 && (
                        <button className="secondary small" onClick={() => setReclaiming(r => r === d.id ? null : d.id)} aria-expanded={reclaiming === d.id}
                          title={`After reinstalling the app: make ${d.name} the device it was before, with its folders and backups`}>
                          Reclaim…
                        </button>
                      )}
                      <button className="secondary small" onClick={() => void rename(d)}>Rename</button>
                      <button className="danger small" onClick={() => void revoke(d)}>Remove</button>
                    </div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}

      {reclaimDeviceOf && (
        <ReclaimPanel key={reclaimDeviceOf.id} device={reclaimDeviceOf} choices={earlierFor(reclaimDeviceOf)} onCancel={() => setReclaiming(null)}
          onReclaimed={earlier => {
            setReclaiming(null)
            setNotice(`"${earlier.name}" was reclaimed. The app connects as it within a few seconds; its folders follow.`)
            void list.reload()
          }} />
      )}

      {browsingDevice && (
        <section className="card section">
          <DeviceFolderPicker key={browsingDevice.id} deviceId={browsingDevice.id} deviceName={browsingDevice.name}
            waking={browsingDevice.browse === 'Wakeable'} onClose={() => setBrowsing(null)} />
        </section>
      )}

      <section className="card section">
        <h2>Approve a server or CLI device</h2>
        <p className="hint">
          A device without a camera shows a short code when it starts. Enter it here, or open the link it printed.
        </p>
        <form className="inline-form" onSubmit={e => { e.preventDefault(); navigate(`/devices/approve?code=${encodeURIComponent(approveCode.trim())}`) }}>
          <input value={approveCode} onChange={e => setApproveCode(e.target.value)} placeholder="ABCD-EFGH" required />
          <button type="submit">Continue</button>
        </form>
      </section>

      {enrollments.length > 0 && (
        <section className="card section">
          <h2>Open add-device codes</h2>
          <ul className="plain-list">
            {enrollments.map(e => (
              <li key={e.id}>
                <span className="item-title">
                  <span>{e.label ?? (e.reusable ? 'Reusable code' : 'One-time code')}</span>
                  <StatusPill tone={e.reusable ? 'accent' : 'neutral'}>{e.reusable ? `reusable · used ${e.usedCount}×` : 'one-time'}</StatusPill>
                  <span className="hint">expires {relativeTime(e.expiresAt)}</span>
                </span>
                <button className="secondary small" onClick={() => void action.run(() => revokeEnrollment(e.id))}>Cancel</button>
              </li>
            ))}
          </ul>
        </section>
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

/** Where the server can wake the device (UnifiedPush, APNs), how the last wake-up went, and a test. */
function WakeUps({ device: d, onTest }: { device: Device; onTest: () => void }) {
  if (!d.push) return <span className="muted">{d.platform === 'Android' || d.platform === 'IOS' ? 'Own schedule' : '—'}</span>
  const push = d.push
  return (
    <span title={`${push.type === 'Apns' ? 'Apple push' : 'UnifiedPush'} through ${push.host}, registered ${formatDate(push.registeredAt)}` +
      (push.lastWakeAt ? `\nLast wake-up ${formatDate(push.lastWakeAt)}${push.lastWakeError ? `: ${push.lastWakeError}` : ''}` : '')}>
      <StatusPill tone={!push.enabled ? 'neutral' : push.lastWakeOk === false ? 'danger' : 'success'}>
        {push.lastWakeOk === false ? '⚠ ' : ''}{push.type === 'Apns' ? 'APNs' : 'UnifiedPush'}
      </StatusPill>
      <span className="hint">
        {push.enabled ? push.host
          : push.type === 'Apns' ? 'not sent by this server (APNs needs Push__Mode=Direct with an APNs key)'
          : 'off on this server (Push__Mode=None)'}
        {push.enabled && <> · <button type="button" className="link" onClick={onTest}>Send wake-up</button></>}
      </span>
    </span>
  )
}

/** A reinstall taking the place of the device it was before: which one, then a confirmation. */
function ReclaimPanel({ device: d, choices, onReclaimed, onCancel }: {
  device: Device; choices: Device[]; onReclaimed: (earlier: Device) => void; onCancel: () => void
}) {
  const dialogs = useDialogs()
  const action = useAction()
  // The same name first (a reinstall usually keeps it), else the one seen longest ago.
  const [earlierId, setEarlierId] = useState(() =>
    (choices.find(x => x.name === d.name) ?? [...choices].sort((a, b) => (a.lastSeenAt ?? '').localeCompare(b.lastSeenAt ?? ''))[0])?.id ?? '')
  const earlier = choices.find(x => x.id === earlierId)

  const reclaim = async (earlier: Device) => {
    if (!await dialogs.confirm({
      title: `Reclaim ${earlier.name}?`, confirmLabel: 'Reclaim',
      message: <p>"{d.name}" becomes "{earlier.name}" again: it takes over {earlier.name}'s folders, backups and settings, and "{d.name}" disappears
        from the list.{earlier.revokedAt ? '' : ` If ${earlier.name} is still installed somewhere else, that installation stops syncing.`}</p>,
    })) return
    if (await action.run(() => reclaimDevice(d.id, earlier.id), { fallback: 'The device could not be reclaimed.' })) onReclaimed(earlier)
  }

  return (
    <section className="card section">
      <div className="header">
        <h2>Reclaim a device with {d.name}</h2>
        <button type="button" className="secondary small" onClick={onCancel}>Cancel</button>
      </div>
      <p className="hint">
        Reinstalled the app, or added this computer or phone again? It then shows up as a new device. Reclaiming makes it
        the device it was before: the same folders with their paths and settings, its backups continue where they were, and
        this new entry goes away. Only devices on the same system ({PLATFORM_LABELS[d.platform]}) can be reclaimed.
      </p>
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
      <div className="actions">
        <button type="button" className="small" disabled={!earlier || action.busy} onClick={() => earlier && void reclaim(earlier)}>
          {action.busy ? 'Reclaiming…' : 'Reclaim'}
        </button>
      </div>
    </section>
  )
}
