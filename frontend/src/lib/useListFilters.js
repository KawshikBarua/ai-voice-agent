import { useSearchParams } from 'react-router-dom'
import { useBusinessTimeZone } from './businessTime'
import { useDebounced } from './hooks'
import { resolveRange } from './dateRange'

/**
 * The search and date range of a list page, kept in the address bar: a filtered list survives a
 * refresh, the back button returns to it, and a link to it opens it the same way. `q` is the same
 * parameter the dashboard's search box already sends to /customers.
 *
 * `query` is what to send to the API — the search settled for 300ms so typing sends one request,
 * and the preset resolved to concrete days on the business's calendar.
 */
export function useListFilters({ dateFields } = {}) {
  const [params, setParams] = useSearchParams()
  const timeZone = useBusinessTimeZone()

  const search = params.get('q') ?? ''
  const preset = params.get('range') ?? 'all'
  const customFrom = params.get('from') ?? ''
  const customTo = params.get('to') ?? ''
  const dateField = dateFields?.some((f) => f.value === params.get('on'))
    ? params.get('on')
    : dateFields?.[0]?.value

  /** Writes the given keys, dropping any set to an empty value, without adding history entries
   *  for every keystroke. */
  const update = (changes) => setParams((current) => {
    const next = new URLSearchParams(current)
    for (const [key, value] of Object.entries(changes)) {
      if (value === undefined || value === null || value === '') next.delete(key)
      else next.set(key, value)
    }
    return next
  }, { replace: true })

  const term = useDebounced(search.trim())
  const range = resolveRange(preset, customFrom, customTo, timeZone)
  const hasRange = Boolean(range.from || range.to)

  return {
    search,
    preset,
    customFrom,
    customTo,
    dateField,
    range,
    active: Boolean(search.trim()) || hasRange,
    setSearch: (value) => update({ q: value }),
    setPreset: (value) => update(value === 'custom'
      // Opening a custom range starts from whatever the preset showed, so it can be adjusted
      // rather than typed again from nothing.
      ? { range: 'custom', from: customFrom || range.from, to: customTo || range.to }
      : { range: value === 'all' ? '' : value, from: '', to: '' }),
    setCustom: (from, to) => update({ range: 'custom', from, to }),
    setDateField: (value) => update({ on: value === dateFields?.[0]?.value ? '' : value }),
    clear: () => update({ q: '', range: '', from: '', to: '', on: '' }),
    /** Parameters for the API, and the part of a query key that changes the result. */
    query: {
      search: term || undefined,
      from: range.from,
      to: range.to,
      ...(dateFields && hasRange ? { dateField } : {}),
    },
  }
}
