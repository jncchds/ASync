import { BrowserRouter, Routes, Route, Navigate, useLocation } from 'react-router-dom'
import { AuthProvider, useAuth } from './hooks/useAuth'
import AppLayout from './layouts/AppLayout'
import DialogProvider from './components/ui/DialogProvider'
import { Loading } from './components/ui/Feedback'
import Login from './pages/Login'
import Devices from './pages/Devices'
import ApproveDevice from './pages/ApproveDevice'
import AdminUsers from './pages/AdminUsers'
import Storage from './pages/Storage'
import Folders from './pages/Folders'
import Alerts from './pages/Alerts'
import Account from './pages/Account'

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
        <Route path="/account" element={<Account />} />
        {user.isAdmin && <Route path="/admin/users" element={<AdminUsers />} />}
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
