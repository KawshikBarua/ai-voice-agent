import { forwardRef, useEffect, useId, useRef, useState } from 'react'
import { Navigate, useNavigate } from 'react-router-dom'
import { AnimatePresence, motion } from 'framer-motion'
import { api } from '../api/client'
import { setRemember, useAuthStore } from '../store/auth'
import { Brand } from '../components/ui'

const MIN_PASSWORD = 8
/** How long "Send another" waits, so an impatient second click doesn't spend the hourly allowance. */
const RESEND_SECONDS = 30

const Field = forwardRef(function Field({ id, label, trailing, ...rest }, ref) {
  return (
    <div>
      <label htmlFor={id} className="mb-1.5 block text-sm font-semibold text-ink">
        {label}
      </label>
      <div className="relative">
        <input
          ref={ref}
          id={id}
          /* No `outline-none`: the global :focus-visible ring in index.css is the keyboard cue,
             and the border shift below is the pointer one. */
          className={`h-12 w-full rounded-xl border border-line bg-card px-4 text-md text-ink transition-colors placeholder:text-muted/70 hover:border-muted/50 focus:border-brand ${
            trailing ? 'pr-16' : ''
          }`}
          {...rest}
        />
        {trailing}
      </div>
    </div>
  )
})

function ShowToggle({ shown, onToggle }) {
  return (
    <button
      type="button"
      onClick={onToggle}
      aria-label={shown ? 'Hide password' : 'Show password'}
      className="absolute right-2 top-1/2 -translate-y-1/2 rounded-lg px-2.5 py-1.5 text-sm font-semibold text-ink-soft transition-colors hover:bg-panel hover:text-ink"
    >
      {shown ? 'Hide' : 'Show'}
    </button>
  )
}

function ErrorNote({ id, children }) {
  if (!children) return null
  return (
    <p id={id} role="alert" className="rounded-xl bg-danger-soft px-4 py-2.5 text-base font-medium text-danger">
      {children}
    </p>
  )
}

function SubmitButton({ loading, children, busyLabel }) {
  return (
    <button
      type="submit"
      disabled={loading}
      className="flex h-12 w-full items-center justify-center gap-2 rounded-xl bg-brand-strong text-md font-semibold text-on-brand transition hover:opacity-90 disabled:cursor-progress disabled:opacity-70"
    >
      {loading && (
        <span aria-hidden="true" className="h-4 w-4 animate-spin rounded-full border-2 border-current border-t-transparent" />
      )}
      {loading ? busyLabel : children}
    </button>
  )
}

function TextButton({ children, ...rest }) {
  return (
    <button
      type="button"
      className="rounded-lg px-1 text-sm font-semibold text-brand-strong underline-offset-2 hover:underline disabled:cursor-default disabled:text-muted disabled:no-underline"
      {...rest}
    >
      {children}
    </button>
  )
}

function Heading({ title, children }) {
  return (
    <div className="text-center">
      <Brand size="lg" className="justify-center" />
      <h1 className="mt-7 font-display text-2xl font-semibold text-ink">{title}</h1>
      <p className="mx-auto mt-1.5 max-w-[22rem] text-base text-muted">{children}</p>
    </div>
  )
}

/** The limiter answers 429 with no message of its own, and a request that never reached the
 *  server has no response at all; each gets words that say which it was. */
function messageFor(err, fallback) {
  return (
    err.response?.data?.message
    ?? (err.response?.status === 429
      ? 'Too many attempts. Wait a minute, then try again.'
      : err.response
        ? fallback
        : "Couldn't reach Frontly. Check your connection and try again.")
  )
}

