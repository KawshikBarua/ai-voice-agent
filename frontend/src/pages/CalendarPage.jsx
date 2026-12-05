import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import { keepPreviousData, useQuery } from '@tanstack/react-query'
import { AnimatePresence, motion } from 'framer-motion'
import { api, unwrap } from '../api/client'
import { Card, Glyph, PillButton, Segmented, compactAction } from '../components/ui'
import { BookingActions, BookingChips, useBookingAction } from '../components/booking'
import { formatInZone, moneyExact, parseUtc, zonedParts, zonedToUtc } from '../lib/format'
import { addDays, todayIn } from '../lib/dateRange'
import { useBusinessTimeZone } from '../lib/businessTime'
import { parseBusinessHours } from '../lib/businessHours'
import { useMediaQuery } from '../lib/hooks'

/*
 * The calendar: the business's diary as a time grid.
 *
 * Day and Week lay bookings out against the clock, so a gap in the afternoon or two jobs at the
 * same hour can be seen rather than worked out from a list. Month is the overview, and a tap on
 * any day opens it in Day. Every date and time here is on the business's clock, not the
 * browser's — what the caller was told on the phone.
 */

/* ------------------------------------------------------------------ constants */

/** Pixels per hour in the Day and Week grids. */
const HOUR = 56
const DAY_MIN = 24 * 60
/** The shortest a booking is drawn, in minutes. A 15-minute job drawn to scale is a sliver with no
 *  room for its name, so it is drawn — and laid out — as half an hour, and the booking after it
 *  moves aside rather than being drawn over it. */
const MIN_DRAWN = 30
/** Team hues defined in index.css (--color-cal-1 … 6). */
const PALETTE_SIZE = 6
const GUTTER = '4rem'
const GUTTER_PX = 64
/** Narrowest a Week column gets. Below it the grid scrolls sideways instead of squeezing every
 *  booking down to a coloured sliver — which is what a phone in Week view does. */
const MIN_COLUMN = '5.75rem'
/** Bookings listed in a Month cell before the rest fold into "+N more". */
const MONTH_CELL_MAX = 3
/** The API's largest page. A busy month holds more, so a range is fetched page by page. */
const PAGE_SIZE = 100

const VIEWS = [
  { value: 'day', label: 'Day' },
  { value: 'week', label: 'Week' },
  { value: 'month', label: 'Month' },
]
const PHONE = '(max-width: 639px)'
const EMPTY = []

/* -------------------------------------------------------------- day arithmetic */
// Days are 'yyyy-MM-dd' strings on the business's calendar, compared as strings and moved with
// addDays, which works in UTC so no clock change can shift a date.

const pad = (n) => String(n).padStart(2, '0')
const noonOf = (day) => new Date(`${day}T12:00:00Z`)
const isDay = (v) => /^\d{4}-\d{2}-\d{2}$/.test(v ?? '') && !Number.isNaN(noonOf(v).getTime())
/** Monday 0 … Sunday 6. */
const weekdayIndex = (day) => (noonOf(day).getUTCDay() + 6) % 7
const mondayOf = (day) => addDays(day, -weekdayIndex(day))
const firstOfMonth = (day) => `${day.slice(0, 7)}-01`
const dayNumber = (day) => Number(day.slice(8))

function addMonths(day, count) {
  const d = noonOf(firstOfMonth(day))
  d.setUTCMonth(d.getUTCMonth() + count)
  return d.toISOString().slice(0, 10)
}

function daysBetween(start, end) {
  const out = []
  for (let d = start; d <= end; d = addDays(d, 1)) out.push(d)
  return out
}

/** A calendar day as words, e.g. fmtDay(d, { weekday: 'short' }). The day is a date, not a
 *  moment, so it is formatted in UTC where its noon can never fall on another date. */
const fmtDay = (day, options) => noonOf(day).toLocaleDateString(undefined, { ...options, timeZone: 'UTC' })

/** The business-local day a moment falls on. */
function dayOf(value, timeZone) {
  const p = zonedParts(value, timeZone)
  return p ? `${p.year}-${pad(p.month)}-${pad(p.day)}` : null
}

const minuteOfDay = (value, timeZone) => {
  const p = zonedParts(value, timeZone)
  return p ? p.hour * 60 + p.minute : 0
}

const toMinutes = (clock) => {
  const [h, m] = clock.split(':').map(Number)
  return h * 60 + m
}

const hourLabel = (h) =>
  new Date(Date.UTC(2020, 0, 1, h)).toLocaleTimeString(undefined, { hour: 'numeric', timeZone: 'UTC' })

/** "EST", "GMT+6": the business's zone, written in the grid's corner so nobody has to wonder whose
 *  clock the hours are on. */
function zoneLabel(timeZone) {
  try {
    return new Intl.DateTimeFormat('en-US', { timeZone, timeZoneName: 'short' })
      .formatToParts(new Date()).find((p) => p.type === 'timeZoneName')?.value ?? ''
  } catch {
    return ''
  }
}

/**
 * The days a view draws. Week is Monday to Sunday. Month is whole weeks, so its first and last rows
 * carry a few days of the months either side. Day loads the whole week around it, so the strip of
 * days above the grid can show which are busy and moving between them needs no new request.
 */
function visibleRange(view, anchor) {
  if (view === 'month') {
    const first = firstOfMonth(anchor)
    const last = addDays(addMonths(first, 1), -1)
    return { start: mondayOf(first), end: addDays(mondayOf(last), 6) }
  }
  const start = mondayOf(anchor)
  return { start, end: addDays(start, 6) }
}

function rangeLabel(view, anchor, days) {
  if (view === 'day') return fmtDay(anchor, { weekday: 'long', day: 'numeric', month: 'long', year: 'numeric' })
  if (view === 'month') return fmtDay(anchor, { month: 'long', year: 'numeric' })
  const fmt = new Intl.DateTimeFormat(undefined, { day: 'numeric', month: 'long', year: 'numeric', timeZone: 'UTC' })
  const [a, b] = [noonOf(days[0]), noonOf(days[days.length - 1])]
  return fmt.formatRange ? fmt.formatRange(a, b) : `${fmt.format(a)} – ${fmt.format(b)}`
}

/* -------------------------------------------------------------------- bookings */

/** Every booking starting inside [from, to), whatever the count — a calendar that silently drops
 *  the hundred-and-first booking of a busy month is worse than one that loads a moment longer. */
async function fetchAppointments(from, to) {
  const get = (page) =>
    api.get('/appointments', { params: { from, to, page, pageSize: PAGE_SIZE } }).then(unwrap)
  const first = await get(1)
  const pages = Math.min(Math.ceil((first.totalCount ?? 0) / PAGE_SIZE), 20)
  const rest = pages > 1
    ? await Promise.all(Array.from({ length: pages - 1 }, (_, i) => get(i + 2)))
    : []
  // Keyed by id: a booking made while the pages were loading can push a row onto the next page.
  const byId = new Map()
  for (const a of [first, ...rest].flatMap((p) => p.items ?? [])) byId.set(a.id, a)
  return [...byId.values()]
}

