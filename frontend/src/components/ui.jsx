import { useEffect, useState } from 'react'
import { motion } from 'framer-motion'
import { Link } from 'react-router-dom'

/**
 * The mark with the name set in type beside it. The combined logo.png carries its wordmark at
 * about a third of the mark's height, which at sidebar size is under 9px and unreadable; live
 * text holds its size and follows the theme.
 */
export function Brand({ className = '', size = 'md' }) {
  const s = size === 'lg' ? ['h-10 w-10', 'text-2xl'] : ['h-8 w-8', 'text-lg']
  return (
    <span className={`flex shrink-0 items-center gap-2 ${className}`}>
      <img src="/logo-mark.png" alt="" className={`${s[0]} object-contain`} />
      <span className={`font-display ${s[1]} font-semibold tracking-[-0.02em] text-ink`}>Frontly</span>
    </span>
  )
}

export function Card({ children, className = '', ...rest }) {
  return (
    <motion.section
      initial={{ opacity: 0, y: 10 }}
      animate={{ opacity: 1, y: 0 }}
      transition={{ duration: 0.35, ease: 'easeOut' }}
      className={`rounded-card bg-card p-4 shadow-sm sm:p-5 ${className}`}
      {...rest}
    >
      {children}
    </motion.section>
  )
}

/** Title and its controls sit side by side while both fit; once the title is squeezed
 *  below ~10rem the controls drop to their own line instead of overlapping it. */
export function CardTitle({ title, subtitle, action }) {
  return (
    <div className="mb-4 flex flex-wrap items-start justify-between gap-x-3 gap-y-2.5">
      <div className="min-w-[10rem] flex-1">
        <h2 className="font-display text-lg font-semibold tracking-[-0.01em]">{title}</h2>
        {subtitle && <p className="mt-0.5 text-xs text-muted">{subtitle}</p>}
      </div>
      {action}
    </div>
  )
}

/**
 * The bar at the top of a page: title on the left, its one primary action on the right.
 *
 * Held on a single line at every width. Letting it wrap put a full-bleed button underneath the
 * title on a phone, which reads as a banner rather than a control and pushes the actual content
 * off the first screen. The title truncates instead — a page title is the one piece of text on
 * screen the reader already knows.
 */
export function PageHeader({ title, action, className = '' }) {
  return (
    <div className={`mb-4 flex items-center justify-between gap-3 sm:mb-6 ${className}`}>
      <h1 className="min-w-0 flex-1 truncate font-display text-xl font-semibold tracking-[-0.01em] sm:text-2xl">
        {title}
      </h1>
      {action && <div className="shrink-0">{action}</div>}
    </div>
  )
}

/** Sizing for a control that sits in a PageHeader or a list row: thumb-sized on a phone without
 *  crowding out the title, and back to the normal button size from sm. */
export const compactAction = '!px-3 !py-2 !text-xs sm:!px-4 sm:!text-sm'

export function PillButton({ children, variant = 'dark', className = '', ...rest }) {
  const styles = {
    // The brand fill, for the one action a screen is really about. It uses brand-strong
    // rather than the logo hue itself: #0097b2 under white text is 3.46:1, which is fine
    // for an icon or a border but not for a button label.
    primary: 'bg-brand-strong text-on-brand hover:opacity-90 disabled:opacity-50',
    // text-on-ink, not text-white: ink inverts at night, so a literal white would disappear.
    dark: 'bg-ink text-on-ink hover:opacity-90 disabled:opacity-50',
    light: 'bg-panel text-ink hover:bg-line disabled:opacity-50',
    outline: 'border border-line bg-card text-ink hover:bg-panel disabled:opacity-50',
  }
  return (
    <button
      className={`inline-flex items-center justify-center gap-2 rounded-pill px-4 py-2 text-sm font-semibold transition active:scale-[0.97] ${styles[variant]} ${className}`}
      {...rest}
    >
      {children}
    </button>
  )
}

/**
 * A destructive action that takes two taps.
 *
 * Remove and Delete used to act on the first touch, with nothing to undo them — and on a phone
 * they sit a thumb's width from Edit. The first tap arms the button and changes its words; the
 * second, within four seconds, does it. Looking away or tapping elsewhere disarms it. It stays
 * in the row rather than opening a dialog, so a list can be pruned quickly on purpose but not
 * by accident.
 */
