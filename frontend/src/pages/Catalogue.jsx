import { Fragment, useState } from 'react'
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query'
import { api, unwrap } from '../api/client'
import { useAuthStore } from '../store/auth'
import {
  Card, CardTitle, PageHeader, PillButton, Chip, EmptyState, DangerButton, StatTile, tableHead, tableCell,
} from '../components/ui'
import { currencySymbol, minutes } from '../lib/format'
import { DESKTOP, WIDE, useMediaQuery } from '../lib/hooks'

const input = 'w-full rounded-2xl border border-line bg-card px-4 py-2.5 text-base outline-none focus:border-ink'
const label = 'mb-1.5 block text-xs font-semibold text-ink-soft'

/** A price as the business's customers see it: "$89", not "USD 89" — and "$29.95", not "$30":
 *  a price list is the one place a rounded figure is simply wrong. */
const price = (n, currency) => {
  const v = Number(n) || 0
  const cents = Math.round(v * 100) % 100 !== 0
  return `${currencySymbol(currency || 'USD')}${v.toLocaleString(undefined, {
    minimumFractionDigits: cents ? 2 : 0, maximumFractionDigits: 2,
  })}`
}

/** "$120 – $280", or a single figure when there is no range. */
const priceRange = (s, currency) =>
  `${price(s.minPrice, currency)}${s.maxPrice > s.minPrice ? ` – ${price(s.maxPrice, currency)}` : ''}`

/** Listed, but nothing to sell. */
const outOfStock = (p) => p.isActive && (!p.isAvailable || p.quantity <= 0)

const BLANK_SERVICE = {
  name: '', description: '', durationMinutes: 30,
  minPrice: 0, maxPrice: 0, isEmergency: false, isAvailable: true,
}
const BLANK_PRODUCT = {
  name: '', sku: '', description: '', category: '',
  price: 0, quantity: 0, isAvailable: true, isActive: true,
}

/** Editing the catalogue re-syncs the agent, so changes reach callers automatically. */
function SyncNote() {
  return (
    <p className="mb-5 max-w-2xl text-sm text-ink-soft">
      These feed the “Services and pricing” and “Product catalogue” documents your AI reads on
      calls, and are the source of truth for the quote tools — so the AI never invents a price.
      Your AI agent uses changes from its next call.
    </p>
  )
}

function Field({ label: text, children, className = '' }) {
  return (
    <div className={className}>
      <label className={label}>{text}</label>
      {children}
    </div>
  )
}

function Toggle({ checked, onChange, children }) {
  return (
    <label className="flex items-center gap-2 text-sm">
      <input type="checkbox" checked={!!checked} onChange={(e) => onChange(e.target.checked)}
        className="h-4 w-4 rounded border-line" />
      {children}
    </label>
  )
}

function ServiceForm({ initial, onCancel, onSubmit, pending }) {
  const [form, setForm] = useState(initial)
  const set = (k) => (e) => setForm({ ...form, [k]: e.target.value })
  const setNum = (k) => (e) => setForm({ ...form, [k]: Number(e.target.value) || 0 })

  return (
    <form onSubmit={(e) => { e.preventDefault(); onSubmit(form) }} className="grid gap-3 sm:grid-cols-2">
      <Field label="Service name" className="sm:col-span-2">
        <input required className={input} value={form.name} onChange={set('name')}
          placeholder="e.g. Cleaning" />
      </Field>
      <Field label="Description" className="sm:col-span-2">
        <textarea rows={2} className={input} value={form.description ?? ''} onChange={set('description')}
          placeholder="What this service includes — the AI reads this to answer questions" />
      </Field>
      <Field label="Duration (minutes)">
        <input type="number" inputMode="numeric" min="5" step="5" className={input}
          value={form.durationMinutes} onChange={setNum('durationMinutes')} />
      </Field>
      <Field label="Price from">
        <input type="number" inputMode="decimal" min="0" step="0.01" className={input}
          value={form.minPrice} onChange={setNum('minPrice')} />
      </Field>
      <Field label="Price to">
        <input type="number" inputMode="decimal" min="0" step="0.01" className={input}
          value={form.maxPrice} onChange={setNum('maxPrice')} />
      </Field>
      <div className="flex flex-wrap items-end gap-x-4 gap-y-2">
        <Toggle checked={form.isAvailable} onChange={(v) => setForm({ ...form, isAvailable: v })}>
          Bookable
        </Toggle>
        <Toggle checked={form.isEmergency} onChange={(v) => setForm({ ...form, isEmergency: v })}>
          Emergency / same-day
        </Toggle>
      </div>
      <div className="flex gap-2 sm:col-span-2">
        <PillButton type="submit" disabled={pending}>{pending ? 'Saving…' : 'Save service'}</PillButton>
        <PillButton type="button" variant="light" onClick={onCancel}>Cancel</PillButton>
      </div>
    </form>
  )
}

