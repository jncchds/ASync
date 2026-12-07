import { useState } from 'react'
import {
  createStorageBackend, deleteStorageBackend, getStorageBackends, getStorageOptions, getUsage, setStorageQuota, testStorageBackend,
  testStorageSettings, updateStorageBackend,
  type StorageBackend, type StorageOptions, type StorageType, type Usage,
} from '../api'
import SettingsForm from '../components/SettingsForm'
import UsageSummary, { QuotaMeter, QuotaPill } from '../components/UsageSummary'
import { Empty, ErrorMessage, Loading } from '../components/ui/Feedback'
import { StatusPill } from '../components/ui/StatusPill'
import { useAction } from '../hooks/useAction'
import { useAuth } from '../hooks/useAuth'
import { useDialogs } from '../hooks/useDialogs'
import { useResource } from '../hooks/useResource'
import { askQuota, STORAGE_DEFAULTS, STORAGE_FIELDS, STORAGE_TYPES, typeLabel } from '../utils/storage'
import { formatBytes, formatDate, quotaText, relativeTime } from '../utils/format'

/** The working/failing pill: the server tests every back-end hourly (and again within minutes after a failure). */
function HealthPill({ b }: { b: StorageBackend }) {
  if (b.lastCheckedAt === null) return <StatusPill title="Tested automatically within the hour.">Not tested yet</StatusPill>
  const title = `Last tested ${formatDate(b.lastCheckedAt)}${b.checkFailures > 1 ? `\n${b.checkFailures} tests in a row failed` : ''}`
  return b.lastCheckOk
    ? <StatusPill tone="success" title={title}>Working</StatusPill>
    : <StatusPill tone="danger" title={title}>⚠ Failing{b.checkFailures > 1 ? ` (${b.checkFailures}×)` : ''}</StatusPill>
}

/** Where synced folders and backups are kept: the user's own back-ends plus shared ones. */
export default function Storage() {
  const { user } = useAuth()
  const dialogs = useDialogs()
  const list = useResource(() => Promise.all([getStorageBackends(), getStorageOptions()]), ['usage.changed'], 'Could not load storage.')
  const usage = useResource(getUsage, ['usage.changed'])
  const [editing, setEditing] = useState<StorageBackend | 'new' | null>(null)
  const action = useAction(() => Promise.all([list.reload(), usage.reload()]))
  const [backends, options] = list.data ?? [null, null]

  const setQuota = async (b: StorageBackend) => {
    const quota = await askQuota(dialogs, `Quota on ${b.name}`, 'How much may each user keep here? For example 50, or 0.5.', b.userQuotaBytes)
    if (quota !== undefined) await action.run(() => setStorageQuota(b.id, quota))
  }

  const remove = async (b: StorageBackend) => {
    if (await dialogs.confirm({
      title: `Remove ${b.name}?`, message: 'ASync forgets how to reach it; the files stored there are not deleted.', confirmLabel: 'Remove', danger: true,
    })) await action.run(() => deleteStorageBackend(b.id))
  }

  const saved = () => { setEditing(null); void list.reload() }

  return (
    <>
      <div className="header">
        <h1>Storage</h1>
        {editing === null && <button onClick={() => setEditing('new')}>Add storage</button>}
      </div>
      <p className="hint">
        Where your folders and backups are kept. Passwords and keys are stored encrypted and never shown again. Each one is
        tested every hour; you get an alert when it keeps failing.
      </p>
      <ErrorMessage error={list.error || action.error} />
      {usage.data && usage.data.backends.length > 0 && <UsageSummary usage={usage.data} onScan={() => void usage.reload()} />}

      {editing !== null && options && <StorageForm key={editing === 'new' ? 'new' : editing.id} options={options} existing={editing === 'new' ? undefined : editing} onSaved={saved} onCancel={() => setEditing(null)} />}

      {backends === null ? <Loading /> : backends.length === 0 ? (
        <Empty>No storage yet. Add an S3 bucket, a Nextcloud, an SFTP server or a network share.</Empty>
      ) : (
        <div className="card-list">
          {backends.map(b => {
            const quota = usage.data?.backends.find(x => x.storageBackendId === b.id)?.quota
            return (
              <div key={b.id} className="card item-head">
                <div className="item-main">
                  <div className="item-title">
                    <strong>{b.name}</strong>
                    <StatusPill tone="accent">{typeLabel(b.type)}</StatusPill>
                    {b.shared && <StatusPill>Shared</StatusPill>}
                    <HealthPill b={b} />
                    {quota && <QuotaPill quota={quota} />}
                  </div>
                  <code className="muted">{b.description}</code>
                  <BackendUse b={b} usage={usage.data} />
                  {b.lastCheckedAt !== null && (b.lastCheckOk
                    ? <span className="hint" title={formatDate(b.lastCheckedAt)}>Checked {relativeTime(b.lastCheckedAt)}</span>
                    : <span className="error-text small-text" title={formatDate(b.lastCheckedAt)}>
                        {b.lastCheckError} <span className="muted">({relativeTime(b.lastCheckedAt)}; tested again within minutes)</span>
                      </span>)}
                </div>
                {(b.canEdit || (b.shared && user?.isAdmin)) && (
                  <div className="row-actions">
                    {b.shared && user?.isAdmin && <button className="secondary small" onClick={() => void setQuota(b)}>Quota</button>}
                    {b.canEdit && <>
                      <button className="secondary small" disabled={action.busyKey === b.id} onClick={() => void action.run(() => testStorageBackend(b.id), { key: b.id })}>
                        {action.busyKey === b.id ? 'Testing…' : 'Test'}
                      </button>
                      <button className="secondary small" onClick={() => setEditing(b)}>Edit</button>
                      <button className="danger small" onClick={() => void remove(b)}>Remove</button>
                    </>}
                  </div>
                )}
              </div>
            )
          })}
        </div>
      )}
    </>
  )
}