const isVoid = (a) => a.status === 'Cancelled' || a.status === 'Missed'

/** How a booking is drawn: see .cal-event in index.css. */
const stateOf = (a) =>
  isVoid(a) ? 'void' : a.status === 'Completed' ? 'done' : a.status === 'Scheduled' ? 'tentative' : 'firm'

const memberKey = (a) => a.employeeId ?? 'none'

/**
 * The team as the calendar shows it: a hue for each person, in the order they joined the roster so
 * a person keeps their colour from week to week, and how many bookings each has in the period the
 * heading names (`inPeriod`: the day in Day view, though the whole week around it is loaded).
 * Someone on leave, or since removed, still appears while they have bookings in view.
 */
function buildTeam(employees, appointments, inPeriod) {
  const roster = [...(employees ?? [])].sort((x, y) => x.id - y.id)
  const hue = (i) => `var(--color-cal-${(i % PALETTE_SIZE) + 1})`
  const colors = new Map(roster.map((e, i) => [e.id, hue(i)]))
  const names = new Map(roster.map((e) => [e.id, e.name]))
  const active = new Set(roster.filter((e) => e.isActive).map((e) => e.id))
  const seen = new Set()
  const counts = new Map()

  for (const a of appointments) {
    const key = memberKey(a)
    if (a.employeeId != null && !colors.has(a.employeeId)) {
      colors.set(a.employeeId, hue(colors.size))
      names.set(a.employeeId, a.employeeName ?? 'Former team member')
    }
    seen.add(key)
    if (!isVoid(a) && inPeriod(a)) counts.set(key, (counts.get(key) ?? 0) + 1)
  }

  // With no roster at all every booking is unassigned, and grey would make the whole diary look
  // switched off; it takes the brand hue instead.
  const unassigned = roster.length ? 'var(--color-cal-none)' : 'var(--color-cal-1)'
  const members = [...colors.keys()]
    .filter((id) => active.has(id) || seen.has(id))
    .map((id) => ({ key: id, name: names.get(id), color: colors.get(id), count: counts.get(id) ?? 0 }))
  if (seen.has('none')) {
    members.push({ key: 'none', name: 'Unassigned', color: unassigned, count: counts.get('none') ?? 0 })
  }

  return {
    members,
    hasRoster: roster.length > 0,
    colorOf: (a) => (a.employeeId != null ? colors.get(a.employeeId) : null) ?? unassigned,
  }
}

/**
 * Places one day's bookings in the grid. Bookings that overlap share the column's width: each
 * cluster of overlapping bookings is split into as many lanes as it needs at its busiest, and a
 * booking stretches into the lanes to its right while nothing there overlaps it.
 */
function layoutDay(list, day, timeZone) {
  const items = list.map((a) => {
    const s = dayOf(a.startAt, timeZone) === day ? minuteOfDay(a.startAt, timeZone) : 0
    const endsToday = dayOf(a.endAt, timeZone) === day
    let e = endsToday ? minuteOfDay(a.endAt, timeZone) : DAY_MIN
    if (e <= s) e = s + MIN_DRAWN
    const top = Math.min(s, DAY_MIN - MIN_DRAWN)
    const bottom = Math.min(DAY_MIN, Math.max(e, top + MIN_DRAWN))
    return { a, s: top, e: bottom }
  }).sort((x, y) => x.s - y.s || y.e - x.e)

  let cluster = []
  let lanes = []
  let clusterEnd = -1
  const close = () => {
    for (const it of cluster) {
      it.cols = lanes.length
      it.span = 1
      while (it.col + it.span < it.cols &&
        !cluster.some((o) => o.col === it.col + it.span && o.s < it.e && it.s < o.e)) it.span++
    }
    cluster = []
    lanes = []
    clusterEnd = -1
  }
  for (const it of items) {
    if (cluster.length && it.s >= clusterEnd) close()
    let lane = lanes.findIndex((end) => end <= it.s)
    if (lane === -1) {
      lane = lanes.length
      lanes.push(it.e)
    } else {
      lanes[lane] = it.e
    }
    it.col = lane
    cluster.push(it)
    clusterEnd = Math.max(clusterEnd, it.e)
  }
  close()

  return items.map((it) => ({
    ...it,
    top: (it.s / 60) * HOUR,
    // Two pixels short, so back-to-back bookings read as two blocks rather than one.
    height: ((it.e - it.s) / 60) * HOUR - 2,
  }))
}

/** The present moment, refreshed often enough for the now-line to move while the page sits open. */
function useNow(ms = 30_000) {
  const [now, setNow] = useState(() => new Date())
  useEffect(() => {
    const timer = setInterval(() => setNow(new Date()), ms)
    return () => clearInterval(timer)
  }, [ms])
  return now
}

/* ------------------------------------------------------------------------ page */

