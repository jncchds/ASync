import { useState } from 'react'
import {
  createAlertChannel, deleteAlertChannel, getAlertChannels, getAlertIncidents, getAlertSettings, saveAlertSettings, testAlertChannel,
  testAlertSettings, updateAlertChannel,
  type AlertChannel, type AlertChannelType, type AlertIncident, type AlertSettings, type SaveAlertSettings,
} from '../api'
import SettingsForm from '../components/SettingsForm'
import { Empty, ErrorMessage, Loading } from '../components/ui/Feedback'
import { InfoTip } from '../components/ui/InfoTip'
import { MoreMenu } from '../components/ui/MoreMenu'
import { StatusPill } from '../components/ui/StatusPill'
import { useAction } from '../hooks/useAction'
import { useDialogs } from '../hooks/useDialogs'
import { useResource } from '../hooks/useResource'
import { ALERT_KIND_LABELS, alertTone, CHANNEL_DEFAULTS, CHANNEL_FIELDS, CHANNEL_TYPES, channelTypeLabel, incidentSubject } from '../utils/alerts'
import { formatDate, relativeTime } from '../utils/format'

type RuleKey = keyof SaveAlertSettings

const RULES: { key: RuleKey; label: string; unit: string; step: string; min: number; max: number }[] = [
  { key: 'minimumGraceHours', label: 'Overdue after at least', unit: 'hours', step: '0.25', min: 0.25, max: 720 },
  { key: 'graceFactor', label: '…or this many sync intervals', unit: '× interval', step: '0.5', min: 1, max: 100 },
  { key: 'failureThreshold', label: 'Failing after', unit: 'failed runs in a row', step: '1', min: 1, max: 100 },
  { key: 'reminderHours', label: 'Remind about open problems every', unit: 'hours (0 = never)', step: '1', min: 0, max: 720 },
]

/** One incident: what, where, since when (and when it ended). */
function IncidentRow({ incident: i }: { incident: AlertIncident }) {
  return (
    <div className="card item-head">
      <div className="item-main">
        <div className="item-title">
          <strong>{incidentSubject(i)}</strong>
          {i.resolvedAt
            ? <StatusPill tone="success" title={formatDate(i.resolvedAt)}>✓ Back to normal {relativeTime(i.resolvedAt)}</StatusPill>
            : <StatusPill tone={alertTone(i.kind)}>⚠ {ALERT_KIND_LABELS[i.kind]}</StatusPill>}
        </div>
        <span className="small-text">{i.detail}</span>
        <span className="hint" title={formatDate(i.openedAt)}>
          Since {relativeTime(i.openedAt)}{!i.resolvedAt && (i.notifiedAt ? ' · alert sent' : ' · alert pending')}
        </span>
      </div>
    </div>
  )
}

/** Delivered or failing, with when and the error in its title. */
function ChannelPill({ c }: { c: AlertChannel }) {
  if (!c.enabled) return <StatusPill>Off</StatusPill>
  if (c.lastSentAt === null) return null
  const when = `Last message ${relativeTime(c.lastSentAt)} (${formatDate(c.lastSentAt)})`
  return c.lastOk
    ? <StatusPill tone="success" title={when}>Delivered</StatusPill>
    : <StatusPill tone="danger" title={`${when}\n${c.lastError}`}>⚠ Failing</StatusPill>
}

/**
 * Alerts: open problems (overdue or failing devices, failed checks and prunes, storage, quotas), where alerts go (ntfy,
 * webhook, e-mail), the problems fixed lately and, under Advanced, when a device counts as overdue.
 */
export default function Alerts() {
  const dialogs = useDialogs()
  const incidents = useResource(() => getAlertIncidents(), ['alerts.changed'], 'Could not load alerts.')
  const channels = useResource(getAlertChannels, [], 'Could not load alerts.')
  const settings = useResource(getAlertSettings, [], 'Could not load alerts.')
  const [editing, setEditing] = useState<AlertChannel | 'new' | null>(null)
  const action = useAction(channels.reload)

  const remove = async (c: AlertChannel) => {
    if (await dialogs.confirm({ title: `Remove ${c.name}?`, message: 'Alerts stop going there.', confirmLabel: 'Remove', danger: true }))
      await action.run(() => deleteAlertChannel(c.id))
  }

  const open = incidents.data?.filter(i => !i.resolvedAt) ?? []
  const resolved = incidents.data?.filter(i => i.resolvedAt) ?? []

  return (
    <>
      <div className="header">
        <h1>Alerts</h1>
        <button onClick={() => setEditing('new')} disabled={!settings.data}>Add channel</button>
      </div>
      <ErrorMessage error={incidents.error || channels.error || settings.error || action.error} />

      <h2>Open problems</h2>
      {incidents.data === null ? <Loading /> : open.length === 0 ? (
        <Empty>Nothing is wrong.</Empty>
      ) : (
        <div className="card-list">{open.map(i => <IncidentRow key={i.id} incident={i} />)}</div>
      )}

      <div className="section">
        <h2>Where alerts go</h2>
        {editing !== null && settings.data && (
          <ChannelForm key={editing === 'new' ? 'new' : editing.id} existing={editing === 'new' ? undefined : editing}
            emailAvailable={settings.data.emailAvailable} onSaved={() => { setEditing(null); void channels.reload() }} onCancel={() => setEditing(null)} />
        )}
        {channels.data === null ? <Loading /> : channels.data.length === 0 ? (
          <Empty>No channels yet: problems only show here. Add ntfy, a webhook or e-mail to be told.</Empty>
        ) : (
          <div className="card-list">
            {channels.data.map(c => (
              <div key={c.id} className="card item-head">
                <div className="item-main">
                  <div className="item-title">
                    <strong>{c.name}</strong>
                    <StatusPill tone="accent">{channelTypeLabel(c.type)}</StatusPill>
                    <ChannelPill c={c} />
                  </div>
                  <code className="muted">{c.description}</code>
                </div>
                <div className="row-actions">
                  <button className="secondary small" onClick={() => setEditing(c)}>Edit</button>
                  <MoreMenu items={[
                    { label: action.busyKey === c.id ? 'Sending…' : 'Send test', disabled: action.busyKey === c.id,
                      onClick: () => void action.run(() => testAlertChannel(c.id), { key: c.id }) },
                    { label: 'Remove…', danger: true, onClick: () => void remove(c) },
                  ]} />
                </div>
              </div>
            ))}
          </div>
        )}
      </div>

      {resolved.length > 0 && (
        <details className="section">
          <summary className="muted">Fixed in the last 7 days ({resolved.length})</summary>
          <div className="card-list section">{resolved.map(i => <IncidentRow key={i.id} incident={i} />)}</div>
        </details>
      )}

      {settings.data && <RulesForm settings={settings.data} onSaved={settings.setData} />}
    </>
  )
}

