import { lazy } from 'react'
import { BrowserRouter, Routes, Route, Navigate, useLocation } from 'react-router-dom'
import { AuthProvider, useAuth } from './hooks/useAuth'
import AppLayout from './layouts/AppLayout'
import DialogProvider from './components/ui/DialogProvider'
import { Loading } from './components/ui/Feedback'
import Login from './pages/Login'

// Each page is its own chunk, loaded when first opened.
const Folders = lazy(() => import('./pages/Folders'))
const Devices = lazy(() => import('./pages/Devices'))
const ApproveDevice = lazy(() => import('./pages/ApproveDevice'))
const Storage = lazy(() => import('./pages/Storage'))
const Alerts = lazy(() => import('./pages/Alerts'))
const Account = lazy(() => import('./pages/Account'))
const AdminUsers = lazy(() => import('./pages/AdminUsers'))
const Log = lazy(() => import('./pages/Log'))

function ProtectedRoutes() {
  const { user, loading } = useAuth()
  const location = useLocation()
  if (loading) return <Loading />
  if (!user) {
    // Come back here after signing in (e.g. the approval link a CLI device printed).
    const next = encodeURIComponent(location.pathname + location.search)
    return <Navigate to={`/login?next=${next}`} replace />
  }
  return (
    <Routes>
      <Route element={<AppLayout />}>
        <Route path="/folders" element={<Folders />} />
        <Route path="/devices" element={<Devices />} />
        <Route path="/devices/approve" element={<ApproveDevice />} />
        <Route path="/storage" element={<Storage />} />
        <Route path="/alerts" element={<Alerts />} />
        <Route path="/log" element={<Log key="mine" mine />} />
        <Route path="/account" element={<Account />} />
        {user.isAdmin && <Route path="/admin/users" element={<AdminUsers />} />}
        {user.isAdmin && <Route path="/admin/log" element={<Log key="server" />} />}
        <Route path="*" element={<Navigate to="/folders" replace />} />
      </Route>
    </Routes>
  )
}

export default function App() {
  return (
    <BrowserRouter>
      <AuthProvider>
        <DialogProvider>
          <Routes>
            <Route path="/login" element={<Login />} />
            <Route path="/*" element={<ProtectedRoutes />} />
          </Routes>
        </DialogProvider>
      </AuthProvider>
    </BrowserRouter>
  )
}