export function DangerButton({ onConfirm, children = 'Remove', confirmLabel = 'Tap again to confirm', disabled, className = '' }) {
  const [armed, setArmed] = useState(false)

  useEffect(() => {
    if (!armed) return undefined
    const timer = setTimeout(() => setArmed(false), 4000)
    return () => clearTimeout(timer)
  }, [armed])

  return (
    <button
      type="button"
      disabled={disabled}
      onBlur={() => setArmed(false)}
      onClick={() => { if (armed) { setArmed(false); onConfirm() } else setArmed(true) }}
      className={`shrink-0 rounded-pill px-3 py-1 text-xs font-semibold transition active:scale-[0.97] disabled:opacity-50 ${
        armed ? 'bg-danger text-card' : 'text-danger hover:bg-danger-soft'
      } ${className}`}
    >
      <span aria-live="polite">{armed ? confirmLabel : children}</span>
    </button>
  )
}

export function Chip({ children, tone = 'mint' }) {
  const tones = {
    mint: 'bg-mint text-ink',
    lavender: 'bg-lavender text-ink',
    cream: 'bg-cream text-ink',
    dark: 'bg-ink text-on-ink',
    red: 'bg-danger-soft text-danger',
  }
  return (
    <span className={`inline-flex items-center rounded-pill px-3 py-1 text-xs font-semibold ${tones[tone]}`}>
      {children}
    </span>
  )
}

/**
 * Initials avatar. Takes the first letter of the first and last word, so "John Doe" reads
 * JD and a single-word name still gets one letter rather than an empty circle.
 */
export function initialsOf(name) {
  const words = (name ?? '').trim().split(/\s+/).filter(Boolean)
  if (words.length === 0) return '?'
  const letters = words.length === 1 ? [words[0][0]] : [words[0][0], words[words.length - 1][0]]
  return letters.join('').toUpperCase()
}

export function Avatar({ name = '?', tone = 'lavender', size = 'md', className = '' }) {
  const tones = { lavender: 'bg-lavender', mint: 'bg-mint', cream: 'bg-cream', ink: 'bg-ink text-on-ink' }
  const sizes = {
    sm: 'h-8 w-8 text-xs',
    md: 'h-10 w-10 text-sm',
    lg: 'h-16 w-16 text-xl',
    xl: 'h-20 w-20 text-2xl',
  }
  return (
    <span
      aria-hidden="true"
      className={`grid shrink-0 place-items-center rounded-full font-bold tracking-wide ${tones[tone]} ${sizes[size]} ${className}`}
    >
      {initialsOf(name)}
    </span>
  )
}

/** Segmented control — the time-range switch above a chart. */
export function Segmented({ value, onChange, options, size = 'md' }) {
  const pad = size === 'sm' ? 'px-2.5 py-1 text-xs' : 'px-3 py-1.5 text-xs'
  return (
    <div role="tablist" className="inline-flex shrink-0 gap-0.5 rounded-pill bg-panel p-0.5">
      {options.map((o) => (
        <button
          key={o.value}
          role="tab"
          aria-selected={value === o.value}
          onClick={() => onChange(o.value)}
          className={`rounded-pill font-semibold transition active:scale-[0.97] ${pad} ${
            value === o.value ? 'bg-card text-ink shadow-sm' : 'text-muted hover:text-ink-soft'
          }`}
        >
          {o.label}
        </button>
      ))}
    </div>
  )
}

/**
 * Signed change against a named period. `goodWhenUp` flips the colouring for measures
 * where a rise is bad (missed calls), and the arrow repeats the sign so direction is
 * never carried by colour alone.
 */
export function Delta({ value, since, goodWhenUp = true }) {
  if (value == null) {
    return <span className="text-xs text-muted">{since ? `No ${since} to compare` : 'No comparison'}</span>
  }
  const flat = Math.abs(value) < 0.05
  const up = value > 0
  const good = flat ? null : up === goodWhenUp
  const tone = good == null ? 'text-muted' : good ? 'text-[var(--color-good)]' : 'text-[var(--color-crit)]'
  const text = `${up ? '+' : ''}${value.toFixed(Math.abs(value) >= 10 ? 0 : 1)}%`
  return (
    <span className={`inline-flex items-center gap-1 text-xs font-semibold ${tone}`}>
      <span aria-hidden="true">{flat ? '→' : up ? '↑' : '↓'}</span>
      <span className="tabular-nums">{flat ? '0%' : text}</span>
      {since && <span className="font-medium text-muted">{since}</span>}
    </span>
  )
}

/** Small inline icons, drawn in the same stroke as the sidebar set. They replace emoji, which
 *  render as a different picture on every operating system and ignore the theme's colours. */