function SignIn({ email, setEmail, rememberMe, setRememberMe, onSignedIn, onMustChange, onForgot, notice }) {
  const [password, setPassword] = useState('')
  const [showPassword, setShowPassword] = useState(false)
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(false)
  // Caps Lock is the commonest reason a correct password is refused, and a masked field hides it.
  const [capsLock, setCapsLock] = useState(false)
  const uid = useId()
  const ids = { email: `${uid}-email`, password: `${uid}-password`, error: `${uid}-error` }

  const submit = async (e) => {
    e.preventDefault()
    setLoading(true)
    setError('')
    try {
      // Set before the call, so the identity the response persists lands in the storage the tick
      // asked for rather than being moved after the fact.
      setRemember(rememberMe)
      // Through the shared client: it carries withCredentials for the httpOnly refresh cookie
      // and seals the body, which matters most here — this is the request with the password in it.
      const { data } = await api.post('/auth/login', { email, password, rememberMe })
      // A temporary password from a reset email signs in only as far as choosing a new one.
      if (data.data?.requiresPasswordChange) onMustChange(data.data)
      else onSignedIn(data.data)
    } catch (err) {
      setError(messageFor(err, "Couldn't sign in. Please try again."))
    } finally {
      setLoading(false)
    }
  }

  return (
    <>
      <Heading title="Sign in to your account">Enter your email and password to continue.</Heading>

      {notice && (
        <p role="status" className="mt-6 rounded-xl bg-brand-soft px-4 py-2.5 text-center text-sm font-medium text-ink">
          {notice}
        </p>
      )}

      <form onSubmit={submit} className="mt-8 space-y-4">
        <Field
          id={ids.email}
          label="Email"
          type="email"
          value={email}
          onChange={(e) => setEmail(e.target.value)}
          placeholder="you@company.com"
          autoComplete="email"
          inputMode="email"
          autoCapitalize="none"
          autoCorrect="off"
          spellCheck={false}
          enterKeyHint="next"
          aria-describedby={error ? ids.error : undefined}
          required
        />

        <Field
          id={ids.password}
          label="Password"
          type={showPassword ? 'text' : 'password'}
          value={password}
          onChange={(e) => setPassword(e.target.value)}
          placeholder={notice ? 'Your temporary password' : 'Your password'}
          autoComplete="current-password"
          enterKeyHint="go"
          onKeyUp={(e) => setCapsLock(e.getModifierState?.('CapsLock') ?? false)}
          onBlur={() => setCapsLock(false)}
          aria-describedby={error ? ids.error : undefined}
          // Arriving from "Check your email", the email is already filled in; the code goes here.
          autoFocus={Boolean(notice && email)}
          required
          trailing={<ShowToggle shown={showPassword} onToggle={() => setShowPassword((v) => !v)} />}
        />

        {capsLock && (
          <p role="status" className="-mt-1 text-sm font-medium text-[var(--color-warn)]">
            Caps Lock is on.
          </p>
        )}

        <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-2">
          <label className="flex w-fit cursor-pointer items-center gap-2 text-base text-ink-soft">
            <input
              type="checkbox"
              className="h-4 w-4 cursor-pointer rounded border-line accent-[var(--color-brand-strong)]"
              checked={rememberMe}
              onChange={(e) => setRememberMe(e.target.checked)}
            />
            Keep me signed in
          </label>
          <TextButton onClick={onForgot}>Forgot password?</TextButton>
        </div>

        <ErrorNote id={ids.error}>{error}</ErrorNote>

        <SubmitButton loading={loading} busyLabel="Signing in…">Sign in</SubmitButton>
      </form>
    </>
  )
}

function Forgot({ email, setEmail, onSent, onBack }) {
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(false)
  const uid = useId()

  const submit = async (e) => {
    e.preventDefault()
    setLoading(true)
    setError('')
    try {
      await api.post('/auth/forgot-password', { email })
      onSent()
    } catch (err) {
      setError(messageFor(err, "Couldn't send the email. Please try again."))
    } finally {
      setLoading(false)
    }
  }

  return (
    <>
      <Heading title="Reset your password">
        Enter the email you sign in with and we&rsquo;ll send you a temporary password.
      </Heading>

      <form onSubmit={submit} className="mt-8 space-y-4">
        <Field
          id={`${uid}-email`}
          label="Email"
          type="email"
          value={email}
          onChange={(e) => setEmail(e.target.value)}
          placeholder="you@company.com"
          autoComplete="email"
          inputMode="email"
          autoCapitalize="none"
          autoCorrect="off"
          spellCheck={false}
          enterKeyHint="send"
          autoFocus
          aria-describedby={error ? `${uid}-error` : undefined}
          required
        />

        <ErrorNote id={`${uid}-error`}>{error}</ErrorNote>

        <SubmitButton loading={loading} busyLabel="Sending…">Email me a temporary password</SubmitButton>
      </form>

      <p className="mt-6 text-center">
        <TextButton onClick={onBack}>Back to sign in</TextButton>
      </p>
    </>
  )
}

