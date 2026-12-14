import { Suspense } from 'react'
import { Outlet, useNavigate } from 'react-router-dom'
import { authLogout, getAlertIncidents } from '../api'
import Sidebar, { SidebarBtn, SidebarDivider, SidebarLink } from '../components/Sidebar'
import { Loading } from '../components/ui/Feedback'
import { StatusPill } from '../components/ui/StatusPill'
import { useAuth } from '../hooks/useAuth'
import { useResource } from '../hooks/useResource'

export default function AppLayout() {
  const { user, serverWarnings } = useAuth()
  const navigate = useNavigate()
  // Open problems (resolved within the last 0 days = none): their one count outside the Alerts page.
  const incidents = useResource(() => getAlertIncidents(0), ['alerts.changed'])
  const problems = incidents.data?.filter(i => !i.resolvedAt).length ?? 0

  const signOut = async () => {
    await authLogout()
    navigate('/login')
  }

  return (
    <div className="app-layout">
      <Sidebar bottomChildren={
        <>
          <div className="sidebar-user hide-when-collapsed" title={user?.username}>
            <span className="s-user-name">{user?.displayName}</span>
            {user?.isAdmin && <StatusPill tone="accent">admin</StatusPill>}
          </div>
          <SidebarLink to="/account" icon="👤" label="Account" />
          <SidebarBtn icon="🚪" label="Sign out" title={`Sign out (${user?.username ?? '…'})`} onClick={signOut} />
        </>
      }>
        <SidebarLink to="/folders" icon="📁" label="Folders" />
        <SidebarLink to="/devices" icon="💻" label="Devices" />
        <SidebarLink to="/storage" icon="🗄️" label="Storage" />
        <SidebarLink to="/alerts" icon="🔔" label="Alerts" count={problems} />
        <SidebarLink to="/log" icon="📜" label="Log" />
        {user?.isAdmin && (
          <>
            <SidebarDivider />
            <SidebarLink to="/admin/users" icon="👥" label="Users" />
            <SidebarLink to="/admin/log" icon="🖥️" label="Server log" />
          </>
        )}
      </Sidebar>
      <main className="app-main">
        {serverWarnings.map(w => <div key={w} className="banner warning">{w}</div>)}
        <div className="page">
          <Suspense fallback={<Loading />}><Outlet /></Suspense>
        </div>
      </main>
    </div>
  )
}
