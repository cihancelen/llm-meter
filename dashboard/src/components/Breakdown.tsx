import type { App, BreakdownRow, Dimension } from '../api'
import { count, providerName, requests, usd } from '../format'
import { Empty, ErrorNote } from './ui'
import { useApi } from '../useApi'
import { filterName, filterQuery, type Filters } from '../route'

const VISIBLE_ROWS = 8

interface Props {
  dimension: Dimension
  filters: Filters
  apps: App[]
  onSelect: (change: Partial<Filters>) => void
}

/** Zero would be a lie if not one of the requests has a known cost. */
const hasNoKnownCost = (row: BreakdownRow) => row.costUsd === 0 && row.unknownCostRequests > 0

/** Ranked bars. Choosing a row filters the whole page by it. */
export function Breakdown({ dimension, filters, apps, onSelect }: Props) {
  const { data, error } = useApi<BreakdownRow[]>(`/reports/breakdown?by=${dimension}&${filterQuery(filters)}`, 15_000)
  const rows = data?.slice(0, VISIBLE_ROWS) ?? []
  const rest = data?.slice(VISIBLE_ROWS) ?? []
  const highest = rows[0]?.costUsd || 1
  const showApp = !filters.appId && new Set(data?.map((row) => row.appId)).size > 1

  return (
    <section className="panel" aria-label={`Spend by ${dimension.toLowerCase()}`}>
      <h2 className="border-line flex items-baseline justify-between border-b px-4 py-3 font-semibold">
        By {dimension.toLowerCase()}
        {dimension === 'User' && <span className="text-muted text-xs font-normal">average per active day</span>}
      </h2>
      <div className="p-2">
        <ErrorNote message={error} />
        {data?.length === 0 && <Empty>No requests in this period.</Empty>}
        <ol>
          {rows.map((row) => (
            <li key={`${row.appId}/${row.key}`}>
              <button
                type="button"
                className="hover:bg-sunken w-full rounded-md px-2 py-1.5 text-left"
                onClick={() => onSelect({ [filterName[dimension]]: row.key ?? '', ...(row.appId ? { appId: row.appId } : {}) })}
              >
                <span className="flex items-baseline justify-between gap-3">
                  <span className="truncate">
                    {row.key === null ? <i className="text-muted">not attributed</i> : dimension === 'Provider' ? providerName(row.key) : row.key}
                    {showApp && <span className="text-muted text-xs"> {apps.find((app) => app.id === row.appId)?.name}</span>}
                  </span>
                  <span className="figure shrink-0">
                    {hasNoKnownCost(row) ? <span className="text-warn">unknown</span> : `${row.unknownCostRequests > 0 ? '≥ ' : ''}${usd(row.costUsd)}`}
                    {dimension === 'User' && <span className="text-muted ml-2">{usd(row.costUsd / row.activeDays)}/day</span>}
                  </span>
                </span>
                <span className="my-1 block h-1.5">
                  <span
                    className="bg-series block h-full min-w-px rounded-r-[4px]"
                    style={{ width: `${(100 * row.costUsd) / highest}%` }}
                  />
                </span>
                <span className="text-muted flex gap-3 text-xs">
                  {requests(row.requests)}
                  {row.blockedRequests > 0 && <span className="text-bad">{count(row.blockedRequests)} blocked by budget</span>}
                  {row.unknownCostRequests > 0 && <span className="text-warn font-medium">{count(row.unknownCostRequests)} of unknown cost</span>}
                </span>
              </button>
            </li>
          ))}
        </ol>
        {rest.length > 0 && (
          <p className="text-muted px-2 py-1.5 text-sm">
            {rest.length} more, together {usd(rest.reduce((sum, row) => sum + row.costUsd, 0))}
          </p>
        )}
      </div>
    </section>
  )
}
