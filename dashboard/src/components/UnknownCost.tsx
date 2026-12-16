import type { Summary } from '../api'
import { count, requests } from '../format'
import { type Filters, filterQuery, routeHref } from '../route'
import { useApi } from '../useApi'

/** Stands above every page: a total that leaves something out must never look complete. */
export function UnknownCost({ filters }: { filters: Filters }) {
  const { data } = useApi<Summary>(`/reports/summary?${filterQuery({ ...filters, unknownCost: undefined })}`, 15_000)
  if (!data?.unknownCostRequests) return null

  const withoutUsage = data.unknownCostRequests - data.unpricedRequests
  const reasons = [
    data.unpricedRequests > 0 && `${count(data.unpricedRequests)} used something that has no known price`,
    withoutUsage > 0 && `${count(withoutUsage)} came back without token counts`,
  ].filter(Boolean)
  return (
    <section
      aria-label="Unknown cost"
      className="bg-warn-fill flex flex-wrap items-center gap-x-4 gap-y-2 rounded-lg px-4 py-3 text-[#1b1403]"
    >
      <svg width="26" height="26" viewBox="0 0 26 26" aria-hidden className="shrink-0">
        <path d="M13 2.5 24.5 23h-23z" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinejoin="round" />
        <path d="M13 10v6M13 18.4v2" stroke="currentColor" strokeWidth="2.4" />
      </svg>
      <p className="min-w-0 flex-1 basis-60">
        <b className="block font-semibold">
          {requests(data.unknownCostRequests)} of unknown cost {data.unknownCostRequests === 1 ? 'is' : 'are'} missing from the total
        </b>
        <span className="text-sm">You spent more than the dashboard shows: {reasons.join(', and ')}.</span>
      </p>
      {!filters.unknownCost && (
        <a
          href={routeHref('requests', { ...filters, unknownCost: 'true' })}
          className="inline-flex min-h-9 items-center rounded-md border border-[#1b1403] px-3 text-sm font-medium hover:bg-[#1b1403] hover:text-[#fbe9c4] focus-visible:outline-[#1b1403]!"
        >
          Show {data.unknownCostRequests === 1 ? 'it' : 'them'}
        </a>
      )}
    </section>
  )
}