/** Add or edit an alert channel, with a test message before saving. */
function ChannelForm({ existing, emailAvailable, onSaved, onCancel }: { existing?: AlertChannel; emailAvailable: boolean; onSaved: () => void; onCancel: () => void }) {
  const [enabled, setEnabled] = useState(existing?.enabled ?? true)
  return (
    <SettingsForm<AlertChannelType>
      title={existing ? `Edit ${existing.name}` : 'Add channel'}
      addLabel="Add channel"
      types={CHANNEL_TYPES.filter(t => t.type !== 'Email' || emailAvailable || existing?.type === 'Email')}
      fields={CHANNEL_FIELDS}
      defaults={CHANNEL_DEFAULTS}
      existing={existing}
      namePlaceholder="My phone"
      note={() => !existing && !emailAvailable && (
        <p className="hint">E-mail is not offered: this server has no mail settings (an admin sets <code>Smtp__Host</code> and <code>Smtp__From</code>).</p>
      )}
      testLabel="Send test"
      onTest={async settings => {
        const r = await testAlertSettings(settings, existing?.id)
        return { ok: r.ok, message: r.ok ? 'Test message sent. Check that it arrived.' : `Test failed: ${r.error}` }
      }}
      onSave={async (name, settings) => {
        const req = { name, settings, enabled }
        await (existing ? updateAlertChannel(existing.id, req) : createAlertChannel(req))
        onSaved()
      }}
      onCancel={onCancel}>
      <label className="checkbox">
        <input type="checkbox" checked={enabled} onChange={e => setEnabled(e.target.checked)} /> Send alerts here
      </label>
    </SettingsForm>
  )
}

/** When a device counts as overdue or failing, and how often open problems are repeated; empty fields use the server's defaults. */
function RulesForm({ settings, onSaved }: { settings: AlertSettings; onSaved: (s: AlertSettings) => void }) {
  const [rules, setRules] = useState<Record<RuleKey, string>>(() => ({
    graceFactor: settings.graceFactor?.toString() ?? '', minimumGraceHours: settings.minimumGraceHours?.toString() ?? '',
    failureThreshold: settings.failureThreshold?.toString() ?? '', reminderHours: settings.reminderHours?.toString() ?? '',
  }))
  const [saved, setSaved] = useState(false)
  const action = useAction()

  const save = async (e: React.FormEvent) => {
    e.preventDefault()
    setSaved(false)
    const value = (k: RuleKey) => rules[k].trim() === '' ? null : Number(rules[k])
    await action.run(async () => {
      onSaved(await saveAlertSettings({
        graceFactor: value('graceFactor'), minimumGraceHours: value('minimumGraceHours'),
        failureThreshold: value('failureThreshold'), reminderHours: value('reminderHours'),
      }))
      setSaved(true)
    }, { fallback: 'Could not save the rules.' })
  }

  return (
    <details className="section advanced">
      <summary>
        Advanced: when to alert
        <InfoTip>A device is overdue after the longer of the first two. Empty fields use the server's default.</InfoTip>
      </summary>
      <form onSubmit={save}>
        <div className="form-row">
          {RULES.map(r => (
            <label key={r.key}>
              {r.label}
              <input type="number" inputMode="decimal" step={r.step} min={r.min} max={r.max} value={rules[r.key]}
                placeholder={`${settings.defaults[r.key]} (default)`}
                onChange={e => { setRules(v => ({ ...v, [r.key]: e.target.value })); setSaved(false) }} />
              <span className="hint">{r.unit}</span>
            </label>
          ))}
        </div>
        {saved && <p className="success-msg">Saved. The next check uses these rules.</p>}
        <ErrorMessage error={action.error} />
        <div className="actions"><button type="submit" disabled={action.busy}>Save</button></div>
      </form>
    </details>
  )
}
