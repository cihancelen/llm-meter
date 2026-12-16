import type { App, Dimension, Summary, TimeSeries } from '../api'
import { Breakdown } from '../components/Breakdown'
import { Counter } from '../components/Counter'
import { FilterBar } from '../components/FilterBar'
import { SpendChart } from '../components/SpendChart'
import { ErrorNote } from '../components/ui'
import { count, requests, usd } from '../format'
import { filterQuery, type Filters } from '../route'
import { useApi } from '../useApi'

const REFRESH_MS = 15_000
const PERIOD = { Day: 'in the last 24 hours', Week: 'in the last 7 days', Month: 'in the last 30 days' }
// Two stacks instead of rows, because the lists differ in length.
const COLUMNS: Dimension[][] = [
  ['User', 'Model'],
  ['Feature', 'Provider'],
]

export interface PageProps {
  filters: Filters
  setFilters: (change: Partial<Filters>) => void
  apps: App[]
  reloadApps: () => void
}

export function Overview({ filters, setFilters, apps }: PageProps) {
  const query = filterQuery(filters)
  const summary = useApi<Summary>(`/reports/summary?${query}`, REFRESH_MS)
  const series = useApi<TimeSeries>(`/reports/timeseries?${query}`, REFRESH_MS)

  return (
    <div className="space-y-4">
      <h1 className="sr-only">Overview</h1>
      <FilterBar filters={filters} apps={apps} onChange={setFilters} />
      <ErrorNote message={summary.error ?? series.error} />
      <section className="panel grid gap-6 p-4 sm:p-6 lg:grid-cols-[auto_1fr] lg:gap-10" aria-label="Total">
        <div>
          <Counter amount={summary.data?.costUsd ?? 0} isLowerBound={(summary.data?.unknownCostRequests ?? 0) > 0} />
          <p className="text-muted mt-2 text-sm">
            {summary.data && summary.data.unknownCostRequests > 0 && <b className="text-warn font-semibold">At least. </b>}
            US dollars {PERIOD[filters.range]}
          </p>
        </div>
        {summary.data && <Facts summary={summary.data} />}
      </section>
      <section className="panel p-4" aria-label="Spend over time">
        <h2 className="mb-2 font-semibold">Spend per {filters.range === 'Day' ? 'hour' : 'day'}</h2>
        {series.data && <SpendChart series={series.data} />}
      </section>
      <div className="grid items-start gap-4 lg:grid-cols-2">
        {COLUMNS.map((dimensions) => (
          <div key={dimensions[0]} className="grid gap-4">
            {dimensions.map((dimension) => (
              <Breakdown key={dimension} dimension={dimension} filters={filters} apps={apps} onSelect={setFilters} />
            ))}
          </div>
        ))}
      </div>
    </div>
  )
}

function Facts({ summary }: { summary: Summary }) {
  const prompt = summary.inputTokens + summary.cachedInputTokens
  const cachedShare = prompt === 0 ? 0 : Math.round((100 * summary.cachedInputTokens) / prompt)
  return (
    <div className="flex flex-col justify-between gap-4">
      <dl className="grid grid-cols-2 gap-x-6 gap-y-3 sm:grid-cols-4">
        <Fact label="Requests" value={count(summary.requests)} note={`${count(summary.failedRequests)} failed`} />
        <Fact label="Per request" value={summary.requests ? usd(summary.costUsd / summary.requests) : '–'} note="on average" />
        <Fact label="Tokens read" value={count(prompt)} note={`${cachedShare}% from cache`} />
        <Fact label="Tokens written" value={count(summary.outputTokens)} note="by the models" />
      </dl>
      <ul className="border-line text-muted space-y-1 border-t pt-3 text-sm">
        {summary.blockedRequests > 0 && (
          <li>
            <b className="text-bad font-medium">{requests(summary.blockedRequests)} stopped</b> by a budget before they cost anything.
          </li>
        )}
        {summary.unknownCostRequests > 0 && (
          <li>
            <b className="text-warn font-medium">{requests(summary.unknownCostRequests)} not in this total</b>, because the cost is unknown.
          </li>
        )}
        {summary.estimatedRequests > 0 && (
          <li>
            {usd(summary.estimatedUsd)} of this is estimated, from {requests(summary.estimatedRequests)} whose usage was cut off or left
            out.
          </li>
        )}
        {summary.unknownCostRequests + summary.estimatedRequests === 0 && <li>Every cost here uses token counts stated by the provider.</li>}
      </ul>
    </div>
  )
}

function Fact({ label, value, note }: { label: string; value: string; note: string }) {
  return (
    <div>
      <dt className="text-muted text-sm">{label}</dt>
      <dd>
        <span className="font-mono text-lg font-medium tracking-tight">{value}</span>
        <span className="text-muted block text-xs">{note}</span>
      </dd>
    </div>
  )
}
