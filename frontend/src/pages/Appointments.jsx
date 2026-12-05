import { Fragment, useMemo, useState } from 'react'
import { Link, useSearchParams } from 'react-router-dom'
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query'
import { api, unwrap } from '../api/client'
import { formatInZone, parseUtc, zonedParts, zonedToUtc } from '../lib/format'
import { addDays, todayIn } from '../lib/dateRange'
import { useBusinessTimeZone } from '../lib/businessTime'
import { DESKTOP, WIDE, useMediaQuery } from '../lib/hooks'
import {
  Card, CardTitle, PageHeader, PillButton, Avatar, EmptyState, Glyph, StatTile,
  compactAction, tableHead, tableCell,
} from '../components/ui'
import { BookingActions, BookingChips, useBookingAction } from '../components/booking'

const TONES = ['lavender', 'mint', 'cream']
const STATUSES = ['', 'Scheduled', 'Confirmed', 'Completed', 'Cancelled']

/** A booking that still takes up someone's time. Cancelled and missed ones are history. */
const isActive = (a) => a.status !== 'Cancelled' && a.status !== 'Missed'

const pad = (n) => String(n).padStart(2, '0')

/** The business-local calendar day of a moment, as 'yyyy-MM-dd'. */
function dayOf(value, timeZone) {
  const p = zonedParts(value, timeZone)
  return p ? `${p.year}-${pad(p.month)}-${pad(p.day)}` : null
}

const timeOf = (value, timeZone) => formatInZone(value, timeZone, { hour: 'numeric', minute: '2-digit' })

/** "Today", "Tomorrow", "Yesterday", or "Thu 4 Dec" — on the business's calendar. */
function dayLabel(value, timeZone, today) {
  const day = dayOf(value, timeZone)
  if (day === today) return 'Today'
  if (day === addDays(today, 1)) return 'Tomorrow'
  if (day === addDays(today, -1)) return 'Yesterday'
  return formatInZone(value, timeZone, { weekday: 'short', day: 'numeric', month: 'short' })
}

const firstName = (name) => (name ?? '').trim().split(/\s+/)[0]

