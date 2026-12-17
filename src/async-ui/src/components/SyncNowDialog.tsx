import { useState } from 'react'
import { syncFolderDeviceNow, type Device, type DeviceStatus, type Folder, type FolderDevice, type RunConditions } from '../api'
import { useAction } from '../hooks/useAction'
import { relativeTime } from '../utils/format'
import { Dialog } from './ui/Dialog'
import { ErrorMessage } from './ui/Feedback'

type ConditionKey = keyof RunConditions

interface Props {
  folder: Folder
  member: FolderDevice
  /** The device, for its network and battery as it last reported them. */
  device: Device | undefined
  /** Asked; `keeps`: the run keeps conditions (it may wait for them), and what the server said. */
  onSent: (message: string, keeps: boolean) => void
  onCancel: () => void
}

const LABELS: Record<ConditionKey, string> = {
  unmeteredOnly: 'On Wi-Fi (not on mobile data or a metered hotspot)',
  chargingOnly: 'While charging',
  batteryNotLow: 'When the battery is not low',
}

const NETWORKS: Record<DeviceStatus['network'], string> = {
  Unknown: 'an unknown network', None: 'no network', WiFi: 'Wi-Fi', Cellular: 'mobile data', Ethernet: 'Ethernet', Other: 'another network',
}

/** Whether a condition holds by the device's last report (null: it cannot tell, or nothing reported), in words. */
function holds(key: ConditionKey, s: DeviceStatus | null): { ok: boolean | null; text: string } {
  if (!s) return { ok: null, text: 'Not known: the device has not reported its network and battery yet' }
  const percent = s.batteryPercent !== null ? ` (${s.batteryPercent} %)` : ''
  switch (key) {
    case 'unmeteredOnly':
      return s.metered === null ? { ok: null, text: 'The device cannot tell: it does not hold runs back' }
        : s.metered ? { ok: false, text: `Not met: on ${NETWORKS[s.network]} (metered)` }
        : { ok: true, text: `Met: on ${NETWORKS[s.network]}` }
    case 'chargingOnly':
      return s.charging === null ? { ok: null, text: 'The device cannot tell: it does not hold runs back' }
        : s.charging ? { ok: true, text: 'Met: charging' } : { ok: false, text: `Not met: on battery${percent}` }
    case 'batteryNotLow':
      return s.batteryLow === null ? { ok: null, text: 'The device cannot tell: it does not hold runs back' }
        : s.batteryLow ? { ok: false, text: s.lowPowerMode ? 'Not met: Low Power Mode is on' : `Not met: the battery is low${percent}` }
        : { ok: true, text: `Met${percent}` }
  }
}

/**
 * Sync now for a device whose run conditions are set: which of them this run ignores (all ticked: it runs at once, as Sync now
 * always did), each with whether it held at the device's last report. A condition kept that does not hold makes the device wait;
 * the row then says why.
 */
export default function SyncNowDialog({ folder, member, device, onSent, onCancel }: Props) {
  const keys = (Object.keys(LABELS) as ConditionKey[]).filter(k => member.conditions[k])
  const [ignored, setIgnored] = useState<RunConditions>({ unmeteredOnly: true, chargingOnly: true, batteryNotLow: true })
  const action = useAction()
  const status = device?.status ?? null
  const states = Object.fromEntries(keys.map(k => [k, holds(k, status)])) as Record<ConditionKey, ReturnType<typeof holds>>
  const kept = keys.filter(k => !ignored[k])
  const blocking = kept.filter(k => states[k].ok === false)

  const submit = () => void action.run(async () => onSent(await syncFolderDeviceNow(folder.id, member.deviceId, ignored), kept.length > 0),
    { fallback: 'Could not reach the device.' })

  return (
    <Dialog title={`Sync ${folder.name} on ${member.deviceName}`} onSubmit={submit} onClose={onCancel}
      actions={<button type="submit" disabled={action.busy}>{action.busy ? 'Asking…' : blocking.length > 0 ? 'Sync when they hold' : 'Sync now'}</button>}>
      <fieldset className="fieldset">
        <legend>Ignore for this run</legend>
        {keys.map(k => (
          <label key={k} className="checkbox two-line">
            <input type="checkbox" checked={ignored[k]} onChange={e => setIgnored({ ...ignored, [k]: e.target.checked })} />
            <span>
              {LABELS[k]}
              <span className={`hint ${states[k].ok === true ? 'success-text' : states[k].ok === false ? 'error-text' : ''}`}>{states[k].text}</span>
            </span>
          </label>
        ))}
        {status?.reportedAt && <p className="hint">As {member.deviceName} last reported them, {relativeTime(status.reportedAt)}.</p>}
      </fieldset>
      {blocking.length > 0
        ? <p className="notice">
            It does not start now: it waits for {blocking.map(k => LABELS[k].toLowerCase()).join(', ')}, and syncs by itself once that holds.
          </p>
        : <p className="hint">{kept.length === 0 ? 'It runs now, whatever the network and battery.' : 'It runs now: the conditions it keeps hold (or the device cannot tell).'}</p>}
      <ErrorMessage error={action.error} />
    </Dialog>
  )
}