const GLYPHS = {
  pin: ['M12 21s-7-5.6-7-11a7 7 0 0 1 14 0c0 5.4-7 11-7 11z', 'M12 12.5a2.5 2.5 0 1 0 0-5 2.5 2.5 0 0 0 0 5z'],
  warning: ['M10.3 3.9 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0z', 'M12 9v4', 'M12 17h.01'],
  phone: ['M22 16.9v3a2 2 0 0 1-2.2 2 19.8 19.8 0 0 1-8.6-3 19.5 19.5 0 0 1-6-6 19.8 19.8 0 0 1-3-8.7A2 2 0 0 1 4.1 2h3a2 2 0 0 1 2 1.7c.13.96.36 1.9.7 2.8a2 2 0 0 1-.45 2.1L8.1 9.9a16 16 0 0 0 6 6l1.3-1.3a2 2 0 0 1 2.1-.45c.9.34 1.84.57 2.8.7A2 2 0 0 1 22 16.9z'],
  book: ['M4 19.5A2.5 2.5 0 0 1 6.5 17H20', 'M6.5 2H20v20H6.5A2.5 2.5 0 0 1 4 19.5v-15A2.5 2.5 0 0 1 6.5 2z'],
  repeat: ['M17 2l4 4-4 4', 'M3 11V9a4 4 0 0 1 4-4h14', 'M7 22l-4-4 4-4', 'M21 13v2a4 4 0 0 1-4 4H3'],
}

export function Glyph({ name, className = 'h-3.5 w-3.5' }) {
  return (
    <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round"
      strokeLinejoin="round" aria-hidden="true" className={`inline-block shrink-0 ${className}`}>
      {GLYPHS[name].map((d) => <path key={d} d={d} />)}
    </svg>
  )
}

/**
 * A headline figure: label, number, unit, and a line of context under it. `featured` is the dark
 * tile a row leads with; `to` makes the whole tile a link. Shared by the Dashboard, Appointments
 * and Catalogue, so a number reads the same wherever it appears.
 */
export function StatTile({ label, value, unit, footnote, delta, featured, to, children }) {
  const body = (
    <div className={`flex h-full min-w-0 flex-col rounded-card p-3.5 shadow-sm transition sm:p-5 ${
      featured ? 'bg-ink text-on-ink' : 'bg-card hover:shadow-md'
    }`}>
      <div className="flex items-start justify-between gap-2">
        <p className={`text-xs font-medium ${featured ? 'opacity-70' : 'text-muted'}`}>{label}</p>
        {to && (
          <span aria-hidden="true" className={`grid h-6 w-6 shrink-0 place-items-center rounded-full text-xs ${
            featured ? 'bg-on-ink/15' : 'bg-panel text-ink-soft'
          }`}>↗</span>
        )}
      </div>
      <p className="mt-2 flex flex-wrap items-baseline gap-x-1.5">
        <span className="text-2xl font-bold leading-none sm:text-3xl">{value}</span>
        {unit && <span className={`text-sm font-medium ${featured ? 'opacity-70' : 'text-muted'}`}>{unit}</span>}
      </p>
      <div className="mt-3 flex-1">{children}</div>
      <div className="mt-3 min-h-[18px]">
        {delta !== undefined ? delta : (
          <p className={`text-xs ${featured ? 'opacity-70' : 'text-muted'}`}>{footnote}</p>
        )}
      </div>
    </div>
  )
  return to ? <Link to={to} className="block h-full">{body}</Link> : body
}

export function EmptyState({ message }) {
  return (
    <div className="grid place-items-center rounded-2xl bg-panel py-10 text-center">
      <p className="text-sm text-muted">{message}</p>
    </div>
  )
}

/** Cell classes for the data tables (Customers, Calls). The table itself is border-separate so
 *  the sticky header keeps its bottom rule while the rows scroll beneath it. */
export const tableHead = 'border-b border-line px-4 py-3 text-xs font-semibold uppercase tracking-wide text-muted'
export const tableCell = 'border-b border-line/70 px-4 py-3'

/** The scrolling box a data table sits in: the header row sticks to its top and only the rows move. */
export const tableScroller = 'max-h-[calc(100dvh-15rem)] min-h-64 overflow-y-auto rounded-2xl border border-line'

export function Chevron({ open }) {
  return (
    <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" aria-hidden="true"
      className={`h-4 w-4 text-muted transition-transform duration-200 ${open ? 'rotate-180' : ''}`}>
      <path d="M6 9l6 6 6-6" />
    </svg>
  )
}

export function statusTone(status) {
  switch (status) {
    case 'Confirmed':
    case 'Completed':
    case 'Paid':
      return 'mint'
    case 'Scheduled':
    case 'Unpaid':
      return 'cream'
    case 'Cancelled':
    case 'Missed':
      return 'red'
    default:
      return 'lavender'
  }
}