function NewAppointmentForm({ onDone }) {
  const qc = useQueryClient()
  const timeZone = useBusinessTimeZone()
  const { data: customers } = useQuery({
    queryKey: ['customers', 'all'],
    queryFn: () => api.get('/customers', { params: { pageSize: 100 } }).then(unwrap),
  })
  const { data: services } = useQuery({
    queryKey: ['services'],
    queryFn: () => api.get('/services', { params: { pageSize: 100 } }).then(unwrap),
  })
  const { data: employees } = useQuery({
    queryKey: ['employees'],
    queryFn: () => api.get('/employees').then(unwrap),
  })
  // Only people who are actually taking bookings can be chosen; the rest are still on the roster
  // for their existing appointments.
  const bookable = (employees ?? []).filter((e) => e.isActive)

  const [form, setForm] = useState({ customerId: '', serviceId: '', employeeId: '', date: '', time: '09:00', notes: '' })
  const [error, setError] = useState('')

  const create = useMutation({
    mutationFn: (body) => api.post('/appointments', body).then(unwrap),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['appointments'] })
      qc.invalidateQueries({ queryKey: ['dashboard'] })
      onDone()
    },
    onError: (err) => setError(err.response?.data?.message ?? 'Failed to create appointment.'),
  })

  const submit = (e) => {
    e.preventDefault()
    const service = services?.items?.find((s) => s.id === Number(form.serviceId))
    // The time typed is a time at the business, not wherever this browser happens to be.
    const startAt = zonedToUtc(form.date, form.time, timeZone)
    const endAt = new Date(startAt.getTime() + (service?.durationMinutes ?? 30) * 60000)
    create.mutate({
      customerId: Number(form.customerId),
      serviceId: form.serviceId ? Number(form.serviceId) : null,
      // Left blank, the server hands it to whoever is on duty and free — the same choice the AI
      // makes on a call.
      employeeId: form.employeeId ? Number(form.employeeId) : null,
      startAt: startAt.toISOString(),
      endAt: endAt.toISOString(),
      amount: service?.minPrice ?? 0,
      notes: form.notes || null,
      status: 'Scheduled',
      paymentStatus: 'Unpaid',
    })
  }

  // min-w-0: date and time inputs have an intrinsic width that, as grid children, would push the
  // page wider than a small phone rather than shrinking to fit it.
  const input = 'w-full min-w-0 rounded-2xl border border-line bg-card px-4 py-2.5 text-base outline-none focus:border-ink'

  return (
    <form onSubmit={submit} className="grid gap-3 sm:grid-cols-2">
      <select required aria-label="Customer" className={input} value={form.customerId}
        onChange={(e) => setForm({ ...form, customerId: e.target.value })}>
        <option value="">Select customer…</option>
        {customers?.items?.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
      </select>
      <select aria-label="Service" className={input} value={form.serviceId}
        onChange={(e) => setForm({ ...form, serviceId: e.target.value })}>
        <option value="">Select service…</option>
        {services?.items?.map((s) => <option key={s.id} value={s.id}>{s.name}</option>)}
      </select>
      {bookable.length > 0 && (
        <select aria-label="Assigned to" className={`${input} sm:col-span-2`} value={form.employeeId}
          onChange={(e) => setForm({ ...form, employeeId: e.target.value })}>
          <option value="">Anyone who is free…</option>
          {bookable.map((e) => (
            <option key={e.id} value={e.id}>{e.name}{e.jobTitle ? ` — ${e.jobTitle}` : ''}</option>
          ))}
        </select>
      )}
      {/* Date and time carry a visible label: an empty date field shows only "mm/dd/yyyy" and
          the time a bare "09:00 AM", neither of which says what it is for. They share a row on a
          phone too, since they are one answer. */}
      <div className="grid grid-cols-2 gap-3 sm:contents">
        <label className="min-w-0">
          <span className="mb-1 block text-xs font-semibold text-ink-soft">Date</span>
          <input required type="date" className={input} value={form.date}
            onChange={(e) => setForm({ ...form, date: e.target.value })} />
        </label>
        <label className="min-w-0">
          <span className="mb-1 block text-xs font-semibold text-ink-soft">Time</span>
          <input required type="time" className={input} value={form.time}
            onChange={(e) => setForm({ ...form, time: e.target.value })} />
        </label>
      </div>
      <input aria-label="Notes" placeholder="Notes (optional)" className={`${input} sm:col-span-2`} value={form.notes}
        onChange={(e) => setForm({ ...form, notes: e.target.value })} />
      {error && <p className="text-xs font-medium text-danger sm:col-span-2">{error}</p>}
      <div className="flex flex-col gap-2 sm:flex-row sm:col-span-2">
        <PillButton type="submit" className="w-full sm:w-auto" disabled={create.isPending}>
          {create.isPending ? 'Saving…' : 'Book appointment'}
        </PillButton>
        <PillButton type="button" variant="light" className="w-full sm:w-auto" onClick={onDone}>
          Cancel
        </PillButton>
      </div>
    </form>
  )
}

/** Who, what and where — the lines under a booking's service name, in a card and in the table. */
function BookingLines({ a, showStaff = true }) {
  return (
    <>
      {showStaff && a.employeeName && (
        <p className="truncate text-xs text-muted">with <span className="font-semibold text-ink-soft">{a.employeeName}</span></p>
      )}
      {/* Truncated rather than wrapped: an address or a call note is context, and letting either
          run to three lines turned one booking into half a screen. */}
      {a.serviceAddress && (
        <p className="mt-0.5 flex items-center gap-1 text-xs text-muted">
          <Glyph name="pin" className="h-3 w-3" />
          <span className="truncate">{a.serviceAddress}</span>
        </p>
      )}
      {a.notes && <p className="truncate text-xs text-muted">{a.notes}</p>}
    </>
  )
}