function ProductForm({ initial, onCancel, onSubmit, pending }) {
  const [form, setForm] = useState(initial)
  const set = (k) => (e) => setForm({ ...form, [k]: e.target.value })
  const setNum = (k) => (e) => setForm({ ...form, [k]: Number(e.target.value) || 0 })

  return (
    <form onSubmit={(e) => { e.preventDefault(); onSubmit(form) }} className="grid gap-3 sm:grid-cols-2">
      <Field label="Product name">
        <input required className={input} value={form.name} onChange={set('name')}
          placeholder="e.g. Ibuprofen 200mg" />
      </Field>
      <Field label="SKU">
        <input className={input} value={form.sku ?? ''} onChange={set('sku')} placeholder="Optional" />
      </Field>
      <Field label="Category">
        <input className={input} value={form.category ?? ''} onChange={set('category')}
          placeholder="e.g. Medication" />
      </Field>
      <Field label="Price">
        <input type="number" inputMode="decimal" min="0" step="0.01" className={input} value={form.price} onChange={setNum('price')} />
      </Field>
      <Field label="Quantity in stock">
        <input type="number" inputMode="numeric" min="0" className={input} value={form.quantity} onChange={setNum('quantity')} />
      </Field>
      <div className="flex flex-wrap items-end gap-x-4 gap-y-2">
        <Toggle checked={form.isAvailable} onChange={(v) => setForm({ ...form, isAvailable: v })}>
          In stock
        </Toggle>
        <Toggle checked={form.isActive} onChange={(v) => setForm({ ...form, isActive: v })}>
          Listed
        </Toggle>
      </div>
      <Field label="Description" className="sm:col-span-2">
        <textarea rows={2} className={input} value={form.description ?? ''} onChange={set('description')} />
      </Field>
      <div className="flex gap-2 sm:col-span-2">
        <PillButton type="submit" disabled={pending}>{pending ? 'Saving…' : 'Save product'}</PillButton>
        <PillButton type="button" variant="light" onClick={onCancel}>Cancel</PillButton>
      </div>
    </form>
  )
}

function useCrud(resource, queryKey) {
  const qc = useQueryClient()
  // The catalogue drives the generated knowledge documents, so refresh that preview too.
  const invalidate = () => {
    qc.invalidateQueries({ queryKey: [queryKey] })
    qc.invalidateQueries({ queryKey: ['final-prompt'] })
  }
  return {
    create: useMutation({ mutationFn: (b) => api.post(`/${resource}`, b).then(unwrap), onSuccess: invalidate }),
    update: useMutation({ mutationFn: ({ id, ...b }) => api.put(`/${resource}/${id}`, b).then(unwrap), onSuccess: invalidate }),
    remove: useMutation({ mutationFn: (id) => api.delete(`/${resource}/${id}`), onSuccess: invalidate }),
  }
}

function RowActions({ onEdit, onDelete, editing }) {
  return (
    <div className="flex shrink-0 justify-end gap-1">
      <button onClick={onEdit} aria-expanded={editing}
        className={`rounded-pill px-3 py-1 text-xs font-semibold text-ink transition hover:bg-line active:scale-[0.97] ${
          editing ? 'bg-line' : ''
        }`}>
        {editing ? 'Close' : 'Edit'}
      </button>
      <DangerButton onConfirm={onDelete}>Delete</DangerButton>
    </div>
  )
}