/** Add or edit a storage back-end, with a connection test before saving. */
function StorageForm({ options, existing, onSaved, onCancel }: { options: StorageOptions; existing?: StorageBackend; onSaved: () => void; onCancel: () => void }) {
  const [shared, setShared] = useState(existing?.shared ?? false)
  return (
    <SettingsForm<StorageType>
      title={existing ? `Edit ${existing.name}` : 'Add storage'}
      types={STORAGE_TYPES.filter(t => t.type !== 'Local' || options.canCreateLocal || existing?.type === 'Local')}
      fields={STORAGE_FIELDS}
      defaults={STORAGE_DEFAULTS}
      existing={existing}
      namePlaceholder="Home NAS"
      note={type => type === 'Local' && <p className="hint">Allowed locations: {options.localRoots.join(', ')}</p>}
      testLabel="Test connection"
      onTest={async settings => {
        const r = await testStorageSettings(settings, existing?.id)
        return {
          ok: r.ok,
          message: <>
            {r.ok ? `Connection works (${r.latencyMs} ms).` : `Test failed: ${r.error}`}
            {r.hostKeyFingerprint && <><br /><span className="muted">Server key: <code>{r.hostKeyFingerprint}</code></span></>}
          </>,
          fill: r.ok && settings.type === 'Sftp' && r.hostKeyFingerprint ? { hostKeyFingerprint: r.hostKeyFingerprint } : undefined,
        }
      }}
      onSave={async (name, settings) => {
        const req = { name, settings, shared }
        await (existing ? updateStorageBackend(existing.id, req) : createStorageBackend(req))
        onSaved()
      }}
      onCancel={onCancel}>
      {options.canCreateShared && !existing && (
        <label className="checkbox">
          <input type="checkbox" checked={shared} onChange={e => setShared(e.target.checked)} />
          Shared: every user can keep folders here (each in their own sub-directory)
        </label>
      )}
    </SettingsForm>
  )
}

/** How much the caller's folders use on a back-end, its per-user limit (shared back-ends) and, for admins, everyone's total. */
function BackendUse({ b, usage }: { b: StorageBackend; usage: Usage | null }) {
  const mine = usage?.backends.find(x => x.storageBackendId === b.id)
  const parts: string[] = []
  if (mine && mine.quota.quotaBytes !== null) parts.push(`You use ${quotaText(mine.quota)} of what each user may keep here`)
  else if (b.usedBytes > 0 || mine) parts.push(`Your folders use ${formatBytes(b.usedBytes)}`)
  else if (b.userQuotaBytes !== null) parts.push(`Each user may keep ${formatBytes(b.userQuotaBytes)} here`)
  if (b.shared && b.totalUsedBytes !== null) parts.push(`all users: ${formatBytes(b.totalUsedBytes)}`)
  if (parts.length === 0) return null
  return (
    <div className="usage-backend">
      <span className="small-text">{parts.join(' · ')}</span>
      {mine && <QuotaMeter quota={mine.quota} label={`Your quota on ${b.name}`} />}
    </div>
  )
}