/**
 * One booking as a card, for widths too narrow for the table.
 *
 * Three bands — who and when, the state chips, the actions. On a phone they stack in that order,
 * which is also the order they are read in; from sm the same three sit on one line.
 */
function AppointmentCard({ a, index, timeZone, today, busyId, onAction }) {
  return (
    <div className="flex flex-col gap-3 rounded-2xl bg-lavender/60 p-3.5 sm:flex-row sm:items-center sm:gap-4 sm:p-4">
      <div className="flex min-w-0 items-start gap-3 sm:flex-1 sm:items-center">
        <Avatar name={a.customerName ?? '?'} tone={TONES[index % 3]} />
        <div className="min-w-0 flex-1">
          <p className="truncate text-sm font-bold sm:text-base">{a.serviceName ?? 'Appointment'}</p>
          {/* The time carries the weight: it is what someone scans a list of bookings for. */}
          <p className="mt-0.5 truncate text-xs text-ink-soft">
            <span className="font-semibold text-ink">{dayLabel(a.startAt, timeZone, today)}, {timeOf(a.startAt, timeZone)}</span>
            <span className="px-1.5 text-muted">·</span>
            {a.customerName}
          </p>
          <p className="truncate text-xs text-muted">{a.customerPhone}</p>
          <BookingLines a={a} />
        </div>
      </div>

      {/*
        On a phone the state chips and the actions share one line at the foot of the card. That
        line wraps, so a booking carrying three actions drops them to a second line instead of
        running off the side of the card. From sm the wrapper dissolves (`contents`) and both are
        columns of the row again.
      */}
      <div className="flex flex-wrap items-center justify-between gap-2 sm:contents">
        <div className="flex min-w-0 flex-wrap items-center gap-1.5 sm:gap-2">
          <BookingChips a={a} />
        </div>
        {/* `grow` keeps the buttons against the right edge whether they sit beside the chips or
            on the line below them; shrink-0 only from sm, so on a phone the group can wrap. */}
        <div className="flex grow flex-wrap justify-end gap-2 sm:grow-0 sm:shrink-0">
          <BookingActions a={a} busyId={busyId} onAction={onAction} />
        </div>
      </div>
    </div>
  )
}

/**
 * The list as a table, once there is room for one. Every booking lines up — time under time,
 * status under status — which is what a list of thirty bookings is scanned by. The person it is
 * with gets a column of its own only on a wide screen; below that it is a line in the booking.
 */
