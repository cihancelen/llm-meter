import { describe, expect, it } from 'vitest'
import { parseRoute, routeHref } from './route'

describe('routes', () => {
  it('survive a round trip, including an empty user', () => {
    const filters = { range: 'Month', appId: 'a1', user: '', feature: 'chat & search', model: undefined, provider: 'Zai', unknownCost: 'true' } as const
    expect(parseRoute(routeHref('requests', filters))).toEqual({ page: 'requests', filters })
  })
  it('fall back to the overview of the last week', () =>
    expect(parseRoute('#/nowhere?range=Century')).toMatchObject({ page: 'overview', filters: { range: 'Week' } }))
})
