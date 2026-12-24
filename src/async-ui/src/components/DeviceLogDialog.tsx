import { useState } from 'react'
import { fetchDeviceLog, type Device, type DeviceLog, type DeviceLogLevel } from '../api'
import { useAction } from '../hooks/useAction'
import { wakingText } from '../utils/devices'
import { Dialog } from './ui/Dialog'
import { ErrorMessage } from './ui/Feedback'

const LEVELS: { level: DeviceLogLevel; label: string }[] = [
  { level: 'Error', label: 'Errors' },
  { level: 'Warning', label: 'Warnings' },
  { level: 'Information', label: 'Regular lines' },
]

function save(device: Device, text: string) {
  const url = URL.createObjectURL(new Blob([text], { type: 'text/plain;charset=utf-8' }))
  const a = document.createElement('a')
  a.href = url
  a.download = `ASync log ${device.name.replace(/[\\/:*?"<>|]/g, '_')} ${new Date().toISOString().slice(0, 10)}.txt`
  a.click()
  setTimeout(() => URL.revokeObjectURL(url), 10_000)
}

/** The newest lines are at the end: show those first. */
const toEnd = (e: HTMLPreElement | null) => { if (e) e.scrollTop = e.scrollHeight }

/** A device's own log, asked from the device when the button is pressed: to read here or download. The server keeps nothing. */
export default function DeviceLogDialog({ device, onClose }: { device: Device; onClose: () => void }) {
  const action = useAction()
  const [levels, setLevels] = useState<DeviceLogLevel[]>(LEVELS.map(l => l.level))
  const [log, setLog] = useState<DeviceLog | null>(null)

  const get = () => void action.run(async () => setLog(await fetchDeviceLog(device.id, levels)), { fallback: 'The log could not be fetched.' })
  const toggle = (level: DeviceLogLevel, on: boolean) => setLevels(l => on ? [...l, level] : l.filter(x => x !== level))

  return (
    <Dialog title={`Log of ${device.name}`} wide onSubmit={get} onClose={onClose} cancelLabel="Close"
      extra={log && <button type="button" className="secondary" onClick={() => save(device, log.text)}>Download</button>}
      actions={<button type="submit" disabled={action.busy || levels.length === 0}>{action.busy ? 'Asking…' : log ? 'Get it again' : 'Get log'}</button>}>
      <fieldset className="fieldset">
        <legend>Lines to get</legend>
        {LEVELS.map(({ level, label }) => (
          <label key={level} className="checkbox">
            <input type="checkbox" checked={levels.includes(level)} onChange={e => toggle(level, e.target.checked)} />
            {label}
          </label>
        ))}
        <p className="hint">
          The device sends it when you ask; the server does not keep it. It can contain names of files and folders, regular lines
          most of all: look before you pass it on.
        </p>
      </fieldset>
      {action.busy && device.browse === 'Wakeable' && <p className="hint">{wakingText(device.name)}</p>}
      <ErrorMessage error={action.error} />
      {log?.truncated && <p className="hint">Older lines were left out: the log is longer than a device sends at once.</p>}
      {log && <pre key={log.text} ref={toEnd} className="device-log" tabIndex={0} aria-label="Log">{log.text}</pre>}
    </Dialog>
  )
}
