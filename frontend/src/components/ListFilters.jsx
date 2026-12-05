import { DATE_PRESETS, describeRange } from '../lib/dateRange'

/** One height and one shape for every control in the bar, so a select and a date box beside the
 *  search read as a single row. */
const control =
  'min-h-10 rounded-pill bg-panel text-sm text-ink transition focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-brand-strong/40'

const Arrow = () => (
  <svg aria-hidden="true" viewBox="0 0 20 20" fill="none" stroke="currentColor" strokeWidth="1.75"
    className="pointer-events-none absolute right-3 top-1/2 size-4 -translate-y-1/2 text-muted @md:right-3.5">
    <path d="M6 8l4 4 4-4" strokeLinecap="round" strokeLinejoin="round" />
  </svg>
)

/** A native select — the phone's own picker on a phone — dressed as a pill. */
function FilterSelect({ label, value, onChange, children, className = '' }) {
  return (
    <label className={`relative min-w-0 ${className}`}>
      <span className="sr-only">{label}</span>
      <select value={value} onChange={(e) => onChange(e.target.value)}
        className={`${control} w-full cursor-pointer appearance-none pl-3.5 pr-8 font-semibold @md:pl-4 @md:pr-9`}>
        {children}
      </select>
      <Arrow />
    </label>
  )
}

function DayInput({ label, value, onChange, min, max }) {
  return (
    <label className="min-w-0 flex-1 @4xl:w-40 @4xl:flex-none">
      <span className="sr-only">{label}</span>
      <input type="date" value={value} min={min} max={max} onChange={(e) => onChange(e.target.value)}
        className={`${control} w-full min-w-0 px-3 tabular-nums @md:px-4`} />
    </label>
  )
}

/**
 * Search and date range above a list.
 *
 * Laid out by the width it is given (a container query), not the window's: one row on a wide
 * card; on a phone the search takes its own row and the range controls share the next, so
 * nothing is squeezed below a usable size. "Custom range" adds the two day boxes, inline when
 * there is room and on their own row when there is not.
 *
 * `filters` comes from useListFilters. `dateFields`, when given, lets the range apply to one of
 * several dates (a customer's last visit, or when they were added); it only appears once a range
 * is chosen, because before that it changes nothing.
 */
export default function ListFilters({ filters: f, placeholder, dateFields, noun }) {
  const rangeText = describeRange(f.range)
  const fieldLabel = dateFields?.find((d) => d.value === f.dateField)?.label

  return (
    <div className="@container mb-4">
      <div className="flex flex-wrap items-center gap-2">
        <div role="search"
          className={`${control} flex min-w-0 basis-full items-center gap-2 px-4 focus-within:ring-2 focus-within:ring-brand-strong/40 @2xl:min-w-[16rem] @2xl:flex-1 @2xl:basis-0`}>
          <svg viewBox="0 0 24 24" className="h-4 w-4 shrink-0 text-muted" fill="none" stroke="currentColor" strokeWidth="2" aria-hidden="true">
            <circle cx="11" cy="11" r="7" /><path d="m21 21-4.3-4.3" />
          </svg>
          <input
            type="search"
            aria-label={placeholder}
            placeholder={placeholder}
            className="min-w-0 flex-1 self-stretch bg-transparent outline-none placeholder:text-muted focus-visible:outline-none [&::-webkit-search-cancel-button]:hidden"
            maxLength={100}
            value={f.search}
            onChange={(e) => f.setSearch(e.target.value)}
          />
          {f.search && (
            <button type="button" onClick={() => f.setSearch('')} aria-label="Clear search"
              className="-mr-1.5 grid size-7 shrink-0 place-items-center rounded-full text-muted transition hover:bg-line hover:text-ink">
              <svg viewBox="0 0 24 24" className="size-3.5" fill="none" stroke="currentColor" strokeWidth="2.2" aria-hidden="true">
                <path d="M6 6l12 12M18 6 6 18" strokeLinecap="round" />
              </svg>
            </button>
          )}
        </div>

        {dateFields && f.preset !== 'all' && (
          <FilterSelect label="Date to filter on" value={f.dateField} onChange={f.setDateField}
            className="flex-1 @2xl:w-36 @2xl:flex-none">
            {dateFields.map((d) => <option key={d.value} value={d.value}>{d.label}</option>)}
          </FilterSelect>
        )}

        <FilterSelect label="Date range" value={f.preset} onChange={f.setPreset}
          className="flex-1 @2xl:w-44 @2xl:flex-none">
          {DATE_PRESETS.map((p) => <option key={p.id} value={p.id}>{p.label}</option>)}
        </FilterSelect>

        {/* After Clear on a narrow card, so Clear stays on the row with the selects instead of
            dropping alone onto a line of its own beneath the two day boxes. */}
        {f.preset === 'custom' && (
          <div className="order-last flex min-w-0 basis-full items-center gap-2 @4xl:order-none @4xl:basis-auto">
            <DayInput label="From" value={f.customFrom} max={f.customTo || undefined}
              onChange={(v) => f.setCustom(v, f.customTo)} />
            <span className="shrink-0 text-sm text-muted">to</span>
            <DayInput label="To" value={f.customTo} min={f.customFrom || undefined}
              onChange={(v) => f.setCustom(f.customFrom, v)} />
          </div>
        )}

        {/* On a narrow card Clear moves into the line below, so the two selects can share the
            row at a width their labels fit in. */}
        {f.active && (
          <button type="button" onClick={f.clear}
            className="hidden min-h-10 shrink-0 rounded-pill px-3.5 text-sm font-semibold text-ink-soft transition hover:bg-panel hover:text-ink @2xl:inline-block">
            Clear
          </button>
        )}
      </div>

      {/* There is no total to show (the list pages by cursor), so this says what the list is
          narrowed to instead — the thing that is easy to forget once you scroll. */}
      {f.active && (
        <p className="mt-2.5 px-1 text-xs text-muted" aria-live="polite">
          Showing {noun}
          {rangeText && <> · {fieldLabel ? `${fieldLabel.toLowerCase()} ` : ''}{rangeText}</>}
          {f.query.search && <> · matching “{f.query.search}”</>}
          <button type="button" onClick={f.clear}
            className="ml-2 font-semibold text-brand-strong underline-offset-2 hover:underline @2xl:hidden">
            Clear
          </button>
        </p>
      )}
    </div>
  )
}
