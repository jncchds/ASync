import type { AlertChannelType, AlertIncident, AlertKind } from '../api'
import type { FieldValue, SettingsField, SettingsType } from '../components/SettingsForm'
import type { Tone } from '../components/ui/StatusPill'

export const ALERT_KIND_LABELS: Record<AlertKind, string> = {
  Overdue: 'Overdue',
  Failing: 'Failing',
  CheckFailed: 'Verify failed',
  PruneFailed: 'Freeing space failed',
  QuotaWarning: 'Nearly full',
  OverQuota: 'Quota full',
  StorageFailing: 'Storage failing',
}

/** Amber for what needs attention soon (overdue, nearly full), red for the rest. */
export const alertTone = (k: AlertKind): Tone => k === 'Overdue' || k === 'QuotaWarning' ? 'warning' : 'danger'

export const CHANNEL_TYPES: SettingsType<AlertChannelType>[] = [
  { type: 'Ntfy', label: 'ntfy', blurb: 'Push notifications through ntfy.sh or your own ntfy server' },
  { type: 'Webhook', label: 'Webhook', blurb: 'A JSON POST to any URL (Home Assistant, n8n, Slack bridges…)' },
  { type: 'Email', label: 'E-mail', blurb: "Sent through this server's mail settings" },
]

export const channelTypeLabel = (t: AlertChannelType) => CHANNEL_TYPES.find(c => c.type === t)?.label ?? t

export const CHANNEL_FIELDS: Record<AlertChannelType, SettingsField[]> = {
  Ntfy: [
    { key: 'serverUrl', label: 'ntfy server', kind: 'url', required: true, placeholder: 'https://ntfy.sh' },
    { key: 'topic', label: 'Topic', required: true, placeholder: 'my-async-alerts', hint: 'Letters, digits, - and _. On ntfy.sh, pick a name nobody can guess.' },
    { key: 'token', label: 'Access token', kind: 'password', secret: true, placeholder: 'tk_… (only for protected topics)' },
  ],
  Webhook: [
    { key: 'url', label: 'Address', kind: 'url', required: true, placeholder: 'https://hooks.example.com/async' },
    { key: 'authorization', label: 'Authorization header', kind: 'password', secret: true, placeholder: 'Bearer … (optional)', hint: 'Sent as the Authorization header.' },
  ],
  Email: [{ key: 'address', label: 'E-mail address', kind: 'email', required: true, placeholder: 'you@example.com' }],
}

export const CHANNEL_DEFAULTS: Record<AlertChannelType, Record<string, FieldValue>> = {
  Ntfy: { serverUrl: 'https://ntfy.sh', topic: '', token: '' },
  Webhook: { url: '', authorization: '' },
  Email: { address: '' },
}

/** "photos on laptop", "photos" for folder problems, "Your storage quota" or a back-end's name for the others. */
export function incidentSubject(i: AlertIncident): string {
  if (i.kind === 'QuotaWarning' || i.kind === 'OverQuota')
    return i.storageBackendName ? `Your quota on ${i.storageBackendName}` : 'Your storage quota'
  if (i.kind === 'StorageFailing') return i.storageBackendName ?? 'Storage'
  return i.deviceName ? `${i.folderName} on ${i.deviceName}` : i.folderName
}

/** Open device incidents by `${folderId}:${deviceId}`, for the Folders page's pills. */
export function openByDevice(incidents: AlertIncident[]): Map<string, AlertIncident> {
  const map = new Map<string, AlertIncident>()
  for (const i of incidents) if (!i.resolvedAt && i.deviceId) map.set(`${i.folderId}:${i.deviceId}`, i)
  return map
}
