import { lazy, Suspense, useEffect, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { createEnrollment, revokeEnrollment, type Device, type Enrollment, type EnrollmentCreated } from '../api'
import { useAction } from '../hooks/useAction'
import { relativeTime } from '../utils/format'
import { Dialog } from './ui/Dialog'
import { ErrorMessage } from './ui/Feedback'
import { StatusPill } from './ui/StatusPill'

// Loaded with the dialog, not with the app.
const QRCodeSVG = lazy(() => import('qrcode.react').then(m => ({ default: m.QRCodeSVG })))

const VALIDITY_OPTIONS = [
  { minutes: 10, label: '10 minutes' },
  { minutes: 60, label: '1 hour' },
  { minutes: 60 * 24, label: '1 day' },
  { minutes: 60 * 24 * 7, label: '7 days' },
  { minutes: 60 * 24 * 30, label: '30 days' },
]

interface Props {
  /** The account's devices, kept current by the page (a new device's connection sends `device.status`). */
  devices: Device[]
  /** The add-device codes still open. */
  enrollments: Enrollment[]
  /** After cancelling a code. */
  onChanged: () => void
  onClose: () => void
}

/**
 * The one way to add a device: make a code (a QR code for the app, plus the CLI command), or continue with the code a
 * server or CLI agent shows (the approval page), and the open codes. Devices that join while it is open are listed.
 */
export default function AddDeviceDialog({ devices, enrollments, onChanged, onClose }: Props) {
  const [reusable, setReusable] = useState(false)
  const [validMinutes, setValidMinutes] = useState(10)
  const [label, setLabel] = useState('')
  const [approveCode, setApproveCode] = useState('')
  const [created, setCreated] = useState<EnrollmentCreated | null>(null)
  const [now, setNow] = useState(() => Date.now())
  const [known] = useState(() => new Set(devices.map(d => d.id)))
  const [copied, setCopied] = useState(false)
  const action = useAction(onChanged)
  const navigate = useNavigate()
  const joined = devices.filter(d => !known.has(d.id)).map(d => d.name)

  const create = () => action.run(async () => setCreated(await createEnrollment({ reusable, validMinutes, label: label.trim() || undefined })),
    { fallback: 'Could not create a code.' })

  const copyLink = async (link: string) => {
    try {
      await navigator.clipboard.writeText(link)
      setCopied(true)
    } catch {
      action.setError('Copying is not allowed here: right-click the button that opens the app and copy its link.')
    }
  }

  // The expiry countdown.
  useEffect(() => {
    if (!created) return
    const timer = setInterval(() => setNow(Date.now()), 5000)
    return () => clearInterval(timer)
  }, [created])

  // Enter in the code field continues with that code; the dialog has no other submit.
  const approve = () => { if (approveCode.trim()) navigate(`/devices/approve?code=${encodeURIComponent(approveCode.trim())}`) }

  const expired = created ? Date.parse(created.expiresAt) <= now : false
  // The server's configured public address (what the QR code holds), which may differ from this page's origin.
  const server = (created && new URL(created.pairUri).searchParams.get('s')) || window.location.origin

  if (created)
    return (
      <Dialog title="Add device" wide onSubmit={onClose} onClose={onClose} cancelLabel={null} actions={<button type="submit">Done</button>}>
        <div className="pairing">
          <div className="qr">
            <Suspense fallback={<div className="qr-placeholder" />}>
              <QRCodeSVG value={created.pairUri} size={200} marginSize={2} bgColor="transparent" fgColor="currentColor" />
            </Suspense>
          </div>
          <div className="pairing-details">
            <p className="hint">Scan with the ASync app, or enter the server address and code:</p>
            <dl>
              <dt>Server</dt><dd><code>{server}</code></dd>
              <dt>Code</dt><dd><code className="big-code">{created.code}</code></dd>
            </dl>
            <p className="hint">Is the app on this device? Open it with the code filled in, or send the link to the other one:</p>
            <div className="actions link-actions">
              <a className="button secondary" href={created.pairUri}>Open in the ASync app</a>
              <button type="button" className="secondary" onClick={() => void copyLink(created.pairUri)}>{copied ? 'Copied' : 'Copy link'}</button>
            </div>
            <ErrorMessage error={action.error} />
            <p className="hint">On a server or in Docker:</p>
            <pre className="command">async-cli enroll --server {server} --code {created.code}</pre>
            {expired ? <ErrorMessage error="This code has expired. Close and make a new one." /> : (
              <p className="hint">
                <StatusPill tone="accent">{created.reusable ? 'Reusable' : 'Works once'}</StatusPill> expires {relativeTime(created.expiresAt, now)}
              </p>
            )}
            {joined.length > 0 && <p className="success-msg">Added: {joined.join(', ')}</p>}
          </div>
        </div>
      </Dialog>
    )

  return (
    <Dialog title="Add device" wide onSubmit={approve} onClose={onClose}>
      <h3>A phone or computer with the ASync app</h3>
      <p className="hint">Make a code, then scan it with the app on the new device or type it in.</p>
      <div><button type="button" onClick={() => void create()} disabled={action.busy}>Make code</button></div>
      <details className="advanced section" open={reusable || undefined}>
        <summary>Advanced: a reusable code for scripted installs</summary>
        <label className="checkbox">
          <input type="checkbox" checked={reusable} onChange={e => setReusable(e.target.checked)} />
          Several devices may use the code (CLI agents)
        </label>
        {reusable && (
          <div className="form-row">
            <label>
              Valid for
              <select value={validMinutes} onChange={e => setValidMinutes(Number(e.target.value))}>
                {VALIDITY_OPTIONS.map(o => <option key={o.minutes} value={o.minutes}>{o.label}</option>)}
              </select>
            </label>
            <label>
              Label (optional)
              <input value={label} onChange={e => setLabel(e.target.value)} placeholder="Home servers" maxLength={100} />
            </label>
          </div>
        )}
      </details>

      <div className="divider-line" />
      <h3>A server or CLI agent showing a code</h3>
      <div className="inline-form">
        <input value={approveCode} onChange={e => setApproveCode(e.target.value)} placeholder="ABCD-EFGH" aria-label="The device's code" />
        <button type="submit" className="secondary" disabled={!approveCode.trim()}>Continue</button>
      </div>

      {enrollments.length > 0 && (
        <>
          <div className="divider-line" />
          <h3>Open codes</h3>
          <ul className="plain-list">
            {enrollments.map(e => (
              <li key={e.id}>
                <span className="item-title">
                  <span>{e.label ?? (e.reusable ? 'Reusable code' : 'One-time code')}</span>
                  <StatusPill tone={e.reusable ? 'accent' : 'neutral'}>{e.reusable ? `reusable · used ${e.usedCount}×` : 'one-time'}</StatusPill>
                  <span className="hint">expires {relativeTime(e.expiresAt)}</span>
                </span>
                <button type="button" className="secondary small" onClick={() => void action.run(() => revokeEnrollment(e.id))}>Cancel code</button>
              </li>
            ))}
          </ul>
        </>
      )}
      <ErrorMessage error={action.error} />
    </Dialog>
  )
}
