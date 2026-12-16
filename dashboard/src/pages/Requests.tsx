import { Fragment, useEffect, useState } from 'react'
import { type Outcome, type RequestRow, api, download } from '../api'
import { FilterBar } from '../components/FilterBar'
import { Empty, ErrorNote, Tag } from '../components/ui'
import { count, dateTime, duration, providerName, usd } from '../format'
import { filterQuery } from '../route'
import { useApi } from '../useApi'
import type { PageProps } from './Overview'

const PAGE_SIZE = 50

const OUTCOMES: Record<Outcome, { text: string; tone: 'good' | 'warn' | 'bad' }> = {
  Completed: { text: 'completed', tone: 'good' },
  UpstreamError: { text: 'provider error', tone: 'bad' },
  UpstreamInterrupted: { text: 'interrupted', tone: 'bad' },
  ClientDisconnected: { text: 'client left', tone: 'warn' },
  BudgetBlocked: { text: 'over budget', tone: 'bad' },
}

export function Requests({ filters, setFilters, apps }: PageProps) {
  const query = filterQuery(filters)
  const { data, error, reload } = useApi<RequestRow[]>(`/reports/requests?limit=${PAGE_SIZE}&${query}`)
  const [older, setOlder] = useState<{ rows: RequestRow[]; complete: boolean }>({ rows: [], complete: false })
  const [loadError, setLoadError] = useState<string>()
  const [open, setOpen] = useState<string>()
  const [exporting, setExporting] = useState(false)

  const exportCsv = async () => {
    setExporting(true)
    try {
      await download(`/reports/requests.csv?${query}`, `llm-meter-requests-${new Date().toISOString().slice(0, 10)}.csv`)
      setLoadError(undefined)
    } catch {
      setLoadError('The export failed.')
    } finally {
      setExporting(false)
    }
  }

  useEffect(() => setOlder({ rows: [], complete: false }), [data])

  const rows = [...(data ?? []), ...older.rows]
  const hasMore = !older.complete && rows.length > 0 && rows.length % PAGE_SIZE === 0

  const loadMore = async () => {
    try {
      const next = await api<RequestRow[]>(`/reports/requests?limit=${PAGE_SIZE}&before=${rows.at(-1)!.id}&${query}`)
      setOlder({ rows: [...older.rows, ...next], complete: next.length < PAGE_SIZE })
      setLoadError(undefined)
    } catch {
      setLoadError('Older requests could not be loaded.')
    }
  }

  return (
    <div className="space-y-4">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h1 className="sr-only">Requests</h1>
        <FilterBar filters={filters} apps={apps} onChange={setFilters} />
        <div className="flex gap-2">
          <button type="button" className="button" onClick={exportCsv} disabled={exporting} title="All requests that match the filters, as CSV">
            {exporting ? 'Exporting…' : 'Export CSV'}
          </button>
          <button type="button" className="button" onClick={reload}>
            Refresh
          </button>
        </div>
      </div>
      <ErrorNote message={error ?? loadError} />
      <div className="panel overflow-x-auto">
        <table className="w-full text-left text-sm">
          <thead className="text-muted border-line border-b max-md:sr-only">
            <tr>
              {['Time (UTC)', 'User', 'Feature', 'Model', 'Status'].map((title) => (
                <th key={title} className="px-3 py-2.5 font-medium whitespace-nowrap">
                  {title}
                </th>
              ))}
              {['Read', 'Written', 'Duration', 'Cost'].map((title) => (
                <th key={title} className="px-3 py-2.5 text-right font-medium">
                  {title}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {rows.map((row) => (
              <Fragment key={row.id}>
                <Row row={row} isOpen={open === row.id} onToggle={() => setOpen(open === row.id ? undefined : row.id)} />
                {open === row.id && (
                  <tr id={`details-${row.id}`} className="bg-sunken max-md:block">
                    <td colSpan={9} className="px-3 py-3 max-md:block">
                      <Details row={row} appName={apps.find((app) => app.id === row.appId)?.name} />
                    </td>
                  </tr>
                )}
              </Fragment>
            ))}
          </tbody>
        </table>
        {data?.length === 0 && <Empty>No requests match. Try a longer period or remove a filter.</Empty>}
      </div>
      {hasMore && (
        <button type="button" className="button w-full" onClick={loadMore}>
          Load older requests
        </button>
      )}
    </div>
  )
}

function Row({ row, isOpen, onToggle }: { row: RequestRow; isOpen: boolean; onToggle: () => void }) {
  const outcome = OUTCOMES[row.outcome]
  const read = row.inputTokens === null ? null : row.inputTokens + (row.cachedInputTokens ?? 0) + (row.cacheWriteTokens ?? 0)
  // Below the md breakpoint each row turns into a small card: the cells flow in a wrapping line.
  return (
    <tr className="border-line hover:bg-sunken border-t first:border-t-0 max-md:flex max-md:flex-wrap max-md:items-center max-md:gap-x-3 max-md:gap-y-1 max-md:p-3 md:[&>td]:px-3 md:[&>td]:py-2">
      <td className="whitespace-nowrap max-md:w-full">
        <button
          type="button"
          aria-expanded={isOpen}
          aria-controls={`details-${row.id}`}
          className="figure decoration-line min-h-6 underline underline-offset-4"
          onClick={onToggle}
        >
          {dateTime(row.startedAt)}
        </button>
      </td>
      <td className="max-w-40 truncate">{row.user ?? <i className="text-muted">none</i>}</td>
      <td className="max-w-40 truncate">{row.feature ?? <i className="text-muted">none</i>}</td>
      <td className="max-w-48 truncate max-md:w-full">{row.model}</td>
      <td className="whitespace-nowrap">
        <Tag tone={outcome.tone}>
          {row.statusCode} {outcome.text}
        </Tag>
      </td>
      <Tokens label="read" value={read} isEstimate={row.usageStatus === 'Estimated'} />
      <Tokens label="written" value={row.outputTokens} isEstimate={row.usageStatus === 'Estimated'} />
      <td className="figure text-right whitespace-nowrap">{duration(row.durationMs)}</td>
      <td className="figure text-right whitespace-nowrap max-md:ml-auto max-md:font-medium">
        <Cost row={row} />
      </td>
    </tr>
  )
}

function Tokens({ label, value, isEstimate }: { label: string; value: number | null; isEstimate: boolean }) {
  return (
    <td className="figure text-right whitespace-nowrap max-md:text-left">
      {value === null ? <span className="text-muted">–</span> : `${isEstimate ? '~' : ''}${count(value)}`}
      <span className="text-muted md:hidden"> {label}</span>
    </td>
  )
}

function Cost({ row }: { row: RequestRow }) {
  if (row.costUsd !== null) return row.usageStatus === 'Estimated' ? <span title="Estimated">~{usd(row.costUsd)}</span> : usd(row.costUsd)
  return <Tag tone="warn">{row.usageStatus === 'Unknown' ? 'unknown' : 'no price'}</Tag>
}

function Details({ row, appName }: { row: RequestRow; appName?: string }) {
  const facts: [string, string | null][] = [
    ['App', appName ?? null],
    ['Endpoint', `${providerName(row.provider)} ${row.endpoint}${row.streamed ? ', streamed' : ''}`],
    ['First byte after', row.timeToFirstByteMs === null ? null : duration(row.timeToFirstByteMs)],
    ['Input tokens', row.inputTokens === null ? null : row.inputTokens.toLocaleString('en')],
    ['Read from cache', row.cachedInputTokens === null ? null : row.cachedInputTokens.toLocaleString('en')],
    ['Written to cache', row.cacheWriteTokens === null ? null : row.cacheWriteTokens.toLocaleString('en')],
    ['Output tokens', row.outputTokens === null ? null : row.outputTokens.toLocaleString('en')],
    ['Of those, reasoning', row.reasoningTokens ? row.reasoningTokens.toLocaleString('en') : null],
    [
      'Search fee',
      row.priceSnapshot?.requestFeeUsd
        ? `${usd(row.priceSnapshot.requestFeeUsd)}${row.priceSnapshot.searchContext ? `, ${row.priceSnapshot.searchContext} context` : ''}`
        : null,
    ],
    [
      'Tool fees',
      row.priceSnapshot?.tools?.length
        ? row.priceSnapshot.tools
            .map((tool) => `${tool.units} × ${tool.name === 'sandbox' ? 'sandbox block' : tool.name.replace('_', ' ')} ${usd(tool.costUsd)}`)
            .join(', ')
        : null,
    ],
    ['Cost stated by the provider', row.providerReportedCostUsd === null ? null : `${usd(row.providerReportedCostUsd)}, not counted`],
    ['Token counts', { Reported: 'stated by the provider', Estimated: 'estimated', Unknown: 'unknown', None: null }[row.usageStatus]],
    ['Request id', row.id],
  ]
  return (
    <div className="space-y-3">
      {row.note && <p className="text-warn">{row.note}</p>}
      <dl className="grid gap-x-6 gap-y-2 sm:grid-cols-3 lg:grid-cols-5">
        {facts
          .filter(([, value]) => value !== null)
          .map(([label, value]) => (
            <div key={label} className="min-w-0">
              <dt className="text-muted text-xs">{label}</dt>
              <dd className="break-words">{value}</dd>
            </div>
          ))}
      </dl>
      {row.priceSnapshot?.calls.map((call, index) => (
        <p key={index} className="text-muted">
          <span className="text-ink">{call.model}</span> at {call.tier}
          {call.longContext && ' long-context'} prices of version {row.priceSnapshot!.pricingVersion}, per million tokens: input $
          {call.ratesPerMillion.input}, cached ${call.ratesPerMillion.cachedInput ?? call.ratesPerMillion.input}, output $
          {call.ratesPerMillion.output}
          {call.multiplier !== 1 && `, times ${call.multiplier}`}.
        </p>
      ))}
    </div>
  )
}