export default function CalendarPage() {
  const timeZone = useBusinessTimeZone()
  const now = useNow()
  const today = todayIn(timeZone)
  const isPhone = useMediaQuery(PHONE)
  const timeOf = (value) => formatInZone(value, timeZone, { hour: 'numeric', minute: '2-digit' })

  // The view and the date live in the address bar, so a refresh keeps the place and another page
  // can link straight to a day. No date means today, and keeps meaning today past midnight.
  // A phone opens on Day: seven columns of a week do not fit beside each other on one.
  const [params, setParams] = useSearchParams()
  const view = VIEWS.some((v) => v.value === params.get('view')) ? params.get('view') : isPhone ? 'day' : 'week'
  const anchor = isDay(params.get('date')) ? params.get('date') : today
  const go = (changes) => setParams((prev) => {
    const next = new URLSearchParams(prev)
    for (const [key, value] of Object.entries(changes)) {
      if (value == null) next.delete(key)
      else next.set(key, value)
    }
    return next
  }, { replace: true })
  const goDate = (day) => go({ date: day === today ? null : day })
  const openDay = (day) => go({ view: 'day', date: day === today ? null : day })

  /** Back or forward one day, week or month. A month move lands on today when it reaches the
   *  current month, and on the 1st otherwise. */
  const step = (dir) => {
    if (view === 'month') {
      const month = addMonths(anchor, dir)
      goDate(month.slice(0, 7) === today.slice(0, 7) ? today : month)
    } else {
      goDate(addDays(anchor, dir * (view === 'week' ? 7 : 1)))
    }
  }

  const { start, end } = visibleRange(view, anchor)
  const days = useMemo(() => daysBetween(start, end), [start, end])
  const gridDays = view === 'day' ? [anchor] : days

  // Shares its cache entry with useBusinessTimeZone and Settings. The bookings wait for it, so they
  // are fetched once on the business's midnights rather than once on the browser's and again.
  const { data: org, isError: orgFailed } = useQuery({
    queryKey: ['organization'],
    queryFn: () => api.get('/settings/organization').then(unwrap),
    staleTime: 5 * 60_000,
  })

  const from = zonedToUtc(start, '00:00', timeZone).toISOString()
  const to = zonedToUtc(addDays(end, 1), '00:00', timeZone).toISOString()
  const { data: appointments = EMPTY, isPending, isPlaceholderData, isError } = useQuery({
    queryKey: ['appointments', 'calendar', from, to],
    queryFn: () => fetchAppointments(from, to),
    enabled: org !== undefined || orgFailed,
    // The last range stays on screen while the next loads, so the grid does not blink empty.
    placeholderData: keepPreviousData,
    // The AI books while the page is open; a minute is as stale as the diary is allowed to get.
    refetchInterval: 60_000,
  })
  const loading = isPending || isPlaceholderData

  // Shares the cache key with the Settings screen, so adding a closure there marks it here.
  const { data: holidays } = useQuery({
    queryKey: ['holidays'],
    queryFn: () => api.get('/settings/holidays').then(unwrap),
  })
  const { data: employees } = useQuery({
    queryKey: ['employees'],
    queryFn: () => api.get('/employees').then(unwrap),
  })

  // Null until the organization has loaded: shading 09:00–17:00 for a moment and then moving it
  // would look like the hours had changed.
  const hours = useMemo(() => (org ? parseBusinessHours(org.businessHoursJson) : null), [org])
  const hoursFor = (day) => hours?.[weekdayIndex(day)] ?? null

  /** Closures by day. A closure is a plain date, not a moment, so it has no zone to convert. */
  const closures = useMemo(
    () => new Map((holidays ?? []).map((h) => [String(h.date).slice(0, 10), h])),
    [holidays],
  )
  const closedOn = (day) => closures.has(day) || hoursFor(day)?.open === false

  // The period the heading names: the day in Day view, the month (not its spill-over days) in Month.
  const periodDays = view === 'day' ? [anchor]
    : view === 'week' ? days
      : days.filter((d) => d.slice(0, 7) === anchor.slice(0, 7))
  const [periodFrom, periodTo] = [periodDays[0], periodDays[periodDays.length - 1]]

  const team = useMemo(() => buildTeam(employees, appointments, (a) => {
    const d = dayOf(a.startAt, timeZone)
    return d >= periodFrom && d <= periodTo
  }), [employees, appointments, periodFrom, periodTo, timeZone])
  const [hidden, setHidden] = useState(() => new Set())
  // Off by default: a cancelled booking no longer takes anyone's time, and drawn in the grid it
  // pushes the live ones beside it into half their width.
  const [showCancelled, setShowCancelled] = useState(false)
  const toggleMember = (key) => setHidden((prev) => {
    const next = new Set(prev)
    if (next.has(key)) next.delete(key)
    else next.add(key)
    return next
  })

  const byDay = useMemo(() => {
    const map = new Map()
    for (const a of appointments) {
      if ((!showCancelled && isVoid(a)) || hidden.has(memberKey(a))) continue
      const d = dayOf(a.startAt, timeZone)
      if (!d) continue
      if (!map.has(d)) map.set(d, [])
      map.get(d).push(a)
    }
    // Earliest first: a day is read as a running order.
    for (const list of map.values()) list.sort((x, y) => parseUtc(x.startAt) - parseUtc(y.startAt))
    return map
  }, [appointments, showCancelled, hidden, timeZone])
  const countFor = (day) => (byDay.get(day) ?? EMPTY).filter((a) => !isVoid(a)).length

  // ---- the line under the title: what the period on screen holds ----
  const inPeriod = periodDays.flatMap((d) => byDay.get(d) ?? EMPTY).filter((a) => !isVoid(a))
  const awaiting = inPeriod.filter((a) => a.status === 'Scheduled').length
  const urgent = inPeriod.filter((a) => a.isEmergency).length
  const summary = isError && !appointments.length
    ? 'Could not load bookings. Trying again…'
    : loading
      ? 'Loading bookings…'
      : [
        `${inPeriod.length} booking${inPeriod.length === 1 ? '' : 's'}`,
        awaiting > 0 && `${awaiting} awaiting confirmation`,
        urgent > 0 && `${urgent} emergenc${urgent === 1 ? 'y' : 'ies'}`,
      ].filter(Boolean).join(' · ')

  // ---- the booking panel ----
  const [picked, setPicked] = useState(null)
  const opener = useRef(null)
  // Read from the latest data, so confirming a booking in the panel updates the panel too.
  const selected = picked ? appointments.find((a) => a.id === picked.id) ?? picked : null
  const select = (a, element) => {
    opener.current = element
    setPicked(a)
  }
  const closePanel = () => {
    setPicked(null)
    opener.current?.focus()
  }

  // ---- where the grid opens: the start of the working day, or the first booking if earlier ----
  const nowMin = minuteOfDay(now, timeZone)
  const focusMin = (() => {
    const opens = gridDays.map(hoursFor).filter((h) => h?.open).map((h) => toMinutes(h.start))
    const firsts = gridDays.map((d) => byDay.get(d)?.[0]).filter(Boolean).map((a) => minuteOfDay(a.startAt, timeZone))
    let m = Math.min(...opens, ...firsts)
    if (!Number.isFinite(m)) m = 8 * 60
    // Late in the day, lead with the present rather than with the morning that has gone.
    if (gridDays.includes(today) && nowMin - m > 7 * 60) m = nowMin - 2 * 60
    return m
  })()

  // ← → move, T is today, D W M switch the view. Never while typing or with the panel open.
  useEffect(() => {
    const onKey = (e) => {
      if (picked || e.defaultPrevented || e.metaKey || e.ctrlKey || e.altKey) return
      if (e.target.closest?.('input, textarea, select, [contenteditable="true"]')) return
      const key = e.key.toLowerCase()
      if (key === 'arrowleft') step(-1)
      else if (key === 'arrowright') step(1)
      else if (key === 't') go({ date: null })
      else if (key === 'd' || key === 'w' || key === 'm') go({ view: { d: 'day', w: 'week', m: 'month' }[key] })
      else return
      e.preventDefault()
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  })

  const timeView = view !== 'month'
  const tzLabel = zoneLabel(timeZone)
  const navButton = 'grid h-9 w-9 shrink-0 place-items-center rounded-full text-lg leading-none text-ink-soft transition hover:bg-card hover:text-ink'
  const unit = view === 'day' ? 'day' : view === 'week' ? 'week' : 'month'
  const highlight = view === 'day' ? [anchor, anchor] : view === 'week' ? [days[0], days[6]] : null

  const filters = {
    members: team.hasRoster ? team.members : EMPTY,
    hidden,
    onToggle: toggleMember,
    showCancelled,
    onShowCancelled: () => setShowCancelled((v) => !v),
  }

  return (
    <div className={`flex flex-col ${timeView ? 'h-full min-h-[34rem]' : ''}`}>
      {/*
        The period on screen is the page's heading — the sidebar already says "Calendar". On a
        phone the controls take their own row; from @3xl they sit at the right of the heading.
      */}
      <header className="mb-4 flex shrink-0 flex-col gap-3 sm:mb-5 @3xl:flex-row @3xl:items-end @3xl:justify-between">
        <div className="min-w-0">
          <h1 className="font-display text-xl font-semibold tracking-[-0.01em] sm:text-2xl">
            <span className="sr-only">Calendar, </span>{rangeLabel(view, anchor, days)}
          </h1>
          <p className="mt-0.5 text-xs text-muted" aria-live="polite">{summary}</p>
        </div>
        <div className="flex items-center gap-2">
          <PillButton variant="outline" className={compactAction} onClick={() => go({ date: null })} title="Today (T)">
            Today
          </PillButton>
          <div className="flex items-center">
            <button type="button" aria-label={`Previous ${unit}`} title={`Previous ${unit} (←)`} onClick={() => step(-1)} className={navButton}>‹</button>
            <button type="button" aria-label={`Next ${unit}`} title={`Next ${unit} (→)`} onClick={() => step(1)} className={navButton}>›</button>
          </div>
          <div className="ml-auto">
            <Segmented value={view} onChange={(v) => go({ view: v })} options={VIEWS} />
          </div>
        </div>
      </header>

      <div className={`grid min-h-0 flex-1 grid-cols-1 gap-5 @5xl:grid-cols-[16rem_minmax(0,1fr)] ${
        timeView ? 'grid-rows-[minmax(0,1fr)]' : ''
      }`}>
        {/* The rail: a month to jump around in, who is on the diary, and what the marks mean. */}
        <aside className="hidden min-h-0 flex-col gap-4 overflow-y-auto @5xl:flex">
          <Card className="!p-4">
            <MiniMonth anchor={anchor} today={today} highlight={highlight} onPick={goDate} />
          </Card>
          <Card className="!p-4">
            <TeamList {...filters} />
          </Card>
          <Card className="!p-4">
            <p className="mb-3 px-1 text-2xs font-semibold uppercase tracking-wide text-muted">Key</p>
            <Key className="flex-col items-start px-1" />
          </Card>
        </aside>

        <Card className="flex min-h-0 flex-col overflow-hidden !p-0">
          <TeamBar {...filters} />
          {view === 'day' && (
            <DayStrip week={days} anchor={anchor} today={today} countFor={countFor} closedOn={closedOn} onPick={goDate} />
          )}
          {timeView ? (
            <TimeGrid
              days={gridDays}
              today={today}
              now={now}
              nowMin={nowMin}
              timeOf={timeOf}
              timeZone={timeZone}
              tzLabel={tzLabel}
              byDay={byDay}
              closures={closures}
              hoursFor={hoursFor}
              countFor={countFor}
              colorOf={team.colorOf}
              selectedId={selected?.id}
              onSelect={select}
              onOpenDay={openDay}
              scrollKey={`${view}:${gridDays[0]}`}
              ready={(!isPending && !isPlaceholderData) || isError}
              focusMin={focusMin}
            />
          ) : (
            <MonthGrid
              days={days}
              month={anchor.slice(0, 7)}
              today={today}
              byDay={byDay}
              closures={closures}
              hoursFor={hoursFor}
              colorOf={team.colorOf}
              timeOf={timeOf}
              selectedId={selected?.id}
              onSelect={select}
              onOpenDay={openDay}
            />
          )}
          <Key className="hidden shrink-0 border-t border-line px-4 py-3 sm:flex @5xl:hidden" />
        </Card>
      </div>

      <AnimatePresence>
        {selected && (
          <BookingSheet
            key={selected.id}
            a={selected}
            color={team.colorOf(selected)}
            timeZone={timeZone}
            tzLabel={tzLabel}
            currency={org?.currency}
            onClose={closePanel}
          />
        )}
      </AnimatePresence>
    </div>
  )
}

/* ------------------------------------------------------------------- time grid */

const HOUR_LINES = {
  backgroundImage:
    'linear-gradient(to bottom, var(--color-line) 1px, transparent 1px),' +
    'linear-gradient(to bottom, color-mix(in srgb, var(--color-line) 45%, transparent) 1px, transparent 1px)',
  backgroundSize: `100% ${HOUR}px, 100% ${HOUR}px`,
  backgroundPosition: `0 0, 0 ${HOUR / 2}px`,
}

/**
 * Hours down the side, a column per day, bookings placed by the clock.
 *
 * One scroller holds it all, with the day headings stuck to its top and the hours stuck to its
 * left, so both stay in view whichever way it is moved. data-dense opts the blocks out of the 44px
 * touch minimum in index.css: a block's height is its length, and stretching a half-hour job to
 * 44px would draw it over the next one.
 */
function TimeGrid({
  days, today, now, nowMin, timeOf, timeZone, tzLabel, byDay, closures, hoursFor, countFor, colorOf,
  selectedId, onSelect, onOpenDay, scrollKey, ready, focusMin,
}) {
  const scroller = useRef(null)
  const scrolledFor = useRef(null)
  const single = days.length === 1
  const columns = `${GUTTER} repeat(${days.length}, minmax(${single ? '0' : MIN_COLUMN}, 1fr))`
  const minWidth = single ? undefined : `calc(${GUTTER} + ${days.length} * ${MIN_COLUMN})`
  const showsToday = days.includes(today)
  const anyClosure = days.some((d) => closures.has(d))

  // Opens on the working day, once per day or week shown — never again on a refetch, which would
  // yank the grid away from wherever someone had scrolled it.
  useLayoutEffect(() => {
    const el = scroller.current
    if (!el || !ready || scrolledFor.current === scrollKey) return
    scrolledFor.current = scrollKey
    el.scrollTop = Math.max(0, ((focusMin - 30) / 60) * HOUR)
    const col = el.querySelector('[data-today]')
    el.scrollLeft = col ? Math.max(0, col.offsetLeft - GUTTER_PX) : 0
  }, [scrollKey, ready, focusMin])

  return (
    <div ref={scroller} data-dense className="relative min-h-0 flex-1 overflow-auto overscroll-contain">
      <div style={{ minWidth }}>
        <div className="sticky top-0 z-30 border-b border-line bg-card">
          <div className="grid" style={{ gridTemplateColumns: columns }}>
            <div className="sticky left-0 z-10 flex items-end justify-end border-r border-line bg-card px-2 pb-2 text-2xs font-semibold text-muted">
              {tzLabel}
            </div>
            {days.map((day, i) => (
              <DayHead
                key={day}
                day={day}
                first={i === 0}
                single={single}
                isToday={day === today}
                count={countFor(day)}
                closed={closures.has(day) || hoursFor(day)?.open === false}
                onOpen={onOpenDay}
              />
            ))}
          </div>
          {/* Closures are all-day, so they sit above the hours rather than in them. */}
          {anyClosure && (
            <div className="grid border-t border-line" style={{ gridTemplateColumns: columns }}>
              <div className="sticky left-0 z-10 border-r border-line bg-card px-2 py-1.5 text-right text-2xs text-muted">All day</div>
              {days.map((day, i) => {
                const closure = closures.get(day)
                return (
                  <div key={day} className={`min-w-0 p-1 ${i ? 'border-l border-line' : ''}`}>
                    {closure && (
                      <p title={`Closed — ${closure.name}`} className="truncate rounded-md bg-cream px-2 py-1 text-2xs font-semibold text-ink">
                        Closed · {closure.name}
                      </p>
                    )}
                  </div>
                )
              })}
            </div>
          )}
        </div>

        <div className="relative grid" style={{ gridTemplateColumns: columns, height: 24 * HOUR }}>
          <div aria-hidden="true" className="sticky left-0 z-20 border-r border-line bg-card">
            {Array.from({ length: 23 }, (_, i) => i + 1).map((h) =>
              // The hour beside the now-label is left out rather than drawn underneath it.
              showsToday && Math.abs(h * 60 - nowMin) < 20 ? null : (
                <span key={h} className="absolute right-2 -translate-y-1/2 text-2xs tabular-nums text-muted" style={{ top: h * HOUR }}>
                  {hourLabel(h)}
                </span>
              ))}
            {showsToday && (
              <span
                className="absolute right-1 z-10 -translate-y-1/2 rounded-full bg-danger px-1.5 py-0.5 text-2xs font-semibold tabular-nums text-card"
                style={{ top: (nowMin / 60) * HOUR }}
              >
                {timeOf(now)}
              </span>
            )}
          </div>

          {days.map((day, i) => (
            <DayColumn
              key={day}
              day={day}
              first={i === 0}
              roomy={single}
              isToday={day === today}
              showsToday={showsToday}
              nowMin={nowMin}
              hours={hoursFor(day)}
              closure={closures.get(day)}
              items={byDay.get(day) ?? EMPTY}
              timeZone={timeZone}
              timeOf={timeOf}
              colorOf={colorOf}
              selectedId={selectedId}
              onSelect={onSelect}
            />
          ))}
        </div>
      </div>
    </div>
  )
}

/** A day's heading in the grid. In Week it is a button that opens the day; in Day it is a label. */
function DayHead({ day, first, single, isToday, count, closed, onOpen }) {
  const note = closed ? 'Closed' : count ? `${count} booked` : ''
  const number = (
    <span className={`grid h-8 min-w-8 place-items-center rounded-full px-1.5 font-display text-lg font-semibold tabular-nums ${
      isToday ? 'bg-brand-strong text-on-brand' : 'text-ink'
    }`}>
      {dayNumber(day)}
    </span>
  )
  const weekday = (
    <span className={`text-2xs font-semibold uppercase tracking-wide ${isToday ? 'text-brand-strong' : 'text-muted'}`}>
      {fmtDay(day, { weekday: single ? 'long' : 'short' })}
    </span>
  )

  if (single) {
    return (
      <div className="flex min-w-0 items-center gap-2.5 px-3 py-2.5">
        {number}
        <span className="flex min-w-0 flex-col">
          {weekday}
          <span className="truncate text-2xs text-muted">{note || 'Nothing booked'}</span>
        </span>
      </div>
    )
  }

  return (
    <button
      type="button"
      onClick={() => onOpen(day)}
      title="Open this day"
      aria-label={`${fmtDay(day, { weekday: 'long', day: 'numeric', month: 'long' })}${note ? `, ${note}` : ''}`}
      className={`flex min-w-0 flex-col items-center gap-0.5 px-1 pb-1.5 pt-2.5 transition hover:bg-panel ${first ? '' : 'border-l border-line'}`}
    >
      {weekday}
      {number}
      <span className="h-4 truncate text-2xs text-muted">{note}</span>
    </button>
  )
}

/**
 * One day of the grid: the hours the business is shut shaded, the hour lines, the bookings, and
 * the present moment. A closure shades the whole day in its own cream.
 */
function DayColumn({
  day, first, roomy, isToday, showsToday, nowMin, hours, closure, items, timeZone, timeOf, colorOf,
  selectedId, onSelect,
}) {
  const laid = useMemo(() => layoutDay(items, day, timeZone), [items, day, timeZone])
  const open = hours?.open ? toMinutes(hours.start) : 0
  const shut = hours?.open ? toMinutes(hours.end) : DAY_MIN

  return (
    <div
      data-today={isToday ? '' : undefined}
      className={`relative min-w-0 ${first ? '' : 'border-l border-line'} ${isToday ? 'bg-brand-soft/40' : ''}`}
    >
      {closure ? (
        <div className="cal-closed-day absolute inset-0" />
      ) : hours && !hours.open ? (
        <div className="absolute inset-0 bg-panel" />
      ) : hours && (
        <>
          {open > 0 && <div className="absolute inset-x-0 top-0 bg-panel" style={{ height: (open / 60) * HOUR }} />}
          {shut < DAY_MIN && <div className="absolute inset-x-0 bottom-0 bg-panel" style={{ top: (shut / 60) * HOUR }} />}
        </>
      )}
      <div aria-hidden="true" className="pointer-events-none absolute inset-0" style={HOUR_LINES} />

      {laid.map((item) => (
        <EventBlock
          key={item.a.id}
          item={item}
          color={colorOf(item.a)}
          roomy={roomy}
          timeOf={timeOf}
          selected={selectedId === item.a.id}
          onSelect={onSelect}
        />
      ))}

      {/* The line runs across the whole week, faint, and firm only through today. */}
      {showsToday && (
        <div aria-hidden="true" className="pointer-events-none absolute inset-x-0 z-20" style={{ top: (nowMin / 60) * HOUR }}>
          {isToday ? (
            <>
              <div className="h-0.5 -translate-y-1/2 bg-danger" />
              <span className="absolute -left-[5px] top-0 h-2.5 w-2.5 -translate-y-1/2 rounded-full bg-danger" />
            </>
          ) : (
            <div className="h-px -translate-y-1/2 bg-danger/30" />
          )}
        </div>
      )}
    </div>
  )
}

const describe = (a, time) => [
  a.serviceName ?? 'Appointment',
  time,
  a.customerName,
  a.employeeName && `with ${a.employeeName}`,
  a.status,
  a.isEmergency && 'emergency',
].filter(Boolean).join(', ')

/** A booking in the grid. What it shows grows with the room it has: its name always, then its
 *  time, then who it is for. In Day there is width for more on each line. */
function EventBlock({ item, color, roomy, timeOf, selected, onSelect }) {
  const { a, top, height, col, cols, span } = item
  const state = stateOf(a)
  const time = `${timeOf(a.startAt)} – ${timeOf(a.endAt)}`
  const second = roomy ? [time, a.customerName].filter(Boolean).join(' · ') : time
  const third = roomy
    ? [a.employeeName && `with ${a.employeeName}`, a.serviceAddress].filter(Boolean).join(' · ')
    : a.customerName

  return (
    <button
      type="button"
      data-state={state}
      aria-haspopup="dialog"
      aria-expanded={selected}
      aria-label={describe(a, time)}
      onClick={(e) => onSelect(a, e.currentTarget)}
      className={`cal-event absolute z-10 flex flex-col overflow-hidden rounded-lg py-1 pl-2.5 pr-1.5 text-left focus-visible:z-30 ${
        state === 'void' ? '' : 'text-ink'
      }`}
      style={{
        '--ev': color,
        top,
        height,
        left: `calc(${(col / cols) * 100}% + 2px)`,
        width: `calc(${(span / cols) * 100}% - 4px)`,
      }}
    >
      <span className="flex w-full min-w-0 items-center gap-1">
        {a.isEmergency && <span className="h-1.5 w-1.5 shrink-0 rounded-full bg-danger" />}
        <span className="cal-event-title min-w-0 flex-1 truncate text-xs font-semibold leading-snug">
          {a.serviceName ?? 'Appointment'}
        </span>
        {state === 'done' && <span aria-hidden="true" className="shrink-0 text-2xs text-ink-soft">✓</span>}
      </span>
      {height >= 40 && second && (
        <span className="w-full truncate text-2xs leading-snug tabular-nums text-ink-soft">{second}</span>
      )}
      {height >= 60 && third && (
        <span className="w-full truncate text-2xs leading-snug text-ink-soft">{third}</span>
      )}
    </button>
  )
}

/* ---------------------------------------------------------------------- month */

/**
 * The month as whole weeks. From @3xl each day lists its first bookings by time; below that there
 * is only room for a dot per booking, in its person's colour. Tapping a day opens it in Day.
 */
function MonthGrid({ days, month, today, byDay, closures, hoursFor, colorOf, timeOf, selectedId, onSelect, onOpenDay }) {
  return (
    <div data-dense>
      <div className="grid grid-cols-7 border-b border-line">
        {days.slice(0, 7).map((d, i) => (
          <div key={d} className={`px-2 py-2 text-center text-2xs font-semibold uppercase tracking-wide text-muted @3xl:text-left ${i ? 'border-l border-line' : ''}`}>
            <span className="@3xl:hidden">{fmtDay(d, { weekday: 'narrow' })}</span>
            <span className="hidden @3xl:inline">{fmtDay(d, { weekday: 'short' })}</span>
          </div>
        ))}
      </div>
      <div className="grid grid-cols-7">
        {days.map((day, i) => {
          const list = byDay.get(day) ?? EMPTY
          const outside = day.slice(0, 7) !== month
          const closure = closures.get(day)
          const shut = !closure && hoursFor(day)?.open === false
          const isToday = day === today
          const more = list.length - MONTH_CELL_MAX
          const label = [
            fmtDay(day, { weekday: 'long', day: 'numeric', month: 'long' }),
            list.length > 0 && `${list.length} booked`,
            closure && `closed for ${closure.name}`,
          ].filter(Boolean).join(', ')

          return (
            <div
              key={day}
              onClick={() => onOpenDay(day)}
              className={`group flex min-h-[4.5rem] min-w-0 cursor-pointer flex-col gap-1 p-1 transition @3xl:min-h-[7.25rem] @3xl:p-1.5 ${
                i % 7 ? 'border-l border-line' : ''
              } ${i >= 7 ? 'border-t border-line' : ''} ${
                closure ? 'cal-closed-day' : shut ? 'bg-panel' : 'hover:bg-panel/60'
              }`}
            >
              <div className="flex min-w-0 items-center gap-1.5">
                <button
                  type="button"
                  aria-label={label}
                  onClick={(e) => { e.stopPropagation(); onOpenDay(day) }}
                  className={`grid h-6 min-w-6 shrink-0 place-items-center rounded-full px-1 text-xs font-semibold tabular-nums transition ${
                    isToday ? 'bg-brand-strong text-on-brand' : outside ? 'text-muted hover:bg-line' : 'text-ink hover:bg-line'
                  }`}
                >
                  {dayNumber(day)}
                </button>
                {closure && (
                  <span className="hidden min-w-0 truncate text-2xs font-semibold text-ink-soft @3xl:block">{closure.name}</span>
                )}
              </div>

              <div className={`hidden min-w-0 flex-col gap-0.5 @3xl:flex ${outside ? 'opacity-60' : ''}`}>
                {list.slice(0, MONTH_CELL_MAX).map((a) => {
                  const state = stateOf(a)
                  const time = `${timeOf(a.startAt)} – ${timeOf(a.endAt)}`
                  return (
                    <button
                      key={a.id}
                      type="button"
                      data-state={state}
                      aria-haspopup="dialog"
                      aria-expanded={selectedId === a.id}
                      aria-label={describe(a, time)}
                      onClick={(e) => { e.stopPropagation(); onSelect(a, e.currentTarget) }}
                      className={`cal-event flex min-w-0 items-center gap-1 rounded-md py-0.5 pl-2 pr-1 text-left text-2xs leading-snug ${
                        state === 'void' ? '' : 'text-ink'
                      }`}
                      style={{ '--ev': colorOf(a) }}
                    >
                      {a.isEmergency && <span className="h-1.5 w-1.5 shrink-0 rounded-full bg-danger" />}
                      <span className="shrink-0 font-semibold tabular-nums">{timeOf(a.startAt)}</span>
                      <span className="cal-event-title min-w-0 truncate">{a.serviceName ?? 'Appointment'}</span>
                    </button>
                  )
                })}
                {more > 0 && (
                  <button
                    type="button"
                    onClick={(e) => { e.stopPropagation(); onOpenDay(day) }}
                    className="self-start rounded-md px-1.5 text-2xs font-semibold text-brand-strong hover:bg-line"
                  >
                    +{more} more
                  </button>
                )}
              </div>

              {list.length > 0 && (
                <div aria-hidden="true" className={`mt-auto flex flex-wrap gap-0.5 px-1 pb-0.5 @3xl:hidden ${outside ? 'opacity-60' : ''}`}>
                  {list.slice(0, 4).map((a) => (
                    <span key={a.id} className="h-1.5 w-1.5 rounded-full" style={{ background: colorOf(a) }} />
                  ))}
                </div>
              )}
            </div>
          )
        })}
      </div>
    </div>
  )
}

/* ------------------------------------------------------------- around the grid */

/** The week above the Day grid: tap a day to move to it, with a dot for each booking (up to three). */
function DayStrip({ week, anchor, today, countFor, closedOn, onPick }) {
  return (
    <div data-dense className="grid shrink-0 grid-cols-7 gap-1 border-b border-line p-2">
      {week.map((day) => {
        const active = day === anchor
        const isToday = day === today
        const n = countFor(day)
        return (
          <button
            key={day}
            type="button"
            aria-pressed={active}
            aria-label={`${fmtDay(day, { weekday: 'long', day: 'numeric', month: 'long' })}${n ? `, ${n} booked` : ''}`}
            onClick={() => onPick(day)}
            className={`flex min-w-0 flex-col items-center gap-0.5 rounded-2xl py-1.5 transition ${
              active ? 'bg-ink text-on-ink' : 'hover:bg-panel'
            }`}
          >
            <span className={`text-2xs font-semibold uppercase ${active ? 'opacity-80' : isToday ? 'text-brand-strong' : 'text-muted'}`}>
              {fmtDay(day, { weekday: 'short' })}
            </span>
            <span className={`text-md font-semibold tabular-nums ${!active && isToday ? 'text-brand-strong' : ''}`}>
              {dayNumber(day)}
            </span>
            <span aria-hidden="true" className="flex h-1.5 items-center gap-0.5">
              {closedOn(day) && n === 0
                ? <span className="h-0.5 w-3 rounded-full bg-current opacity-30" />
                : Array.from({ length: Math.min(n, 3) }, (_, i) => (
                  <span key={i} className={`h-1.5 w-1.5 rounded-full ${active ? 'bg-on-ink/80' : 'bg-brand'}`} />
                ))}
            </span>
          </button>
        )
      })}
    </div>
  )
}

/** A small month in the rail for jumping to any date. The days on screen are banded. */
function MiniMonth({ anchor, today, highlight, onPick }) {
  const [month, setMonth] = useState(() => firstOfMonth(anchor))
  useEffect(() => setMonth(firstOfMonth(anchor)), [anchor])

  const last = addDays(addMonths(month, 1), -1)
  const cells = daysBetween(mondayOf(month), addDays(mondayOf(last), 6))
  const arrow = 'grid h-7 w-7 place-items-center rounded-full text-muted transition hover:bg-panel hover:text-ink'

  return (
    <div data-dense>
      <div className="mb-2 flex items-center justify-between pl-1">
        <p className="text-sm font-semibold">{fmtDay(month, { month: 'long', year: 'numeric' })}</p>
        <div className="flex">
          <button type="button" aria-label="Previous month" onClick={() => setMonth(addMonths(month, -1))} className={arrow}>‹</button>
          <button type="button" aria-label="Next month" onClick={() => setMonth(addMonths(month, 1))} className={arrow}>›</button>
        </div>
      </div>
      <div className="grid grid-cols-7 text-center">
        {cells.slice(0, 7).map((d) => (
          <span key={d} aria-hidden="true" className="pb-1 text-2xs font-semibold text-muted">{fmtDay(d, { weekday: 'narrow' })}</span>
        ))}
        {cells.map((d) => {
          const inBand = highlight && d >= highlight[0] && d <= highlight[1]
          const bandStart = inBand && (d === highlight[0] || weekdayIndex(d) === 0)
          const bandEnd = inBand && (d === highlight[1] || weekdayIndex(d) === 6)
          const isToday = d === today
          return (
            <div key={d} className={`py-0.5 ${inBand ? 'bg-brand-soft' : ''} ${bandStart ? 'rounded-l-full' : ''} ${bandEnd ? 'rounded-r-full' : ''}`}>
              <button
                type="button"
                onClick={() => onPick(d)}
                aria-label={fmtDay(d, { weekday: 'long', day: 'numeric', month: 'long', year: 'numeric' })}
                aria-current={isToday ? 'date' : undefined}
                className={`mx-auto grid h-7 w-7 place-items-center rounded-full text-xs tabular-nums transition ${
                  isToday
                    ? 'bg-brand-strong font-semibold text-on-brand'
                    : d.slice(0, 7) !== month.slice(0, 7) ? 'text-muted hover:bg-line' : 'text-ink hover:bg-line'
                }`}
              >
                {dayNumber(d)}
              </button>
            </div>
          )
        })}
      </div>
    </div>
  )
}

/** A checkbox drawn in a person's colour: filled when their bookings are shown, outlined when not. */
function Swatch({ color, on }) {
  return (
    <span
      aria-hidden="true"
      className="grid h-4 w-4 shrink-0 place-items-center rounded-[5px] transition"
      style={{ background: on ? color : 'transparent', boxShadow: `inset 0 0 0 2px ${color}` }}
    >
      {on && (
        <svg viewBox="0 0 12 12" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" className="h-3 w-3 text-card">
          <path d="M2.5 6.5 5 9l4.5-5.5" />
        </svg>
      )}
    </span>
  )
}

const checkRow = 'flex cursor-pointer items-center gap-2.5 rounded-xl px-2 py-1.5 transition hover:bg-panel has-[:focus-visible]:ring-2 has-[:focus-visible]:ring-brand'

/** The rail's list of who is on the diary, each with their colour; untick someone to hide them. */
function TeamList({ members, hidden, onToggle, showCancelled, onShowCancelled }) {
  return (
    <div>
      {members.length > 0 && (
        <>
          <p className="mb-2 px-1 text-2xs font-semibold uppercase tracking-wide text-muted">Team</p>
          <ul className="mb-2 border-b border-line pb-2">
            {members.map((m) => {
              const on = !hidden.has(m.key)
              return (
                <li key={m.key}>
                  <label className={checkRow}>
                    <input type="checkbox" className="sr-only" checked={on} onChange={() => onToggle(m.key)} />
                    <Swatch color={m.color} on={on} />
                    <span className={`min-w-0 flex-1 truncate text-sm ${on ? 'text-ink' : 'text-muted'}`}>{m.name}</span>
                    <span className="text-xs tabular-nums text-muted">{m.count || ''}</span>
                  </label>
                </li>
              )
            })}
          </ul>
        </>
      )}
      <label className={checkRow}>
        <input type="checkbox" className="sr-only" checked={showCancelled} onChange={onShowCancelled} />
        <Swatch color="var(--color-muted)" on={showCancelled} />
        <span className="min-w-0 flex-1 truncate text-sm text-ink">Show cancelled</span>
      </label>
    </div>
  )
}

/** The same filters as chips across the top of the grid, for widths without the rail. */
function TeamBar({ members, hidden, onToggle, showCancelled, onShowCancelled }) {
  const chip = (on) => `flex shrink-0 items-center gap-1.5 rounded-pill border px-3 py-1.5 text-xs font-semibold transition active:scale-[0.97] ${
    on ? 'border-line bg-card text-ink' : 'border-dashed border-line text-muted'
  }`
  return (
    <div className="flex shrink-0 items-center gap-1.5 overflow-x-auto border-b border-line px-3 py-2.5 [scrollbar-width:none] @5xl:hidden [&::-webkit-scrollbar]:hidden">
      {members.map((m) => {
        const on = !hidden.has(m.key)
        return (
          <button key={m.key} type="button" aria-pressed={on} onClick={() => onToggle(m.key)} className={chip(on)}>
            <span aria-hidden="true" className="h-2.5 w-2.5 rounded-full"
              style={{ background: on ? m.color : 'transparent', boxShadow: `inset 0 0 0 2px ${m.color}` }} />
            {m.name}
            {m.count > 0 && <span className="font-medium tabular-nums text-muted">{m.count}</span>}
          </button>
        )
      })}
      {members.length > 0 && <span aria-hidden="true" className="mx-1 h-5 w-px shrink-0 bg-line" />}
      <button type="button" aria-pressed={showCancelled} onClick={onShowCancelled} className={chip(showCancelled)}>
        Show cancelled
      </button>
    </div>
  )
}

/** What the textures and marks on a booking mean. */
function Key({ className = '' }) {
  const sample = { '--ev': 'var(--color-cal-1)' }
  const item = (state, label) => (
    <span className="flex items-center gap-2">
      <span aria-hidden="true" className="cal-event h-3.5 w-5 rounded-[4px]" data-state={state} style={sample} />
      {label}
    </span>
  )
  return (
    <div className={`flex flex-wrap gap-x-5 gap-y-2 text-xs text-muted ${className}`}>
      {item('firm', 'Confirmed')}
      {item('tentative', 'Awaiting confirmation')}
      {item('done', 'Completed')}
      <span className="flex items-center gap-2">
        <span aria-hidden="true" className="grid h-3.5 w-5 place-items-center"><span className="h-2 w-2 rounded-full bg-danger" /></span>
        Emergency
      </span>
      <span className="flex items-center gap-2">
        <span aria-hidden="true" className="h-3.5 w-5 rounded-[4px] bg-panel ring-1 ring-line" />
        Closed
      </span>
    </div>
  )
}

/* -------------------------------------------------------------- booking panel */

function Detail({ label, children }) {
  return (
    <div className="grid grid-cols-[5.5rem_minmax(0,1fr)] gap-3">
      <dt className="pt-px text-xs text-muted">{label}</dt>
      <dd className="min-w-0 text-sm">{children}</dd>
    </div>
  )
}

/**
 * A booking opened from the grid: everything about it, and the steps it allows. A sheet from the
 * bottom on a phone, where it is in reach of a thumb; a panel at the right elsewhere, leaving the
 * week in view beside it.
 */
function BookingSheet({ a, color, timeZone, tzLabel, currency, onClose }) {
  const { run, busyId, error } = useBookingAction()
  const isPhone = useMediaQuery(PHONE)
  const panel = useRef(null)
  const closeRef = useRef(onClose)
  closeRef.current = onClose

  // Focus moves into the panel when it opens, and Escape closes it. Bound once: re-running this on
  // every render would pull focus back to the panel from whichever button was just pressed.
  useEffect(() => {
    panel.current?.focus()
    const onKey = (e) => { if (e.key === 'Escape') closeRef.current() }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [])

  const day = formatInZone(a.startAt, timeZone, { weekday: 'long', day: 'numeric', month: 'long', year: 'numeric' })
  const time = (v) => formatInZone(v, timeZone, { hour: 'numeric', minute: '2-digit' })
  const motionProps = isPhone
    ? { initial: { y: '100%' }, animate: { y: 0 }, exit: { y: '100%' } }
    : { initial: { x: 32, opacity: 0 }, animate: { x: 0, opacity: 1 }, exit: { x: 32, opacity: 0 } }

  return (
    <>
      <motion.div
        initial={{ opacity: 0 }} animate={{ opacity: 1 }} exit={{ opacity: 0 }}
        className="fixed inset-0 z-40 bg-black/30"
        onClick={onClose}
      />
      <motion.aside
        ref={panel}
        role="dialog"
        aria-modal="true"
        aria-labelledby="booking-title"
        tabIndex={-1}
        {...motionProps}
        transition={{ type: 'tween', duration: 0.22, ease: 'easeOut' }}
        className="fixed inset-x-0 bottom-0 z-50 flex max-h-[88dvh] flex-col overflow-hidden rounded-t-card bg-card shadow-2xl outline-none sm:inset-x-auto sm:bottom-4 sm:right-4 sm:top-4 sm:max-h-none sm:w-[24rem] sm:rounded-card"
      >
        <div aria-hidden="true" className="h-1.5 shrink-0" style={{ background: color }} />
        <div className="overflow-y-auto overscroll-contain p-5 pb-[max(1.25rem,env(safe-area-inset-bottom))]">
          <div className="flex items-start justify-between gap-3">
            <div className="min-w-0">
              <p className="flex items-center gap-1.5 text-xs font-semibold text-ink-soft">
                <span aria-hidden="true" className="h-2.5 w-2.5 shrink-0 rounded-full" style={{ background: color }} />
                <span className="truncate">{a.employeeName ?? 'Not assigned'}</span>
              </p>
              <h2 id="booking-title" className="mt-1 font-display text-xl font-semibold tracking-[-0.01em]">
                {a.serviceName ?? 'Appointment'}
              </h2>
            </div>
            <button type="button" aria-label="Close" onClick={onClose}
              className="grid h-9 w-9 shrink-0 place-items-center rounded-full bg-panel text-lg leading-none text-ink-soft transition hover:bg-line hover:text-ink">
              ×
            </button>
          </div>

          <p className="mt-3 text-sm">
            <span className="block font-semibold">{day}</span>
            <span className="tabular-nums text-ink-soft">
              {time(a.startAt)} – {time(a.endAt)}{tzLabel && <span className="text-muted"> · {tzLabel}</span>}
            </span>
          </p>

          <div className="mt-3 flex flex-wrap gap-1.5"><BookingChips a={a} /></div>

          <dl className="mt-5 space-y-3 border-t border-line pt-4">
            <Detail label="Customer">
              <span className="block truncate font-semibold">{a.customerName ?? '—'}</span>
              {a.customerPhone && (
                <a href={`tel:${a.customerPhone}`} className="tabular-nums text-brand-strong hover:underline">{a.customerPhone}</a>
              )}
            </Detail>
            {a.serviceAddress && (
              <Detail label="Address">
                <span className="flex items-start gap-1.5">
                  <Glyph name="pin" className="mt-0.5 h-3.5 w-3.5 text-muted" />
                  <span>{a.serviceAddress}</span>
                </span>
              </Detail>
            )}
            {Number(a.amount) > 0 && <Detail label="Amount">{moneyExact(a.amount, currency ?? 'USD')}</Detail>}
            {a.notes && (
              <Detail label="Notes"><p className="whitespace-pre-line text-ink-soft">{a.notes}</p></Detail>
            )}
          </dl>

          <div className="mt-5 flex flex-wrap gap-2 empty:hidden">
            <BookingActions a={a} busyId={busyId} onAction={run} />
          </div>
          {error && (
            <p role="alert" className="mt-3 rounded-xl bg-danger-soft px-3 py-2 text-xs font-semibold text-danger">{error}</p>
          )}
        </div>
      </motion.aside>
    </>
  )
}