/** One item as a card, for widths too narrow for the table. */
function Row({ title, meta, chips, actions }) {
  return (
    /* The actions sit under the text on a phone, at the right, where they do not squeeze the
       description into a narrow column; from sm they return to the end of the row. */
    <div className="flex flex-col gap-2 rounded-2xl bg-panel p-4 sm:flex-row sm:items-start sm:gap-4">
      <div className="min-w-0 flex-1">
        <div className="mb-1 flex flex-wrap items-center gap-2">
          <p className="text-base font-bold">{title}</p>
          {chips}
        </div>
        <p className="text-sm text-ink-soft">{meta}</p>
      </div>
      {actions}
    </div>
  )
}

/**
 * The catalogue as a table, once there is room for one: prices and lengths in right-aligned
 * columns so they can be compared down the page, which a line of running text never allowed.
 * `columns` are { label, width, right }; a column with no label is announced by `sr` only.
 */
function CatalogueTable({ columns, children }) {
  return (
    <div className="overflow-hidden rounded-2xl border border-line">
      <table className="w-full table-fixed border-separate border-spacing-0 text-left text-sm">
        {/* Fixed widths for the short columns; the name takes the rest. */}
        <colgroup>
          {columns.map((c, i) => <col key={i} className={c.width ?? ''} />)}
        </colgroup>
        <thead className="bg-panel">
          <tr>
            {columns.map((c, i) => (
              <th key={i} scope="col" className={`${tableHead} ${c.right ? 'text-right' : ''}`}>
                {c.label ?? <span className="sr-only">{c.sr}</span>}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>{children}</tbody>
      </table>
    </div>
  )
}

const rowClass = (open) =>
  `align-top transition-colors duration-150 hover:bg-panel/60 [&:last-child>td]:border-b-0 ${open ? 'bg-panel' : ''}`

/** The form for an item, opened in place under its row rather than at the top of a long list. */
function EditRow({ span, children }) {
  return (
    <tr>
      <td colSpan={span} className={`${tableCell} bg-panel`}>
        <div className="max-w-3xl">{children}</div>
      </td>
    </tr>
  )
}

/**
 * The catalogue in four numbers, each one something the AI acts on: what it can book, the prices
 * it can quote, and what it will have to tell a caller is unavailable.
 */
function CatalogueSummary({ currency, productsEnabled }) {
  const { data: services } = useQuery({
    queryKey: ['services'],
    queryFn: () => api.get('/services').then(unwrap),
  })
  const { data: products } = useQuery({
    queryKey: ['products'],
    queryFn: () => api.get('/products').then(unwrap),
    enabled: productsEnabled,
  })

  const s = services?.items ?? []
  const bookable = s.filter((x) => x.isAvailable)
  const hidden = s.length - bookable.length
  const low = bookable.length ? Math.min(...bookable.map((x) => Number(x.minPrice) || 0)) : null
  const high = bookable.length ? Math.max(...bookable.map((x) => Math.max(Number(x.maxPrice) || 0, Number(x.minPrice) || 0))) : null
  const shortest = bookable.length ? Math.min(...bookable.map((x) => x.durationMinutes)) : null
  const longest = bookable.length ? Math.max(...bookable.map((x) => x.durationMinutes)) : null

  const p = products?.items ?? []
  const listed = p.filter((x) => x.isActive)
  const empty = p.filter(outOfStock)
  const sameDay = bookable.filter((x) => x.isEmergency).length

  return (
    <div className="mb-4 grid grid-cols-2 gap-3 sm:mb-5 sm:gap-4 @4xl:grid-cols-4">
      <StatTile
        featured
        label="Bookable services"
        value={services ? bookable.length : '—'}
        unit={services ? `of ${s.length}` : null}
        footnote={!services ? null : hidden ? `${hidden} the AI won't book` : 'All open to callers'}
      />
      <StatTile
        label="Prices from"
        value={low == null ? '—' : price(low, currency)}
        unit={high != null && high > low ? `to ${price(high, currency)}` : null}
        footnote={shortest == null ? 'No bookable services yet'
          : shortest === longest ? `Every job ${minutes(shortest)}`
            : `Jobs run ${minutes(shortest)} to ${minutes(longest)}`}
      />
      {productsEnabled ? (
        <>
          <StatTile
            label="Products listed"
            value={products ? listed.length : '—'}
            unit={products ? `of ${p.length}` : null}
            footnote={!products ? null : p.length - listed.length ? `${p.length - listed.length} unlisted` : 'All listed'}
          />
          <StatTile
            label="Out of stock"
            value={products ? empty.length : '—'}
            unit={empty.length === 1 ? 'item' : 'items'}
            footnote={!products ? null : empty.length ? 'Listed, but none to sell' : 'Everything listed is in stock'}
          />
        </>
      ) : (
        <>
          <StatTile
            label="Same-day services"
            value={services ? sameDay : '—'}
            unit={sameDay === 1 ? 'service' : 'services'}
            footnote="Marked emergency / same-day"
          />
          <StatTile
            label="Services in total"
            value={services ? s.length : '—'}
            footnote="Including any not open for booking"
          />
        </>
      )}
    </div>
  )
}

function ServicesSection({ currency, canManage, isDesktop }) {
  const [editing, setEditing] = useState(null) // null | 'new' | service object
  const { data, isLoading, error } = useQuery({
    queryKey: ['services'],
    queryFn: () => api.get('/services').then(unwrap),
  })
  const { create, update, remove } = useCrud('services', 'services')

  const submit = (form) => {
    const done = () => setEditing(null)
    if (editing === 'new') create.mutate(form, { onSuccess: done })
    else update.mutate({ ...form, id: editing.id }, { onSuccess: done })
  }
  const toggle = (s) => setEditing((cur) => (cur?.id === s.id ? null : s))
  const form = (initial, key) => (
    <ServiceForm key={key} initial={initial} onCancel={() => setEditing(null)} onSubmit={submit}
      pending={create.isPending || update.isPending} />
  )

  const items = data?.items ?? []
  const chips = (s) => (
    <>
      {s.isAvailable ? <Chip tone="mint">Bookable</Chip> : <Chip tone="red">Not bookable</Chip>}
      {s.isEmergency && <Chip tone="cream">Emergency</Chip>}
    </>
  )
  const actions = (s) => canManage && (
    <RowActions editing={editing?.id === s.id} onEdit={() => toggle(s)} onDelete={() => remove.mutate(s.id)} />
  )
  const columns = [
    { label: 'Service' },
    { label: 'Length', width: 'w-[7rem]', right: true },
    { label: 'Price', width: 'w-[11rem]', right: true },
    { label: 'Status', width: 'w-[13rem]' },
    ...(canManage ? [{ sr: 'Actions', width: 'w-[10rem]' }] : []),
  ]

  return (
    <Card className="mb-5">
      <CardTitle
        title="Services and pricing"
        subtitle="What customers can book, and what it costs"
        action={canManage && (
          <PillButton onClick={() => setEditing(editing === 'new' ? null : 'new')}>
            {editing === 'new' ? 'Close' : '+ New Service'}
          </PillButton>
        )}
      />

      {editing === 'new' && (
        <div className="mb-4 rounded-2xl bg-panel p-4">
          <div className="max-w-3xl">{form(BLANK_SERVICE, 'new')}</div>
        </div>
      )}

      {isLoading && <EmptyState message="Loading services…" />}
      {error && <EmptyState message="Could not load services. Please retry." />}
      {!isLoading && !error && !items.length && (
        <EmptyState message="No services yet. Add what your business offers so the AI can book and quote it." />
      )}

      {items.length > 0 && (isDesktop ? (
        <CatalogueTable columns={columns}>
          {items.map((s) => (
            <Fragment key={s.id}>
              <tr className={rowClass(editing?.id === s.id)}>
                <td className={tableCell}>
                  <p className="font-semibold">{s.name}</p>
                  {s.description && <p className="mt-0.5 line-clamp-2 text-xs text-muted">{s.description}</p>}
                </td>
                <td className={`${tableCell} text-right tabular-nums text-ink-soft`}>{minutes(s.durationMinutes)}</td>
                <td className={`${tableCell} text-right font-semibold tabular-nums`}>{priceRange(s, currency)}</td>
                <td className={tableCell}><div className="flex flex-wrap gap-1.5">{chips(s)}</div></td>
                {canManage && <td className={tableCell}>{actions(s)}</td>}
              </tr>
              {editing?.id === s.id && <EditRow span={columns.length}>{form(s, s.id)}</EditRow>}
            </Fragment>
          ))}
        </CatalogueTable>
      ) : (
        <div className="space-y-3">
          {items.map((s) => (editing?.id === s.id ? (
            <div key={s.id} className="rounded-2xl bg-panel p-4">{form(s, s.id)}</div>
          ) : (
            <Row
              key={s.id}
              title={s.name}
              chips={<>
                {!s.isAvailable && <Chip tone="red">Not bookable</Chip>}
                {s.isEmergency && <Chip tone="cream">Emergency</Chip>}
              </>}
              meta={`${priceRange(s, currency)} · ${minutes(s.durationMinutes)}` + (s.description ? ` · ${s.description}` : '')}
              actions={actions(s)}
            />
          )))}
        </div>
      ))}
    </Card>
  )
}

function ProductsSection({ currency, canManage, isDesktop, isWide }) {
  const [editing, setEditing] = useState(null)
  const { data, isLoading, error } = useQuery({
    queryKey: ['products'],
    queryFn: () => api.get('/products').then(unwrap),
  })
  const { create, update, remove } = useCrud('products', 'products')

  const submit = (form) => {
    const done = () => setEditing(null)
    if (editing === 'new') create.mutate(form, { onSuccess: done })
    else update.mutate({ ...form, id: editing.id }, { onSuccess: done })
  }
  const toggle = (p) => setEditing((cur) => (cur?.id === p.id ? null : p))
  const form = (initial, key) => (
    <ProductForm key={key} initial={initial} onCancel={() => setEditing(null)} onSubmit={submit}
      pending={create.isPending || update.isPending} />
  )

  const items = data?.items ?? []
  const status = (p) => (
    !p.isActive ? <Chip tone="red">Unlisted</Chip>
      : outOfStock(p) ? <Chip tone="cream">Out of stock</Chip>
        : <Chip tone="mint">Listed</Chip>
  )
  const actions = (p) => canManage && (
    <RowActions editing={editing?.id === p.id} onEdit={() => toggle(p)} onDelete={() => remove.mutate(p.id)} />
  )
  // SKU and category get columns of their own only when there is room; below that they are a
  // line under the product's name, where they still read.
  const columns = [
    { label: 'Product' },
    ...(isWide ? [{ label: 'SKU', width: 'w-[9rem]' }, { label: 'Category', width: 'w-[10rem]' }] : []),
    { label: 'Price', width: 'w-[8rem]', right: true },
    { label: 'In stock', width: 'w-[7rem]', right: true },
    { label: 'Status', width: 'w-[9rem]' },
    ...(canManage ? [{ sr: 'Actions', width: 'w-[10rem]' }] : []),
  ]

  return (
    <Card>
      <CardTitle
        title="Product catalogue"
        subtitle="Items you sell, with price and stock"
        action={canManage && (
          <PillButton onClick={() => setEditing(editing === 'new' ? null : 'new')}>
            {editing === 'new' ? 'Close' : '+ New Product'}
          </PillButton>
        )}
      />

      {editing === 'new' && (
        <div className="mb-4 rounded-2xl bg-panel p-4">
          <div className="max-w-3xl">{form(BLANK_PRODUCT, 'new')}</div>
        </div>
      )}

      {isLoading && <EmptyState message="Loading products…" />}
      {error && <EmptyState message="Could not load products. Please retry." />}
      {!isLoading && !error && !items.length && (
        <EmptyState message="No products yet. Add anything you sell so the AI can quote it accurately." />
      )}

      {items.length > 0 && (isDesktop ? (
        <CatalogueTable columns={columns}>
          {items.map((p) => (
            <Fragment key={p.id}>
              <tr className={rowClass(editing?.id === p.id)}>
                <td className={tableCell}>
                  <p className="font-semibold">{p.name}</p>
                  {!isWide && (p.sku || p.category) && (
                    <p className="mt-0.5 flex flex-wrap items-center gap-x-2 text-xs text-ink-soft">
                      {p.category && <span>{p.category}</span>}
                      {p.sku && <span className="tabular-nums text-muted">SKU {p.sku}</span>}
                    </p>
                  )}
                  {p.description && <p className="mt-0.5 line-clamp-1 text-xs text-muted">{p.description}</p>}
                </td>
                {isWide && (
                  <>
                    <td className={`${tableCell} truncate tabular-nums text-ink-soft`}>{p.sku || <span className="text-muted">—</span>}</td>
                    <td className={tableCell}>{p.category ? <Chip tone="lavender">{p.category}</Chip> : <span className="text-muted">—</span>}</td>
                  </>
                )}
                <td className={`${tableCell} text-right font-semibold tabular-nums`}>{price(p.price, currency)}</td>
                <td className={`${tableCell} text-right tabular-nums ${p.quantity <= 0 ? 'font-semibold text-danger' : ''}`}>
                  {p.quantity}
                </td>
                <td className={tableCell}>{status(p)}</td>
                {canManage && <td className={tableCell}>{actions(p)}</td>}
              </tr>
              {editing?.id === p.id && <EditRow span={columns.length}>{form(p, p.id)}</EditRow>}
            </Fragment>
          ))}
        </CatalogueTable>
      ) : (
        <div className="space-y-3">
          {items.map((p) => (editing?.id === p.id ? (
            <div key={p.id} className="rounded-2xl bg-panel p-4">{form(p, p.id)}</div>
          ) : (
            <Row
              key={p.id}
              title={p.name}
              chips={<>
                {p.category && <Chip tone="lavender">{p.category}</Chip>}
                {!p.isActive && <Chip tone="red">Unlisted</Chip>}
                {outOfStock(p) && <Chip tone="cream">Out of stock</Chip>}
              </>}
              meta={`${price(p.price, currency)} · ${p.quantity} in stock` +
                (p.sku ? ` · SKU ${p.sku}` : '') + (p.description ? ` · ${p.description}` : '')}
              actions={actions(p)}
            />
          )))}
        </div>
      ))}
    </Card>
  )
}

export default function Catalogue() {
  const role = useAuthStore((s) => s.user?.role)
  const canManage = ['SuperAdmin', 'OrgAdmin', 'Manager'].includes(role)
  const isDesktop = useMediaQuery(DESKTOP)
  const isWide = useMediaQuery(WIDE)

  const { data: org } = useQuery({
    queryKey: ['organization'],
    queryFn: () => api.get('/settings/organization').then(unwrap),
  })
  const currency = org?.currency ?? ''
  const productsEnabled = org?.productsEnabled !== false

  return (
    // The full width, like Calls, Customers and the Dashboard. The rows are a table on a wide
    // screen, so the extra room goes to columns that line up rather than to a gap between a
    // service's name and its Edit button.
    <div className="w-full">
      <PageHeader title="Services & Products" />
      <SyncNote />

      {!canManage && (
        <Card className="mb-5">
          <p className="text-sm text-ink-soft">
            You can view the catalogue, but only an administrator or manager can change it.
          </p>
        </Card>
      )}

      <CatalogueSummary currency={currency} productsEnabled={productsEnabled} />
      <ServicesSection currency={currency} canManage={canManage} isDesktop={isDesktop} />
      {productsEnabled && (
        <ProductsSection currency={currency} canManage={canManage} isDesktop={isDesktop} isWide={isWide} />
      )}
    </div>
  )
}
