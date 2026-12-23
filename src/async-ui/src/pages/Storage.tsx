import { isAxiosError } from 'axios'
import { useState } from 'react'
import {
  createStorageBackend, deleteStorageBackend, getStorageBackends, getStorageOptions, getUsage, setStorageQuota, testStorageBackend,
  testStorageSettings, updateStorageBackend,
  type StorageBackend, type StorageOptions, type StorageType, type Usage, type UserFolderLayout,
} from '../api'
import SettingsForm from '../components/SettingsForm'
import UsageSummary from '../components/UsageSummary'
import { Empty, ErrorMessage, Loading } from '../components/ui/Feedback'
import { MoreMenu } from '../components/ui/MoreMenu'
import { StatusPill } from '../components/ui/StatusPill'
import { useAction } from '../hooks/useAction'
import { useAuth } from '../hooks/useAuth'
import { useDialogs } from '../hooks/useDialogs'
import { useResource } from '../hooks/useResource'
import { askQuota, rootOf, STORAGE_DEFAULTS, STORAGE_FIELDS, STORAGE_TYPES, typeLabel } from '../utils/storage'
import { formatBytes, formatDate, quotaText, relativeTime } from '../utils/format'

/** Working or failing: the server tests every back-end hourly (and again within minutes after a failure). */
function HealthPill({ b }: { b: StorageBackend }) {
  if (b.lastCheckedAt === null) return <StatusPill title="Tested automatically within the hour.">Not tested yet</StatusPill>
  const title = `Last tested ${formatDate(b.lastCheckedAt)} (${relativeTime(b.lastCheckedAt)})${b.checkFailures > 1 ? `\n${b.checkFailures} tests in a row failed` : ''}`
  return b.lastCheckOk
    ? <StatusPill tone="success" title={title}>Working</StatusPill>
    : <StatusPill tone="danger" title={title}>⚠ Failing{b.checkFailures > 1 ? ` (${b.checkFailures}×)` : ''}</StatusPill>
}

/** Where synced folders and backups are kept: the user's own back-ends plus shared ones, and the storage used. */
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
        <button onClick={() => setEditing('new')} disabled={!options}>Add storage</button>
      </div>
      <ErrorMessage error={list.error || action.error} />
      {usage.data && usage.data.backends.length > 0 && <UsageSummary usage={usage.data} all={user?.isAdmin ?? false} onScan={() => void usage.reload()} />}

      {editing !== null && options && <StorageForm key={editing === 'new' ? 'new' : editing.id} options={options} existing={editing === 'new' ? undefined : editing} onSaved={saved} onCancel={() => setEditing(null)} />}

      {backends === null ? <Loading /> : backends.length === 0 ? (
        <Empty>No storage yet. Add an S3 bucket, a Nextcloud, an SFTP server or a network share.</Empty>
      ) : (
        <div className="card-list">
          {backends.map(b => (
            <div key={b.id} className="card item-head">
              <div className="item-main">
                <div className="item-title">
                  <strong>{b.name}</strong>
                  <StatusPill tone="accent">{typeLabel(b.type)}</StatusPill>
                  <HealthPill b={b} />
                </div>
                <code className="muted">{b.description}</code>
                <BackendUse b={b} usage={usage.data} />
                {b.lastCheckedAt !== null && !b.lastCheckOk && <span className="error-text small-text">{b.lastCheckError}</span>}
              </div>
              <div className="row-actions">
                {b.canEdit && <button className="secondary small" onClick={() => setEditing(b)}>Edit</button>}
                <MoreMenu items={[
                  b.canEdit && { label: action.busyKey === b.id ? 'Testing…' : 'Test now', disabled: action.busyKey === b.id,
                    onClick: () => void action.run(() => testStorageBackend(b.id), { key: b.id }) },
                  b.shared && user?.isAdmin && { label: 'Quota…', onClick: () => void setQuota(b) },
                  b.canEdit && { label: 'Remove…', danger: true, onClick: () => void remove(b) },
                ]} />
              </div>
            </div>
          ))}
        </div>
      )}
    </>
  )
}

/** Add or edit a storage back-end, with a connection test before saving. */
function StorageForm({ options, existing, onSaved, onCancel }: { options: StorageOptions; existing?: StorageBackend; onSaved: () => void; onCancel: () => void }) {
  const dialogs = useDialogs()
  const [shared, setShared] = useState(existing?.shared ?? false)
  const [userFolders, setUserFolders] = useState<UserFolderLayout>(existing?.userFolders ?? options.userFolders)
  return (
    <SettingsForm<StorageType>
      title={existing ? `Edit ${existing.name}` : 'Add storage'}
      addLabel="Add storage"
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
        const req = { name, settings, shared, userFolders: shared ? userFolders : undefined }
        try {
          await (existing ? updateStorageBackend(existing.id, req) : createStorageBackend(req))
        } catch (e) {
          // Another place for storage that holds folders: only when the files are there already.
          if (!existing || !isAxiosError(e) || e.response?.status !== 409 || !await dialogs.confirm({
            title: 'Are the files at the new location?',
            message: 'Folders are stored here, and ASync does not move their files when the location changes. If the files are not there yet, two-way folders would take them for deleted. Continue only if you have moved them yourself.',
            confirmLabel: 'The files are there', danger: true,
          })) throw e
          await updateStorageBackend(existing.id, { ...req, dataMoved: true })
        }
        onSaved()
      }}
      onCancel={onCancel}>
      {(type, values) => {
        const root = rootOf(type, values)
        return (
          <>
            {type === 'Local' && options.localRoots.includes(root) && (
              <p className="error-text small-text">
                This is the whole storage area of the server. Use a directory in it, such as <code>{root}/users</code>, so other storage can be added beside it.
              </p>
            )}
            {options.canCreateShared && !existing && (
              <label className="checkbox">
                <input type="checkbox" checked={shared} onChange={e => setShared(e.target.checked)} />
                Shared: every user can keep folders here
              </label>
            )}
            {shared && (
              <label>
                Each user's folders are in
                <select value={userFolders} onChange={e => setUserFolders(e.target.value as UserFolderLayout)}>
                  <option value="UserName">{root}/&lt;user name&gt;</option>
                  <option value="UserId">{root}/users/&lt;user id&gt;</option>
                </select>
              </label>
            )}
            {shared && existing && userFolders !== existing.userFolders && (
              <p className="hint">This is for new folders. Existing ones stay where they are until their owner moves them: <em>Folders → ⋯ → Move on the storage…</em></p>
            )}
          </>
        )
      }}
    </SettingsForm>
  )
}

/** One line: shared or not, how much the caller's folders use here (against a per-user limit) and, for admins, everyone's total. */
function BackendUse({ b, usage }: { b: StorageBackend; usage: Usage | null }) {
  const mine = usage?.backends.find(x => x.storageBackendId === b.id)
  const parts: string[] = []
  if (b.shared) parts.push('Shared')
  if (mine && mine.quota.quotaBytes !== null) parts.push(`you use ${quotaText(mine.quota)}`)
  else if (b.usedBytes > 0 || mine) parts.push(`your folders use ${formatBytes(b.usedBytes)}`)
  else if (b.userQuotaBytes !== null) parts.push(`each user may keep ${formatBytes(b.userQuotaBytes)}`)
  if (b.shared && b.totalUsedBytes !== null) parts.push(`all users: ${formatBytes(b.totalUsedBytes)}`)
  if (parts.length === 0) return null
  const text = parts.join(' · ')
  return <span className="small-text">{text.charAt(0).toUpperCase() + text.slice(1)}</span>
}
