import { useState } from 'react'
import { createUser, getUsers, requestUsageScan, setUserPassword, setUserQuota, setUserRole, type AdminUser } from '../api'
import DeleteUserPanel from '../components/DeleteUserPanel'
import PurgeList from '../components/PurgeList'
import { QuotaMeter } from '../components/UsageSummary'
import { ErrorMessage, Loading } from '../components/ui/Feedback'
import { StatusPill } from '../components/ui/StatusPill'
import { useAction } from '../hooks/useAction'
import { useAuth } from '../hooks/useAuth'
import { useDialogs } from '../hooks/useDialogs'
import { useResource } from '../hooks/useResource'
import { formatBytes, formatDate, formatDay } from '../utils/format'
import { askQuota } from '../utils/storage'

/** "1.2 GB of 10 GB" with a meter, or just the size without a quota. */
function UserStorage({ u }: { u: AdminUser }) {
  const q = u.quota
  if (q.quotaBytes === null) return <span>{formatBytes(q.usedBytes)} <span className="muted">· no quota</span></span>
  return (
    <span className="usage-cell">
      <span className={q.state === 'Over' ? 'error-text' : undefined}>{formatBytes(q.usedBytes)} of {formatBytes(q.quotaBytes)}</span>
      <QuotaMeter quota={q} label={`Quota of ${u.username}`} />
    </span>
  )
}

export default function AdminUsers() {
  const { user: me } = useAuth()
  const dialogs = useDialogs()
  const users = useResource(getUsers, ['usage.changed'])
  const [deleting, setDeleting] = useState<number | null>(null)
  const [notice, setNotice] = useState('')
  const action = useAction(users.reload)

  const resetPassword = async (u: AdminUser) => {
    const pw = await dialogs.prompt({
      title: `New password for ${u.username}`, message: 'They will be signed out of every browser.', label: 'Password', type: 'password',
      validate: v => v.length < 8 ? 'At least 8 characters.' : null, confirmLabel: 'Set password',
    })
    if (pw) await action.run(() => setUserPassword(u.id, pw))
  }

  const setQuota = async (u: AdminUser) => {
    const quota = await askQuota(dialogs, `Storage quota for ${u.username}`, 'Over all their folders; for example 100, or 0.5.', u.quota.quotaBytes)
    if (quota !== undefined) await action.run(() => setUserQuota(u.id, quota))
  }

  const recount = async () => {
    setNotice('')
    if (await action.run(() => requestUsageScan(true))) setNotice('Counting everyone\'s storage in the background; reload in a minute.')
  }

  const deletingUser = deleting !== null ? users.data?.find(u => u.id === deleting) : undefined
  const adminCount = users.data?.filter(u => u.isAdmin).length ?? 0

  return (
    <>
      <div className="header">
        <h1>Users</h1>
        <button className="secondary small" onClick={() => void recount()} title="Lists every folder on its storage again (in the background).">Count storage again</button>
      </div>
      <ErrorMessage error={users.error || action.error} />
      {notice && <p className="success-msg">{notice}</p>}

      {deletingUser && (
        <DeleteUserPanel key={deletingUser.id} user={deletingUser} onCancel={() => setDeleting(null)} onDeleted={started => {
          setNotice(`${deletingUser.username} was deleted.${started > 0 ? ' Their stored data is being removed (see below).' : ''}`)
          setDeleting(null)
          void users.reload()
        }} />
      )}

      {users.data === null ? <Loading /> : (
        <div className="table-wrap">
          <table className="stack">
            <thead><tr><th>Username</th><th>Name</th><th>Role</th><th>Sign-in</th><th>Storage</th><th>Created</th><th></th></tr></thead>
            <tbody>
              {users.data.map(u => (
                <tr key={u.id}>
                  <td className="title-cell"><span>{u.username}{u.id === me?.id && <span className="muted"> (you)</span>}</span></td>
                  <td data-label="Name"><span>{u.displayName}</span></td>
                  <td data-label="Role"><StatusPill tone={u.isAdmin ? 'accent' : 'neutral'}>{u.isAdmin ? 'Admin' : 'User'}</StatusPill></td>
                  <td data-label="Sign-in">
                    <span className="pills">
                      {u.hasPassword && <StatusPill>Password</StatusPill>}
                      {u.hasOidc && <StatusPill>SSO</StatusPill>}
                      {!u.hasPassword && !u.hasOidc && <span className="muted">—</span>}
                    </span>
                  </td>
                  <td data-label="Storage"><UserStorage u={u} /></td>
                  <td data-label="Created" className="muted nowrap"><span title={formatDate(u.createdAt)}>{formatDay(u.createdAt)}</span></td>
                  <td className="actions-cell wrapping">
                    <div className="row-actions">
                      <button className="secondary small" onClick={() => void resetPassword(u)}>Set password</button>
                      <button className="secondary small" onClick={() => void setQuota(u)}>Quota</button>
                      {u.id !== me?.id && (
                        <button className="secondary small" onClick={() => void action.run(() => setUserRole(u.id, !u.isAdmin))}>{u.isAdmin ? 'Make user' : 'Make admin'}</button>
                      )}
                      {u.id !== me?.id && !(u.isAdmin && adminCount <= 1) && (
                        <button className="danger small" onClick={() => { setNotice(''); setDeleting(u.id) }}>Delete</button>
                      )}
                    </div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}

      <PurgeList />

      <NewUserForm onCreated={users.reload} />
    </>
  )
}

function NewUserForm({ onCreated }: { onCreated: () => Promise<void> }) {
  const [username, setUsername] = useState('')
  const [password, setPassword] = useState('')
  const [isAdmin, setIsAdmin] = useState(false)
  const action = useAction(onCreated)

  const create = async (e: React.FormEvent) => {
    e.preventDefault()
    if (await action.run(() => createUser(username.trim(), password, isAdmin), { fallback: 'Could not create the user.' })) {
      setUsername('')
      setPassword('')
      setIsAdmin(false)
    }
  }

  return (
    <section className="card section">
      <h2>New user</h2>
      <form onSubmit={create}>
        <div className="form-row">
          <label>Username<input value={username} onChange={e => setUsername(e.target.value)} required maxLength={100} /></label>
          <label>Password<input type="password" value={password} onChange={e => setPassword(e.target.value)} required minLength={8} autoComplete="new-password" /></label>
        </div>
        <label className="checkbox"><input type="checkbox" checked={isAdmin} onChange={e => setIsAdmin(e.target.checked)} /> Admin</label>
        <ErrorMessage error={action.error} />
        <button type="submit" disabled={action.busy}>Create user</button>
      </form>
    </section>
  )
}
