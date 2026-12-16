// Mirrors the gateway's response types. Enums travel as strings.

export type Provider = 'OpenAI' | 'Anthropic' | 'Zai' | 'Google' | 'Perplexity'
export type Range = 'Day' | 'Week' | 'Month'
export type Dimension = 'User' | 'Feature' | 'Model' | 'Provider'
export type BudgetScope = 'App' | 'User' | 'Feature'
export type BudgetPeriod = 'Daily' | 'Monthly'
export type Outcome = 'Completed' | 'UpstreamError' | 'UpstreamInterrupted' | 'ClientDisconnected' | 'BudgetBlocked'
export type UsageStatus = 'Reported' | 'Estimated' | 'Unknown' | 'None'
export type PricingStatus = 'Priced' | 'Unpriced' | 'NotBilled'

export interface App {
  id: string
  name: string
  keyPrefix: string
  injectStreamUsage: boolean
  isDemo: boolean
  createdAt: string
  revokedAt: string | null
}

export interface AppWithKey {
  app: App
  key: string
}

export interface Summary {
  costUsd: number
  estimatedUsd: number
  requests: number
  estimatedRequests: number
  unknownCostRequests: number
  unpricedRequests: number
  failedRequests: number
  blockedRequests: number
  inputTokens: number
  cachedInputTokens: number
  outputTokens: number
}

export interface SpendPoint {
  start: string
  costUsd: number
  requests: number
  unknownCostRequests: number
  blockedRequests: number
}

export interface TimeSeries {
  hourly: boolean
  points: SpendPoint[]
}

export interface BreakdownRow {
  appId: string | null
  key: string | null
  costUsd: number
  requests: number
  unknownCostRequests: number
  blockedRequests: number
  activeDays: number
}

export interface TokenRates {
  input: number
  output: number
  cachedInput?: number
  cacheWriteShort?: number
  cacheWriteLong?: number
}

export interface PriceSnapshot {
  pricingVersion: string
  sourceUrl: string
  webSearchUsd: number
  /** Perplexity's fee per request, by search context size. Missing in records made before it existed. */
  requestFeeUsd?: number
  searchContext?: string | null
  /** Tool fees of a Perplexity Agent API run. Missing in records made before they existed. */
  toolFeesUsd?: number
  tools?: { name: string; units: number; unitPriceUsd: number; costUsd: number }[] | null
  calls: { model: string; tier: string; longContext: boolean; multiplier: number; ratesPerMillion: TokenRates; costUsd: number }[]
}

export interface RequestRow {
  id: string
  appId: string
  user: string | null
  feature: string | null
  provider: Provider
  endpoint: string
  model: string
  streamed: boolean
  startedAt: string
  durationMs: number
  timeToFirstByteMs: number | null
  statusCode: number
  outcome: Outcome
  usageStatus: UsageStatus
  inputTokens: number | null
  cachedInputTokens: number | null
  cacheWriteTokens: number | null
  outputTokens: number | null
  reasoningTokens: number | null
  pricingStatus: PricingStatus
  costUsd: number | null
  /** What the provider said the request cost. Shown for comparison, never added to totals. */
  providerReportedCostUsd: number | null
  priceSnapshot: PriceSnapshot | null
  note: string | null
}

export interface Budget {
  id: string
  appId: string
  scope: BudgetScope
  subject: string | null
  period: BudgetPeriod
  limitUsd: number
  resetsAt: string
  subjectsOverLimit: number
  topSpenders: { subject: string; spentUsd: number; reservedUsd: number }[]
}

export interface Meta {
  pricingVersion: string
  unpricedModelsAllowed: boolean
  providers: {
    provider: Provider
    hasKey: boolean
    isOfficial: boolean
    host: string
    priceSourceUrl: string
    pricesCheckedOn: string
    pricedModels: number
    /** Checked longer ago than the gateway's Pricing:MaxAgeDays. */
    pricesAreOld: boolean
  }[]
}

const KEY = 'llm-meter-admin-key'

// sessionStorage, so the key is gone once the tab is closed.
export const adminKey = {
  get: () => sessionStorage.getItem(KEY),
  set: (value: string) => sessionStorage.setItem(KEY, value),
  clear: () => sessionStorage.removeItem(KEY),
}

export class ApiError extends Error {
  constructor(
    readonly status: number,
    message: string,
  ) {
    super(message)
  }
}

/** Downloads a file from the API, which needs the admin key in a header and so cannot be a plain link. */
export async function download(path: string, fileName: string): Promise<void> {
  const response = await fetch(`/api${path}`, { headers: { Authorization: `Bearer ${adminKey.get() ?? ''}` } })
  if (!response.ok) {
    throw new ApiError(response.status, `The gateway answered with status ${response.status}.`)
  }
  const url = URL.createObjectURL(await response.blob())
  const link = Object.assign(document.createElement('a'), { href: url, download: fileName })
  link.click()
  URL.revokeObjectURL(url)
}

export async function api<T>(path: string, init?: { method?: string; body?: unknown; signal?: AbortSignal }): Promise<T> {
  const response = await fetch(`/api${path}`, {
    method: init?.method ?? 'GET',
    signal: init?.signal,
    headers: {
      Authorization: `Bearer ${adminKey.get() ?? ''}`,
      ...(init?.body === undefined ? {} : { 'Content-Type': 'application/json' }),
    },
    body: init?.body === undefined ? undefined : JSON.stringify(init.body),
  })
  if (response.ok) {
    return response.status === 204 ? (undefined as T) : ((await response.json()) as T)
  }
  if (response.status === 401) {
    throw new ApiError(401, 'This admin key was not accepted.')
  }
  // Validation problems list one or more messages per field.
  const problem = (await response.json().catch(() => null)) as { title?: string; errors?: Record<string, string[]> } | null
  const messages = Object.values(problem?.errors ?? {}).flat()
  throw new ApiError(response.status, messages.join(' ') || problem?.title || `The gateway answered with status ${response.status}.`)
}