function Sent({ email, onContinue }) {
  const [wait, setWait] = useState(RESEND_SECONDS)
  const [resending, setResending] = useState(false)
  const [note, setNote] = useState('')

  useEffect(() => {
    if (wait <= 0) return undefined
    const t = setTimeout(() => setWait((w) => w - 1), 1000)
    return () => clearTimeout(t)
  }, [wait])

  const resend = async () => {
    setResending(true)
    setNote('')
    try {
      await api.post('/auth/forgot-password', { email })
      setNote('Sent again. Use the newest email — earlier codes stop working.')
    } catch (err) {
      setNote(messageFor(err, "Couldn't send it again. Please try in a minute."))
    } finally {
      setResending(false)
      setWait(RESEND_SECONDS)
    }
  }

  return (
    <div className="text-center">
      <Brand size="lg" className="justify-center" />
      <span className="mx-auto mt-7 grid h-14 w-14 place-items-center rounded-2xl bg-brand-soft text-brand-strong">
        <svg aria-hidden="true" viewBox="0 0 24 24" className="h-7 w-7" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round">
          <rect x="3" y="5" width="18" height="14" rx="2.5" />
          <path d="m4 7 8 6 8-6" />
        </svg>
      </span>
      <h1 className="mt-5 font-display text-2xl font-semibold text-ink">Check your email</h1>
      <p className="mx-auto mt-2 max-w-[22rem] text-base leading-relaxed text-ink-soft">
        If <span className="font-semibold text-ink break-all">{email}</span> has an account, a 10-digit temporary
        password is on its way. It works once and expires in 1 hour.
      </p>

      <button
        type="button"
        onClick={onContinue}
        autoFocus
        className="mt-7 flex h-12 w-full items-center justify-center rounded-xl bg-brand-strong text-md font-semibold text-on-brand transition hover:opacity-90"
      >
        Sign in with the temporary password
      </button>

      <p className="mt-5 text-sm text-muted">
        Nothing yet? Check your spam folder, or{' '}
        <TextButton onClick={resend} disabled={wait > 0 || resending}>
          {resending ? 'sending…' : wait > 0 ? `send another in ${wait}s` : 'send another'}
        </TextButton>
      </p>
      {note && (
        <p role="status" className="mt-2 text-sm font-medium text-ink-soft">
          {note}
        </p>
      )}
    </div>
  )
}

function Rule({ ok, children }) {
  return (
    <li className={`flex items-center gap-2 text-sm ${ok ? 'text-ink' : 'text-muted'}`}>
      <span
        aria-hidden="true"
        className={`grid h-4 w-4 place-items-center rounded-full ${ok ? 'bg-brand-strong text-on-brand' : 'border border-line'}`}
      >
        {ok && (
          <svg viewBox="0 0 12 12" className="h-2.5 w-2.5" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
            <path d="m2.5 6.2 2.3 2.3 4.7-4.9" />
          </svg>
        )}
      </span>
      {children}
      <span className="sr-only">{ok ? '(done)' : '(not yet)'}</span>
    </li>
  )
}

function ChangePassword({ change, rememberMe, onSignedIn, onRestart }) {
  const [password, setPassword] = useState('')
  const [confirm, setConfirm] = useState('')
  const [show, setShow] = useState(false)
  const [error, setError] = useState('')
  const [expired, setExpired] = useState(false)
  const [loading, setLoading] = useState(false)
  const confirmRef = useRef(null)
  const uid = useId()

  const longEnough = password.length >= MIN_PASSWORD
  const matches = confirm.length > 0 && password === confirm
  // A complaint about what was typed goes as soon as it is retyped; an expired reset stays said.
  const edit = (set) => (e) => {
    set(e.target.value)
    if (!expired) setError('')
  }
  const firstName = change.user?.fullName?.trim().split(/\s+/)[0]

  const submit = async (e) => {
    e.preventDefault()
    setError('')
    if (!longEnough) return setError(`Use at least ${MIN_PASSWORD} characters.`)
    if (!matches) {
      confirmRef.current?.focus()
      return setError("The two passwords don't match.")
    }
    setLoading(true)
    try {
      const { data } = await api.post('/auth/complete-reset', {
        changeToken: change.changeToken,
        newPassword: password,
        rememberMe,
      })
      onSignedIn(data.data)
    } catch (err) {
      const message = messageFor(err, "Couldn't save your new password. Please try again.")
      setExpired(/expired/i.test(message))
      setError(message)
    } finally {
      setLoading(false)
    }
  }

  return (
    <>
      <Heading title="Choose a new password">
        {firstName ? `Hi ${firstName}, you` : 'You'} signed in with a temporary password. Set your own to finish
        signing in &mdash; the temporary one won&rsquo;t work again.
      </Heading>

      <form onSubmit={submit} className="mt-8 space-y-4">
        {/* Tells a password manager which account the new password belongs to. */}
        <input type="email" name="username" autoComplete="username" value={change.user?.email ?? ''} readOnly hidden />

        <Field
          id={`${uid}-new`}
          label="New password"
          type={show ? 'text' : 'password'}
          value={password}
          onChange={edit(setPassword)}
          placeholder={`At least ${MIN_PASSWORD} characters`}
          autoComplete="new-password"
          enterKeyHint="next"
          maxLength={100}
          autoFocus
          aria-describedby={`${uid}-rules${error ? ` ${uid}-error` : ''}`}
          required
          trailing={<ShowToggle shown={show} onToggle={() => setShow((v) => !v)} />}
        />

        <Field
          id={`${uid}-confirm`}
          ref={confirmRef}
          label="Confirm new password"
          type={show ? 'text' : 'password'}
          value={confirm}
          onChange={edit(setConfirm)}
          placeholder="Type it again"
          autoComplete="new-password"
          enterKeyHint="done"
          maxLength={100}
          aria-describedby={error ? `${uid}-error` : undefined}
          required
        />

        <ul id={`${uid}-rules`} className="space-y-1.5 rounded-xl bg-panel px-4 py-3">
          <Rule ok={longEnough}>At least {MIN_PASSWORD} characters</Rule>
          <Rule ok={matches}>Both passwords match</Rule>
        </ul>

        <ErrorNote id={`${uid}-error`}>{error}</ErrorNote>

        {expired ? (
          <button
            type="button"
            onClick={onRestart}
            className="flex h-12 w-full items-center justify-center rounded-xl bg-brand-strong text-md font-semibold text-on-brand transition hover:opacity-90"
          >
            Get a new temporary password
          </button>
        ) : (
          <SubmitButton loading={loading} busyLabel="Saving…">Save password and sign in</SubmitButton>
        )}
      </form>

      <p className="mt-5 text-center text-sm text-muted">
        For your security this step expires 15 minutes after you signed in.
      </p>
    </>
  )
}

