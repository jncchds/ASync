import { useCallback, useEffect, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import {
  BROWSE_HINTS, BROWSE_LABELS, errorMessage, getDevices, getEnrollments, reclaimDevice, renameDevice, revokeDevice, revokeEnrollment, setDeviceMayAddFolders, testDevicePush,
  type Device, type Enrollment,
} from '../api'
import { useSyncEvents, type SyncEvent } from '../hooks/useSyncEvents'
import AddDevicePanel from '../components/AddDevicePanel'
import DeviceFolderPicker from '../components/DeviceFolderPicker'
import { formatDate, PLATFORM_LABELS, relativeTime } from '../utils/format'

export default function Devices() {
  const [devices, setDevices] = useState<Device[] | null>(null)
  const [enrollments, setEnrollments] = useState<Enrollment[]>([])
  const [adding, setAdding] = useState(false)
  const [approveCode, setApproveCode] = useState('')
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')
  /** The device whose files are open (Browse…). */
  const [browsing, setBrowsing] = useState<string | null>(null)
  /** The reinstall whose Reclaim… panel is open, and the earlier device chosen there. */
  const [reclaiming, setReclaiming] = useState<{ id: string; earlier: string } | null>(null)
  const [reclaimBusy, setReclaimBusy] = useState(false)
  const navigate = useNavigate()

  const load = useCallback(() => Promise.all([getDevices(), getEnrollments()])
    .then(([d, e]) => {
      setDevices(d)
      setEnrollments(e)
    })
    .catch(err => setError(errorMessage(err, 'Could not load devices.'))), [])

  useEffect(() => { load() }, [load])

  // A device coming online, going offline or changing its browsing setting.
  useSyncEvents(useCallback((e: SyncEvent) => {
    if (e.name === 'device.status' || e.name === 'reconnected') void load()
  }, [load]))

  const rename = async (device: Device) => {
    const name = prompt('Device name', device.name)?.trim()
    if (!name || name === device.name) return
    try { await renameDevice(device.id, name); await load() } catch (err) { setError(errorMessage(err)) }
  }

  const toggleAddFolders = async (device: Device, allowed: boolean) => {
    setError('')
    // Shown at once; the list is reloaded either way (also by the device.status event).
    setDevices(list => list?.map(d => d.id === device.id ? { ...d, mayAddFolders: allowed } : d) ?? null)
    try { await setDeviceMayAddFolders(device.id, allowed) } catch (err) { setError(errorMessage(err)) }
    await load()
  }

  const revoke = async (device: Device) => {
    if (!confirm(`Remove "${device.name}"? It stops syncing at once. To use it again, add it again.`)) return
    try { await revokeDevice(device.id); await load() } catch (err) { setError(errorMessage(err)) }
  }

  const testPush = async (device: Device) => {
    setError('')
    setNotice('')
    try {
      await testDevicePush(device.id)
      setNotice(`Wake-up sent to "${device.name}": it syncs its folders now.`)
      await load()
    } catch (err) { setError(errorMessage(err, 'The wake-up could not be sent.')); await load() }
  }

  const cancelCode = async (e: Enrollment) => {
    try { await revokeEnrollment(e.id); await load() } catch (err) { setError(errorMessage(err)) }
  }

  const active = devices?.filter(d => !d.revokedAt) ?? []
  // A reinstall folded into the device it reclaimed is not a device of its own any more.
  const removed = devices?.filter(d => d.revokedAt && !d.replacedById) ?? []
  /** What a reinstall can reclaim: the other devices on the same system, in use or removed. */
  const earlierFor = (d: Device) => (devices ?? []).filter(x => x.id !== d.id && x.platform === d.platform && !x.replacedById)

  const openReclaim = (d: Device) => {
    if (reclaiming?.id === d.id) { setReclaiming(null); return }
    const choices = earlierFor(d)
    // The same name first (a reinstall usually keeps it), else the one seen longest ago.
    const pick = choices.find(x => x.name === d.name) ?? [...choices].sort((a, b) => (a.lastSeenAt ?? '').localeCompare(b.lastSeenAt ?? ''))[0]
    setReclaiming({ id: d.id, earlier: pick?.id ?? '' })
  }

  const reclaim = async (d: Device, earlier: Device) => {
    if (!confirm(`"${d.name}" becomes "${earlier.name}" again: it takes over ${earlier.name}'s folders, backups and settings, and ` +
      `"${d.name}" disappears from the list.${earlier.revokedAt ? '' : ` If ${earlier.name} is still installed somewhere else, that installation stops syncing.`}`)) return
    setReclaimBusy(true)
    setError('')
    setNotice('')
    try {
      await reclaimDevice(d.id, earlier.id)
      setReclaiming(null)
      setNotice(`"${earlier.name}" was reclaimed. The app connects as it within a few seconds; its folders follow.`)
      await load()
    } catch (err) { setError(errorMessage(err, 'The device could not be reclaimed.')) }
    finally { setReclaimBusy(false) }
  }

  return (
    <>
      <div className="header">
        <h1>Devices</h1>
        {!adding && <button onClick={() => setAdding(true)}>Add device</button>}
      </div>

      {error && <p className="error-msg">{error}</p>}
      {notice && <p className="success-msg">{notice}</p>}

      {adding && (
        <AddDevicePanel
          knownDeviceIds={devices?.map(d => d.id) ?? []}
          onDeviceAdded={load}
          onClose={() => { setAdding(false); load() }}
        />
      )}

      {active.length > 0 && (
        <p className="hint">
          <strong>Adds folders:</strong> the device may create folders of yours and add itself to your folders from its app,
          on storage you may use. Nothing more: not other devices, storage settings or your account. On for phones and
          computers added with a one-time code or approved here; off for devices added with a reusable code (scripted agents).
        </p>
      )}

      {devices === null ? <div className="loading">Loading…</div> : active.length === 0 ? (
        <p className="empty">No devices yet. Use <strong>Add device</strong> to connect a phone, computer or server.</p>
      ) : (
        <div className="table-wrap">
          <table className="stack">
            <thead>
              <tr><th>Name</th><th>Platform</th><th>Version</th><th>Last seen</th><th>Wake-ups</th><th title="May add folders from its app">Adds folders</th><th></th></tr>
            </thead>
            <tbody>
              {active.map(d => (
                <tr key={d.id}>
                  <td className="title-cell"><span>{d.name}<span className="muted small-text" style={{ display: 'block', fontWeight: 400 }} title={formatDate(d.createdAt)}>added {new Date(d.createdAt).toLocaleDateString()}</span></span></td>
                  <td data-label="Platform"><span className="pill">{PLATFORM_LABELS[d.platform]}</span></td>
                  <td data-label="Version" className="muted nowrap"><span>{d.appVersion ?? '—'}</span></td>
                  <td data-label="Last seen" className="nowrap" title={d.lastSeenAt ? formatDate(d.lastSeenAt) : undefined}>
                    <span>
                      {d.lastSeenAt ? relativeTime(d.lastSeenAt) : 'Never'}
                      {/* Online now, and whether its folders can be browsed from here (the folder form's Browse…). */}
                      {d.browse && d.browse !== 'Offline' && d.browse !== 'Revoked' && (
                        <span className="status-msg" title={BROWSE_HINTS[d.browse]}>
                          <span className={`pill${d.browse === 'Available' ? ' pill-success' : d.browse === 'Wakeable' ? '' : ' pill-warning'}`}>{BROWSE_LABELS[d.browse]}</span>
                        </span>
                      )}
                    </span>
                  </td>
                  <td data-label="Wake-ups" className="wrap">
                    {d.push ? (
                      <span title={`${d.push.type === 'Apns' ? 'Apple push' : 'UnifiedPush'} through ${d.push.host}, registered ${formatDate(d.push.registeredAt)}` +
                        (d.push.lastWakeAt ? `\nLast wake-up ${formatDate(d.push.lastWakeAt)}${d.push.lastWakeError ? `: ${d.push.lastWakeError}` : ''}` : '')}>
                        <span className={`pill ${!d.push.enabled ? '' : d.push.lastWakeOk === false ? 'pill-danger' : 'pill-success'}`}>
                          {d.push.lastWakeOk === false ? '⚠ ' : ''}{d.push.type === 'Apns' ? 'APNs' : 'UnifiedPush'}
                        </span>
                        <span className="status-msg">
                          {d.push.enabled ? d.push.host
                            : d.push.type === 'Apns' ? 'not sent by this server (APNs needs Push__Mode=Direct with an APNs key)'
                            : 'off on this server (Push__Mode=None)'}
                          {d.push.enabled && <> · <button type="button" className="link" onClick={() => testPush(d)}>Send wake-up</button></>}
                        </span>
                      </span>
                    ) : <span className="muted">{d.platform === 'Android' || d.platform === 'IOS' ? 'Own schedule' : '—'}</span>}
                  </td>
                  <td data-label="Adds folders" className="nowrap">
                    <label className="checkbox" title={d.mayAddFolders
                      ? `${d.name} may create folders of yours and add itself to your folders from its app.`
                      : `${d.name} cannot add folders; its app says to allow it here.`}>
                      <input type="checkbox" checked={!!d.mayAddFolders} aria-label={`${d.name} may add folders`}
                        onChange={e => toggleAddFolders(d, e.target.checked)} />
                      <span>{d.mayAddFolders ? 'Allowed' : 'Off'}</span>
                    </label>
                  </td>
                  <td className="actions-cell stacked">
                    <div className="row-actions">
                      {(() => {
                        // Older servers send no availability: let the device's answer say why it cannot be browsed.
                        const can = !d.browse || d.browse === 'Available' || d.browse === 'Wakeable'
                        return (
                          <button className="secondary small" onClick={() => setBrowsing(b => b === d.id ? null : d.id)} disabled={!can}
                            title={can ? `Look through the files on ${d.name}` : BROWSE_HINTS[d.browse!]} aria-expanded={browsing === d.id}>
                            Browse…
                          </button>
                        )
                      })()}
                      {earlierFor(d).length > 0 && (
                        <button className="secondary small" onClick={() => openReclaim(d)} aria-expanded={reclaiming?.id === d.id}
                          title={`After reinstalling the app: make ${d.name} the device it was before, with its folders and backups`}>
                          Reclaim…
                        </button>
                      )}
                      <button className="secondary small" onClick={() => rename(d)}>Rename</button>
                      <button className="danger small" onClick={() => revoke(d)}>Remove</button>
                    </div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}

      {(() => {
        const d = active.find(x => x.id === reclaiming?.id)
        if (!d || !reclaiming) return null
        const choices = earlierFor(d)
        const earlier = choices.find(x => x.id === reclaiming.earlier)
        return (
          <section className="card section">
            <div className="header">
              <h2>Reclaim a device with {d.name}</h2>
              <button type="button" className="secondary small" onClick={() => setReclaiming(null)}>Cancel</button>
            </div>
            <p className="hint">
              Reinstalled the app, or added this computer or phone again? It then shows up as a new device. Reclaiming makes it
              the device it was before: the same folders with their paths and settings, its backups continue where they were, and
              this new entry goes away. Only devices on the same system ({PLATFORM_LABELS[d.platform]}) can be reclaimed.
            </p>
            <label>
              {d.name} is a reinstall of
              <select value={reclaiming.earlier} onChange={e => setReclaiming({ id: d.id, earlier: e.target.value })}>
                {choices.map(x => (
                  <option key={x.id} value={x.id}>
                    {x.name} · {x.revokedAt ? `removed ${new Date(x.revokedAt).toLocaleDateString()}`
                      : x.lastSeenAt ? `last seen ${relativeTime(x.lastSeenAt)}` : 'never seen'} · added {new Date(x.createdAt).toLocaleDateString()}
                  </option>
                ))}
              </select>
            </label>
            <div className="actions">
              <button type="button" className="small" disabled={!earlier || reclaimBusy} onClick={() => earlier && reclaim(d, earlier)}>
                {reclaimBusy ? 'Reclaiming…' : 'Reclaim'}
              </button>
            </div>
          </section>
        )
      })()}

      {(() => {
        const d = active.find(x => x.id === browsing)
        return d && (
          <section className="card section">
            <DeviceFolderPicker key={d.id} deviceId={d.id} deviceName={d.name} waking={d.browse === 'Wakeable'} onClose={() => setBrowsing(null)} />
          </section>
        )
      })()}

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
                  <span className={`pill${e.reusable ? ' pill-accent' : ''}`}>{e.reusable ? `reusable · used ${e.usedCount}×` : 'one-time'}</span>
                  <span className="muted small-text">expires {relativeTime(e.expiresAt)}</span>
                </span>
                <button className="secondary small" onClick={() => cancelCode(e)}>Cancel</button>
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