function AppointmentTable({ items, timeZone, today, wide, busyId, onAction }) {
  return (
    <div className="overflow-hidden rounded-2xl border border-line">
      <table className="w-full table-fixed border-separate border-spacing-0 text-left text-sm">
        {/* Fixed widths for the short columns, so the booking — the column with the most to say —
            takes whatever the screen has left. (A max(rem, %) width on a <col> is ignored by
            browsers, which then share the table out equally.) */}
        <colgroup>
          <col className="w-[8rem]" />
          <col />
          {wide && <col className="w-[11rem]" />}
          {/* Wide enough on a big screen for Mark paid · Complete · Cancel on one line, and for
              Emergency beside Confirm area; narrower screens let them wrap instead. */}
          <col className={wide ? 'w-[15.5rem]' : 'w-[12rem]'} />
          <col className={wide ? 'w-[19rem]' : 'w-[17.5rem]'} />
        </colgroup>
        <thead className="bg-panel">
          <tr>
            <th scope="col" className={tableHead}>When</th>
            <th scope="col" className={tableHead}>Booking</th>
            {wide && <th scope="col" className={tableHead}>With</th>}
            <th scope="col" className={tableHead}>Status</th>
            <th scope="col" className={tableHead}><span className="sr-only">Actions</span></th>
          </tr>
        </thead>
        <tbody>
          {items.map((a, i) => (
            <tr key={a.id}
              className={`align-top transition-colors duration-150 hover:bg-panel/60 [&:last-child>td]:border-b-0 ${
                isActive(a) ? '' : 'text-ink-soft'
              }`}>
              <td className={tableCell}>
                <p className="font-semibold tabular-nums">{timeOf(a.startAt, timeZone)}</p>
                <p className="text-xs text-muted">{dayLabel(a.startAt, timeZone, today)}</p>
              </td>
              <td className={tableCell}>
                <div className="flex min-w-0 items-start gap-3">
                  <Avatar name={a.customerName ?? '?'} size="sm" tone={TONES[i % 3]} />
                  <div className="min-w-0 flex-1">
                    <p className="truncate font-semibold text-ink">{a.serviceName ?? 'Appointment'}</p>
                    <p className="truncate text-xs text-ink-soft">
                      {a.customerName}
                      {a.customerPhone && <><span className="px-1.5 text-muted">·</span><span className="tabular-nums">{a.customerPhone}</span></>}
                    </p>
                    <BookingLines a={a} showStaff={!wide} />
                  </div>
                </div>
              </td>
              {wide && (
                <td className={tableCell}>
                  {a.employeeName ? (
                    <span className="flex min-w-0 items-center gap-2">
                      <Avatar name={a.employeeName} size="sm" tone="ink" />
                      <span className="truncate font-medium">{a.employeeName}</span>
                    </span>
                  ) : (
                    <span className="text-xs text-muted">Not assigned</span>
                  )}
                </td>
              )}
              <td className={tableCell}>
                <div className="flex flex-wrap gap-1.5"><BookingChips a={a} /></div>
              </td>
              <td className={tableCell}>
                <div className="flex flex-wrap justify-end gap-2"><BookingActions a={a} busyId={busyId} onAction={onAction} /></div>
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  )
}

/** A line across the schedule at the present moment, so "what's next" needs no reading. */
function NowMarker({ timeZone }) {
  return (
    <li aria-hidden="true" className="flex items-center gap-2 px-3 py-1">
      <span className="text-2xs font-bold uppercase tracking-wide text-danger">Now · {timeOf(new Date(), timeZone)}</span>
      <span className="h-px flex-1 bg-danger/40" />
    </li>
  )
}

/**
 * Today's bookings in the order they happen, beside the list on a wide screen. The list is
 * ordered newest first and filtered; this answers the other question — what is the day like —
 * without leaving the page.
 */
function TodayAgenda({ items, loading, timeZone }) {
  const list = useMemo(
    () => (items ?? []).filter(isActive).sort((x, y) => parseUtc(x.startAt) - parseUtc(y.startAt)),
    [items],
  )
  const now = Date.now()
  const next = list.findIndex((a) => parseUtc(a.startAt).getTime() > now)

  return (
    <Card>
      <CardTitle
        title="Today"
        subtitle={formatInZone(new Date(), timeZone, { weekday: 'long', day: 'numeric', month: 'long' })}
        action={
          <Link to="/calendar" className="rounded-pill px-3 py-1 text-xs font-semibold text-brand-strong transition hover:bg-panel">
            Calendar →
          </Link>
        }
      />
      {loading && <EmptyState message="Loading today…" />}
      {!loading && list.length === 0 && <EmptyState message="Nothing booked today." />}
      {list.length > 0 && (
        <ol className="space-y-1.5">
          {list.map((a, i) => {
            const past = next === -1 || i < next
            return (
              <Fragment key={a.id}>
                {i === next && <NowMarker timeZone={timeZone} />}
                <li className={`flex items-start gap-3 rounded-2xl px-3 py-2.5 ${past ? 'opacity-60' : 'bg-panel'}`}>
                  <span className="w-[4.5rem] shrink-0 pt-px text-sm font-semibold tabular-nums">{timeOf(a.startAt, timeZone)}</span>
                  <div className="min-w-0 flex-1">
                    <p className="truncate text-sm font-semibold">{a.serviceName ?? 'Appointment'}</p>
                    <p className="truncate text-xs text-muted">
                      {a.customerName}{a.employeeName ? ` · ${firstName(a.employeeName)}` : ''}
                    </p>
                  </div>
                  {a.isEmergency && (
                    <span title="Emergency" className="mt-1.5 h-2 w-2 shrink-0 rounded-full bg-danger" />
                  )}
                </li>
              </Fragment>
            )
          })}
          {next === -1 && <NowMarker timeZone={timeZone} />}
        </ol>
      )}
    </Card>
  )
}

/** Bookings on each of the next seven days, as columns — the shape of the week at a glance. */
function WeekBars({ days }) {
  const most = Math.max(1, ...days.map((d) => d.n))
  return (
    <div className="flex items-end gap-1.5" role="img"
      aria-label={days.map((d) => `${d.name}: ${d.n}`).join(', ')}>
      {days.map((d) => (
        <div key={d.key} className="flex min-w-0 flex-1 flex-col items-center gap-1">
          <span
            className={`block w-full max-w-6 rounded-[4px] ${d.n ? 'bg-[var(--color-viz-fill)]' : 'bg-panel'}`}
            style={{ height: `${d.n ? 6 + (d.n / most) * 26 : 4}px` }}
          />
          <span className={`text-2xs ${d.today ? 'font-bold text-ink' : 'text-muted'}`}>{d.letter}</span>
        </div>
      ))}
    </div>
  )
}

/** Jobs per person today, as bars against the busiest of them. */
function TeamBars({ rows }) {
  const most = Math.max(1, ...rows.map((r) => r.count))
  return (
    <ul className="space-y-1.5">
      {rows.map((r) => (
        <li key={r.key} className="flex items-center gap-2 text-xs">
          <span className="w-16 shrink-0 truncate text-ink-soft">{r.name}</span>
          <span className="h-1.5 min-w-0 flex-1 rounded-full bg-panel">
            <span className="block h-full rounded-full bg-[var(--color-viz-fill)]" style={{ width: `${(r.count / most) * 100}%` }} />
          </span>
          <span className="w-4 shrink-0 text-right font-semibold tabular-nums">{r.count}</span>
        </li>
      ))}
    </ul>
  )
}

export default function Appointments() {
  const timeZone = useBusinessTimeZone()
  const isDesktop = useMediaQuery(DESKTOP)
  const isWide = useMediaQuery(WIDE)
  const [showForm, setShowForm] = useState(false)

  // The status filter lives in the address bar, so a filtered list survives a refresh and the
  // "Awaiting confirmation" tile (and the dashboard's tiles) can link straight to it.
  const [params, setParams] = useSearchParams()
  const status = params.get('status') ?? ''
  const setStatus = (value) => setParams(value ? { status: value } : {}, { replace: true })

  const { data, isLoading } = useQuery({
    queryKey: ['appointments', status],
    queryFn: () => api.get('/appointments', { params: { pageSize: 50, status: status || undefined } }).then(unwrap),
  })

  // The figures above the list come from the server's own date filter, not from the 50 rows on
  // screen, so a busy diary cannot make "today" look emptier than it is. Midnight is the
  // business's midnight, as on the dashboard.
  const today = todayIn(timeZone)
  const midnight = (day) => zonedToUtc(day, '00:00', timeZone).toISOString()
  const range = (days) => ({ from: midnight(today), to: midnight(addDays(today, days)), pageSize: 100 })

  const { data: todays, isLoading: todayLoading } = useQuery({
    queryKey: ['appointments', 'today', today, timeZone],
    queryFn: () => api.get('/appointments', { params: range(1) }).then(unwrap),
    refetchInterval: 60_000,
  })
  const { data: week } = useQuery({
    queryKey: ['appointments', 'week', today, timeZone],
    queryFn: () => api.get('/appointments', { params: range(7) }).then(unwrap),
  })
  // Upcoming and still Scheduled: the same figure as the sidebar badge, from the same request.
  const { data: counts } = useQuery({
    queryKey: ['sidebar-counts'],
    queryFn: () => api.get('/dashboard/counts').then(unwrap),
    refetchInterval: 60_000,
  })
  const { data: employees } = useQuery({
    queryKey: ['employees'],
    queryFn: () => api.get('/employees').then(unwrap),
  })

  const { run: action, busyId, error: actionError } = useBookingAction()

  // ---- the four figures ----
  const todayActive = (todays?.items ?? []).filter(isActive)
  const stillToCome = todayActive.filter((a) => parseUtc(a.startAt) > new Date()).length
  const weekActive = (week?.items ?? []).filter(isActive)
  // "+" when the server holds more than one page could carry: the count is a floor, not a guess.
  const more = (page) => (page && page.totalCount > page.items.length ? '+' : '')

  const busiest = (() => {
    const perDay = {}
    for (const a of weekActive) {
      const d = dayOf(a.startAt, timeZone)
      perDay[d] = (perDay[d] ?? 0) + 1
    }
    const [day, n] = Object.entries(perDay).sort((x, y) => y[1] - x[1] || x[0].localeCompare(y[0]))[0] ?? []
    if (!day) return null
    const label = day === today ? 'today'
      : day === addDays(today, 1) ? 'tomorrow'
        : new Date(`${day}T12:00:00Z`).toLocaleDateString(undefined, { weekday: 'long', timeZone: 'UTC' })
    return { label, n }
  })()

  const weekDays = Array.from({ length: 7 }, (_, i) => {
    const key = addDays(today, i)
    const noon = new Date(`${key}T12:00:00Z`)
    return {
      key,
      today: i === 0,
      letter: noon.toLocaleDateString(undefined, { weekday: 'narrow', timeZone: 'UTC' }),
      name: noon.toLocaleDateString(undefined, { weekday: 'long', timeZone: 'UTC' }),
      n: weekActive.filter((a) => dayOf(a.startAt, timeZone) === key).length,
    }
  })
  const nextUp = todayActive
    .filter((a) => parseUtc(a.startAt) > new Date())
    .sort((x, y) => parseUtc(x.startAt) - parseUtc(y.startAt))[0]
  // Unconfirmed and happening within two days: the ones worth a call today.
  const soon = weekActive.filter((a) => a.status === 'Scheduled' &&
    parseUtc(a.startAt) - Date.now() < 48 * 3600_000 && parseUtc(a.startAt) > new Date()).length

  const team = (employees ?? []).filter((e) => e.isActive)
  const teamRows = (() => {
    const rows = team.map((e) => ({
      key: e.id, name: firstName(e.name), count: todayActive.filter((a) => a.employeeId === e.id).length,
    }))
    const unassigned = todayActive.filter((a) => !a.employeeId).length
    if (unassigned) rows.push({ key: 'none', name: 'Unassigned', count: unassigned })
    return rows.sort((x, y) => y.count - x.count).slice(0, 3)
  })()
  const peopleBooked = team.filter((e) => todayActive.some((a) => a.employeeId === e.id)).length

  const items = data?.items ?? []
  const total = data?.totalCount ?? items.length

  return (
    <div className="w-full">
      <PageHeader
        title="Appointments"
        action={
          <PillButton className={compactAction} onClick={() => setShowForm((v) => !v)}>
            <span className="sm:hidden">+ New</span>
            <span className="hidden sm:inline">+ New Appointment</span>
          </PillButton>
        }
      />

      {/* Two-up from the narrowest phone, four across once the content column can hold them. */}
      <div className="mb-4 grid grid-cols-2 gap-3 sm:mb-5 sm:gap-4 @4xl:grid-cols-4">
        <StatTile
          featured
          label="Today"
          value={`${todayActive.length}${more(todays)}`}
          unit={todayActive.length === 1 ? 'booking' : 'bookings'}
          footnote={
            !todays ? null
              : todayActive.length === 0 ? 'Nothing booked today'
                : stillToCome === 0 ? 'All done for the day'
                  : `${stillToCome} still to come`
          }
        >
          {nextUp && (
            <p className="truncate text-xs">
              <span className="opacity-70">Next </span>
              <span className="font-semibold">{timeOf(nextUp.startAt, timeZone)} · {nextUp.serviceName ?? 'Appointment'}</span>
            </p>
          )}
        </StatTile>
        <StatTile
          label="Next 7 days"
          value={`${weekActive.length}${more(week)}`}
          unit={weekActive.length === 1 ? 'booking' : 'bookings'}
          footnote={busiest ? `Busiest ${busiest.label} · ${busiest.n}` : 'Nothing booked yet'}
        >
          {week && <WeekBars days={weekDays} />}
        </StatTile>
        <StatTile
          label="Awaiting confirmation"
          value={counts?.appointments ?? '—'}
          unit="upcoming"
          to="/appointments?status=Scheduled"
          footnote={soon ? `${soon} within the next 48 hours` : 'Booked, not confirmed yet'}
        />
        {team.length > 0 ? (
          <StatTile
            label="Team today"
            value={`${peopleBooked} of ${team.length}`}
            unit="booked"
            footnote={peopleBooked ? null : 'No one is booked today'}
          >
            {peopleBooked > 0 && <TeamBars rows={teamRows} />}
          </StatTile>
        ) : (
          <StatTile
            label="Completed today"
            value={todayActive.filter((a) => a.status === 'Completed').length}
            unit={`of ${todayActive.length}`}
            footnote="Add your team in Settings to share out bookings"
          />
        )}
      </div>

      {/* On a very wide screen today's schedule sits beside the list; below that it would only
          squeeze the table, and the Today tile above already says how the day looks. */}
      <div className="grid items-start gap-4 sm:gap-5 @min-[96rem]:grid-cols-[minmax(0,1fr)_22rem]">
        <div className="min-w-0 space-y-4 sm:space-y-5">
          {showForm && (
            <Card>
              <CardTitle title="New appointment" />
              {/* Held to a form's width: stretched across a wide table the selects ran to 600px. */}
              <div className="max-w-3xl">
                <NewAppointmentForm onDone={() => setShowForm(false)} />
              </div>
            </Card>
          )}

          <Card>
            {/*
              Wrapped, not swipeable. A filter you cannot see is a filter nobody uses, and there is
              nothing on screen to say the row scrolls — so "Cancelled" would simply be missing on a
              phone. Two short lines of pills costs a few pixels of height and hides nothing.
            */}
            <div className="mb-4 flex flex-wrap items-center justify-between gap-x-4 gap-y-2">
              <div className="flex flex-wrap gap-2">
                {STATUSES.map((sVal) => (
                  <button key={sVal} onClick={() => setStatus(sVal)} aria-pressed={status === sVal}
                    className={`shrink-0 rounded-pill px-3.5 py-2 text-xs font-semibold transition sm:py-1.5 ${
                      status === sVal ? 'bg-ink text-on-ink' : 'bg-panel text-ink-soft hover:bg-line'
                    }`}>
                    {sVal || 'All'}
                  </button>
                ))}
              </div>
              {!isLoading && items.length > 0 && (
                <p className="text-xs text-muted">
                  {total > items.length ? `Latest ${items.length} of ${total}` : `${total} ${total === 1 ? 'appointment' : 'appointments'}`}
                </p>
              )}
            </div>

            {actionError && (
              <p className="mb-3 rounded-2xl bg-danger-soft px-4 py-2.5 text-sm font-medium text-danger">
                {actionError}
              </p>
            )}

            {isLoading && <EmptyState message="Loading appointments…" />}
            {!isLoading && !items.length && <EmptyState message="No appointments found." />}

            {items.length > 0 && (isDesktop ? (
              <AppointmentTable items={items} timeZone={timeZone} today={today} wide={isWide}
                busyId={busyId} onAction={action} />
            ) : (
              <div className="space-y-3">
                {items.map((a, i) => (
                  <AppointmentCard key={a.id} a={a} index={i} timeZone={timeZone} today={today}
                    busyId={busyId} onAction={action} />
                ))}
              </div>
            ))}
          </Card>
        </div>

        <aside className="hidden @min-[96rem]:sticky @min-[96rem]:top-0 @min-[96rem]:block">
          <TodayAgenda items={todays?.items} loading={todayLoading} timeZone={timeZone} />
        </aside>
      </div>
    </div>
  )
}
