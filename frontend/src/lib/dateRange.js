/**
 * Day ranges for the list filters, as 'yyyy-MM-dd' strings on the business's own calendar.
 *
 * "Today" is the business's today, not the browser's: someone in Dhaka looking at a New York
 * business at 9 am their time is looking at yesterday evening there. The API takes the same
 * strings and turns them into that business's midnight-to-midnight, so the two agree.
 */

export const DATE_PRESETS = [
  { id: 'all', label: 'Any time' },
  { id: 'today', label: 'Today' },
  { id: 'yesterday', label: 'Yesterday' },
  { id: '7d', label: 'Last 7 days' },
  { id: '30d', label: 'Last 30 days' },
  { id: 'month', label: 'This month' },
  { id: 'lastMonth', label: 'Last month' },
  { id: 'custom', label: 'Custom range' },
]

const isDay = (value) => /^\d{4}-\d{2}-\d{2}$/.test(value ?? '')

/** Today on the business's clock. en-CA is the locale whose short date is yyyy-MM-dd. */
export function todayIn(timeZone) {
  const options = { year: 'numeric', month: '2-digit', day: '2-digit' }
  try {
    return new Intl.DateTimeFormat('en-CA', { ...options, timeZone }).format(new Date())
  } catch {
    // An unknown zone id falls back to the browser's clock rather than breaking the page.
    return new Intl.DateTimeFormat('en-CA', options).format(new Date())
  }
}

/** Calendar arithmetic on a day string, done in UTC so no clock change can move it. */
export function addDays(day, count) {
  const d = new Date(`${day}T00:00:00Z`)
  d.setUTCDate(d.getUTCDate() + count)
  return d.toISOString().slice(0, 10)
}

const monthStart = (day) => `${day.slice(0, 7)}-01`

/**
 * The days a preset covers, both ends included. `from`/`to` are only read for 'custom', and either
 * may be left empty to leave that end open. A range typed backwards is turned round rather than
 * refused — what the person meant is not in doubt.
 */
export function resolveRange(preset, from, to, timeZone) {
  const today = todayIn(timeZone)
  switch (preset) {
    case 'today': return { from: today, to: today }
    case 'yesterday': return { from: addDays(today, -1), to: addDays(today, -1) }
    case '7d': return { from: addDays(today, -6), to: today }
    case '30d': return { from: addDays(today, -29), to: today }
    case 'month': return { from: monthStart(today), to: today }
    case 'lastMonth': {
      const end = addDays(monthStart(today), -1)
      return { from: monthStart(end), to: end }
    }
    case 'custom': {
      const a = isDay(from) ? from : undefined
      const b = isDay(to) ? to : undefined
      return a && b && a > b ? { from: b, to: a } : { from: a, to: b }
    }
    default: return { from: undefined, to: undefined }
  }
}

/** "1 Nov – 28 Nov 2026", "since 1 Nov 2026", "until 28 Nov 2026" or "28 Nov 2026". */
export function describeRange({ from, to }) {
  const fmt = (day, withYear) => new Date(`${day}T00:00:00Z`).toLocaleDateString(undefined, {
    timeZone: 'UTC', day: 'numeric', month: 'short', ...(withYear ? { year: 'numeric' } : {}),
  })
  if (from && to) {
    if (from === to) return fmt(from, true)
    return `${fmt(from, from.slice(0, 4) !== to.slice(0, 4))} – ${fmt(to, true)}`
  }
  if (from) return `since ${fmt(from, true)}`
  if (to) return `until ${fmt(to, true)}`
  return ''
}
