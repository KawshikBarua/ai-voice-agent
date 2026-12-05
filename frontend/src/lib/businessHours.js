/**
 * The business's weekly opening hours, read from and written back to BusinessHoursJson.
 *
 * Shared by Settings, which edits them, and the Calendar, which shades the hours the business is
 * closed. Both have to read the JSON the same way the server does, or the owner would see one
 * schedule while the AI booked callers into another.
 */

/** Sunday-first, matching BusinessHours.DayKeys on the server. */
const DAY_KEYS = ['sun', 'mon', 'tue', 'wed', 'thu', 'fri', 'sat']

/** Monday-first, the order a business states its hours in. */
const WEEK = [
  { key: 'mon', label: 'Monday' },
  { key: 'tue', label: 'Tuesday' },
  { key: 'wed', label: 'Wednesday' },
  { key: 'thu', label: 'Thursday' },
  { key: 'fri', label: 'Friday' },
  { key: 'sat', label: 'Saturday' },
  { key: 'sun', label: 'Sunday' },
]

const DEFAULT_START = '09:00'
const DEFAULT_END = '17:00'

/** Matches a stored key — a single day ('mon') or a range ('mon-fri', or wrapped 'fri-mon'). */
function keyCoversDay(storedKey, dayKey) {
  const key = storedKey.trim().toLowerCase()
  if (key === dayKey) return true
  const ends = key.split('-')
  if (ends.length !== 2) return false
  const a = DAY_KEYS.indexOf(ends[0].trim())
  const b = DAY_KEYS.indexOf(ends[1].trim())
  const d = DAY_KEYS.indexOf(dayKey)
  if (a < 0 || b < 0 || d < 0) return false
  return a <= b ? d >= a && d <= b : d >= a || d <= b
}

const isClockTime = (value) => /^\d{2}:\d{2}$/.test(value)

/**
 * Reads BusinessHoursJson exactly the way BusinessHours.For does on the server
 * (backend/AiReceptionist.Api/Common/TenantTime.cs): no config at all means 09:00–17:00 every
 * day, but a config that omits a day means that day is closed. Returns seven rows, Monday first:
 * { key, label, open, start, end }.
 */
export function parseBusinessHours(json) {
  let config = null
  if (json) {
    try {
      const parsed = JSON.parse(json)
      if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) config = parsed
    } catch {
      config = null // unreadable config falls back to the same default the server uses
    }
  }

  return WEEK.map((day) => {
    const base = { ...day, start: DEFAULT_START, end: DEFAULT_END }
    if (!config) return { ...base, open: true }

    const entry = Object.entries(config).find(([key]) => keyCoversDay(key, day.key))
    if (!entry) return { ...base, open: false }

    const value = String(entry[1] ?? '').trim()
    if (!value || value.toLowerCase() === 'closed') return { ...base, open: false }

    const [start, end] = value.split('-').map((part) => part?.trim() ?? '')
    return isClockTime(start) && isClockTime(end) && end > start
      ? { ...base, open: true, start, end }
      : { ...base, open: true }
  })
}

/** Always writes all seven single-day keys, so a round-trip through the editor is stable. */
export const serializeBusinessHours = (rows) =>
  JSON.stringify(Object.fromEntries(
    rows.map((row) => [row.key, row.open ? `${row.start}-${row.end}` : 'closed']),
  ))

export const invalidHourRows = (rows) =>
  rows.filter((row) => row.open && !(isClockTime(row.start) && isClockTime(row.end) && row.end > row.start))
