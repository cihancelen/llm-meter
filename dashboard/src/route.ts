import { useCallback, useSyncExternalStore } from 'react'
import type { Dimension, Range } from './api'

export type PageName = 'overview' | 'requests' | 'budgets' | 'apps'

/** Report filters. An empty `user` or `feature` means "sent without that header", as in the API. */
export interface Filters {
  range: Range
  appId?: string
  user?: string
  feature?: string
  model?: string
  provider?: string
  /** Only requests whose cost is missing from the totals. */
  unknownCost?: 'true'
}

export interface Route {
  page: PageName
  filters: Filters
}

const PAGES: PageName[] = ['overview', 'requests', 'budgets', 'apps']
const RANGES: Range[] = ['Day', 'Week', 'Month']

export const filterName = { User: 'user', Feature: 'feature', Model: 'model', Provider: 'provider' } as const satisfies Record<Dimension, keyof Filters>

/** Page and filters live in the URL hash, so the back button and shared links work without a router. */
export function parseRoute(hash: string): Route {
  const [path = '', query = ''] = hash.replace(/^#\/?/, '').split('?')
  const params = new URLSearchParams(query)
  const range = params.get('range') as Range
  return {
    page: PAGES.find((page) => page === path) ?? 'overview',
    filters: {
      range: RANGES.includes(range) ? range : 'Week',
      appId: params.get('appId') || undefined,
      user: params.get('user') ?? undefined,
      feature: params.get('feature') ?? undefined,
      model: params.get('model') || undefined,
      provider: params.get('provider') || undefined,
      unknownCost: params.get('unknownCost') === 'true' ? 'true' : undefined,
    },
  }
}

export function filterQuery(filters: Filters): string {
  const entries = Object.entries(filters).filter((entry): entry is [string, string] => entry[1] !== undefined)
  return new URLSearchParams(entries).toString()
}

export const routeHref = (page: PageName, filters: Filters): string => `#/${page}?${filterQuery(filters)}`

function subscribe(onChange: () => void) {
  window.addEventListener('hashchange', onChange)
  return () => window.removeEventListener('hashchange', onChange)
}

export function useRoute() {
  const hash = useSyncExternalStore(subscribe, () => window.location.hash)
  const route = parseRoute(hash)
  const setFilters = useCallback((change: Partial<Filters>) => {
    const current = parseRoute(window.location.hash)
    window.location.hash = routeHref(current.page, { ...current.filters, ...change })
  }, [])
  return { ...route, setFilters }
}