export default function Login() {
  // signin → forgot → sent → signin (with the code) → change → the app
  const [view, setView] = useState('signin')
  const [email, setEmail] = useState('')
  // Ticked by default: most people sign in on their own machine. Clearing it makes the refresh
  // cookie a session cookie, so closing the browser signs out — see AuthController.
  const [rememberMe, setRememberMe] = useState(true)
  const [change, setChange] = useState(null)
  const [notice, setNotice] = useState('')
  const setSession = useAuthStore((s) => s.setSession)
  const signedIn = useAuthStore((s) => Boolean(s.user))
  const navigate = useNavigate()

  const finish = ({ accessToken, user }) => {
    setSession(user, accessToken)
    navigate('/')
  }

  // Someone already signed in who opens /login (a bookmark, the back button) belongs in the app.
  if (signedIn) return <Navigate to="/" replace />

  const go = (next) => {
    setView(next)
    if (next !== 'signin') setNotice('')
  }

  return (
    <div className="grid min-h-dvh place-items-center bg-page px-4 pb-[max(2.5rem,env(safe-area-inset-bottom))] pt-[max(2.5rem,env(safe-area-inset-top))]">
      <div className="w-full max-w-[420px]">
        <motion.main
          initial={{ opacity: 0, y: 8 }}
          animate={{ opacity: 1, y: 0 }}
          transition={{ duration: 0.3, ease: 'easeOut' }}
          /* A still card. It used to scale up and light its border whenever the pointer crossed
             it, which moved the fields under a cursor on its way to them. */
          className="w-full rounded-[24px] border border-line bg-card px-6 py-9 shadow-[0_24px_60px_-28px_rgba(16,24,40,0.3)] sm:px-10"
        >
          <AnimatePresence mode="wait" initial={false}>
            <motion.div
              key={view}
              initial={{ opacity: 0, x: 12 }}
              animate={{ opacity: 1, x: 0 }}
              exit={{ opacity: 0, x: -12 }}
              transition={{ duration: 0.18, ease: 'easeOut' }}
            >
              {view === 'signin' && (
                <SignIn
                  email={email}
                  setEmail={setEmail}
                  rememberMe={rememberMe}
                  setRememberMe={setRememberMe}
                  notice={notice}
                  onSignedIn={finish}
                  onMustChange={(data) => {
                    setChange(data)
                    go('change')
                  }}
                  onForgot={() => go('forgot')}
                />
              )}
              {view === 'forgot' && <Forgot email={email} setEmail={setEmail} onSent={() => go('sent')} onBack={() => go('signin')} />}
              {view === 'sent' && (
                <Sent
                  email={email}
                  onContinue={() => {
                    setNotice('Enter the 10-digit temporary password from the email.')
                    setView('signin')
                  }}
                />
              )}
              {view === 'change' && change && (
                <ChangePassword
                  change={change}
                  rememberMe={rememberMe}
                  onSignedIn={finish}
                  onRestart={() => {
                    setChange(null)
                    go('forgot')
                  }}
                />
              )}
            </motion.div>
          </AnimatePresence>
        </motion.main>

        <p className="mt-6 text-center text-sm text-muted">
          New to Frontly?{' '}
          <a href="https://frontly.org/#demo" className="font-semibold text-brand-strong underline-offset-2 hover:underline">
            Request a demo
          </a>
        </p>
      </div>
    </div>
  )
}
