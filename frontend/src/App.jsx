import { Component, Suspense, lazy, useEffect } from 'react'
import { Navigate, Route, Routes } from 'react-router-dom'
import { useAuthStore } from './store/auth'
import { watchSystemTheme } from './store/theme'
import { requestRefresh } from './api/client'
import AppLayout from './components/AppLayout'
import Login from './pages/Login'

// One chunk per page. The sign-in screen used to download every page and the chart code with it;
// now a page's code arrives when its route is first opened.
const Dashboard = lazy(() => import('./pages/Dashboard'))
const Appointments = lazy(() => import('./pages/Appointments'))
const CalendarPage = lazy(() => import('./pages/CalendarPage'))
const Customers = lazy(() => import('./pages/Customers'))
const Calls = lazy(() => import('./pages/Calls'))
const KnowledgeBase = lazy(() => import('./pages/KnowledgeBase'))
const Catalogue = lazy(() => import('./pages/Catalogue'))
const Billing = lazy(() => import('./pages/Billing'))
const Settings = lazy(() => import('./pages/Settings'))

const PageFallback = () => (
  <p role="status" className="py-16 text-center text-sm text-muted">Loading…</p>
)

/**
 * Catches a render error in one page so the sidebar stays usable. Without it a single thrown
 * error unmounts the whole tree and leaves a blank window with no way to navigate away.
 * Keyed by route in <Page>, so moving to another page clears it.
 */
class PageBoundary extends Component {
  state = { failed: false }
  static getDerivedStateFromError() { return { failed: true } }
  componentDidCatch(error) { console.error('[page]', error) }
  render() {
    if (!this.state.failed) return this.props.children
    return (
      <div role="alert" className="mx-auto mt-16 max-w-md rounded-card bg-card p-6 text-center shadow-sm">
        <h1 className="font-display text-lg font-semibold">This page could not be shown</h1>
        <p className="mt-2 text-sm text-ink-soft">
          Something went wrong while drawing it. Your data has not been changed.
        </p>
        <button
          onClick={() => window.location.reload()}
          className="mt-5 rounded-pill bg-ink px-4 py-2 text-sm font-semibold text-on-ink transition hover:opacity-90"
        >
          Reload the page
        </button>
      </div>
    )
  }
}

const Page = ({ name, children }) => (
  <PageBoundary key={name}>
    <Suspense fallback={<PageFallback />}>{children}</Suspense>
  </PageBoundary>
)

function RequireAuth({ children }) {
  const user = useAuthStore((s) => s.user)
  return user ? children : <Navigate to="/login" replace />
}

/**
 * The access token lives in memory, so a page reload starts without one. The refresh cookie
 * survives, so exchange it for a fresh access token before rendering — otherwise a returning
 * user would briefly appear signed in with every request failing.
 */
function useSessionBootstrap() {
  const { setSession, setReady, logout } = useAuthStore.getState()

  useEffect(() => {
    let cancelled = false
    requestRefresh()
      .then(({ data }) => { if (!cancelled) setSession(data.data.user, data.data.accessToken) })
      .catch(() => { if (!cancelled) logout() })
      .finally(() => { if (!cancelled) setReady(true) })
    return () => { cancelled = true }
  }, [setSession, setReady, logout])
}

export default function App() {
  useSessionBootstrap()
  const ready = useAuthStore((s) => s.ready)

  // index.html paints the stored theme before first render; this only keeps the "System"
  // choice in step if the device flips to dark while the app is open.
  useEffect(watchSystemTheme, [])

  if (!ready) {
    return (
      <div className="grid min-h-screen place-items-center">
        <p className="text-sm text-muted">Loading…</p>
      </div>
    )
  }

  return (
    <Routes>
      <Route path="/login" element={<Login />} />
      <Route
        path="/"
        element={
          <RequireAuth>
            <AppLayout />
          </RequireAuth>
        }
      >
        <Route index element={<Page name="dashboard"><Dashboard /></Page>} />
        <Route path="calendar" element={<Page name="calendar"><CalendarPage /></Page>} />
        <Route path="appointments" element={<Page name="appointments"><Appointments /></Page>} />
        <Route path="customers" element={<Page name="customers"><Customers /></Page>} />
        <Route path="calls" element={<Page name="calls"><Calls /></Page>} />
        <Route path="catalogue" element={<Page name="catalogue"><Catalogue /></Page>} />
        <Route path="knowledge-base" element={<Page name="knowledge-base"><KnowledgeBase /></Page>} />
        <Route path="billing" element={<Page name="billing"><Billing /></Page>} />
        <Route path="settings" element={<Page name="settings"><Settings /></Page>} />
      </Route>
      <Route path="*" element={<Navigate to="/" replace />} />
    </Routes>
  )
}
