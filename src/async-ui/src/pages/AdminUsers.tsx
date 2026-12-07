import { useState } from 'react'
import { createUser, getUsers, setUserPassword, setUserQuota, setUserRole, type AdminUser } from '../api'
import DeleteUserDialog from '../components/DeleteUserDialog'
import PurgeList from '../components/PurgeList'
import { QuotaMeter } from '../components/UsageSummary'
import { Dialog } from '../components/ui/Dialog'
import { ErrorMessage, Loading } from '../components/ui/Feedback'
import { MoreMenu } from '../components/ui/MoreMenu'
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
  const [adding, setAdding] = useState(false)
  const [deleting, setDeleting] = useState<AdminUser | null>(null)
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

  const adminCount = users.data?.filter(u => u.isAdmin).length ?? 0

  return (
    <>
      <div className="header">
        <h1>Users</h1>
        <button onClick={() => setAdding(true)}>Add user</button>
      </div>
      <ErrorMessage error={users.error || action.error} />
      {notice && <p className="success-msg">{notice}</p>}

      {adding && <AddUserDialog onClose={() => setAdding(false)} onAdded={() => { setAdding(false); void users.reload() }} />}
      {deleting && (
        <DeleteUserDialog key={deleting.id} user={deleting} onCancel={() => setDeleting(null)} onDeleted={started => {
          setNotice(`${deleting.username} was deleted.${started > 0 ? ' Their stored data is being removed (see below).' : ''}`)
          setDeleting(null)
          void users.reload()
        }} />
      )}

      {users.data === null ? <Loading /> : (
        <div className="table-wrap">
          <table className="stack">
            <thead><tr><th>User</th><th>Role</th><th>Storage</th><th>Created</th><th></th></tr></thead>
            <tbody>
              {users.data.map(u => (
                <tr key={u.id}>
                  <td className="title-cell">
                    <span>{u.username}{u.id === me?.id && <span className="muted"> (you)</span>}<span className="hint row-sub">{u.displayName}</span></span>
                  </td>
                  <td data-label="Role">
                    <span className="pills">
                      <StatusPill tone={u.isAdmin ? 'accent' : 'neutral'}>{u.isAdmin ? 'Admin' : 'User'}</StatusPill>
                      {u.hasOidc && <StatusPill title="Signs in with single sign-on">SSO</StatusPill>}
                    </span>
                  </td>
                  <td data-label="Storage"><UserStorage u={u} /></td>
                  <td data-label="Created" className="muted nowrap"><span title={formatDate(u.createdAt)}>{formatDay(u.createdAt)}</span></td>
                  <td className="actions-cell">
                    <div className="row-actions">
                      <button className="secondary small" onClick={() => void resetPassword(u)}>Set password</button>
                      <button className="secondary small" onClick={() => void setQuota(u)}>Quota</button>
                      <MoreMenu items={[
                        u.id !== me?.id && { label: u.isAdmin ? 'Make user' : 'Make admin', onClick: () => void action.run(() => setUserRole(u.id, !u.isAdmin)) },
                        u.id !== me?.id && !(u.isAdmin && adminCount <= 1) && { label: 'Delete…', danger: true, onClick: () => { setNotice(''); setDeleting(u) } },
                      ]} />
                    </div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}

      <PurgeList />
    </>
  )
}

function AddUserDialog({ onAdded, onClose }: { onAdded: () => void; onClose: () => void }) {
  const [username, setUsername] = useState('')
  const [password, setPassword] = useState('')
  const [isAdmin, setIsAdmin] = useState(false)
  const action = useAction()

  const add = async () => {
    if (await action.run(() => createUser(username.trim(), password, isAdmin), { fallback: 'Could not add the user.' })) onAdded()
  }

  return (
    <Dialog title="Add user" onSubmit={() => void add()} onClose={onClose}
      actions={<button type="submit" disabled={action.busy}>Add user</button>}>
      <label>Username<input value={username} onChange={e => setUsername(e.target.value)} required maxLength={100} autoFocus /></label>
      <label>Password<input type="password" value={password} onChange={e => setPassword(e.target.value)} required minLength={8} autoComplete="new-password" /></label>
      <label className="checkbox"><input type="checkbox" checked={isAdmin} onChange={e => setIsAdmin(e.target.checked)} /> Admin</label>
      <ErrorMessage error={action.error} />
    </Dialog>
  )
}
