const compact = new Intl.NumberFormat('en', { notation: 'compact', maximumFractionDigits: 1 })
const whole = new Intl.NumberFormat('en')

const PROVIDERS: Record<string, string> = { Zai: 'Z.ai' }

export const providerName = (provider: string): string => PROVIDERS[provider] ?? provider

/** Keeps small amounts readable: a single request often costs a fraction of a cent. */
export function usd(amount: number): string {
  if (amount === 0) return '$0.00'
  if (amount < 0.0001) return '<$0.0001'
  const digits = amount < 1 ? 4 : 2
  return `$${amount.toLocaleString('en', { minimumFractionDigits: digits, maximumFractionDigits: digits })}`
}

export const count = (value: number): string => (value < 10_000 ? whole.format(value) : compact.format(value))

export const requests = (value: number): string => `${count(value)} ${value === 1 ? 'request' : 'requests'}`

export function duration(ms: number): string {
  if (ms < 1_000) return `${ms} ms`
  return ms < 60_000 ? `${(ms / 1_000).toFixed(1)} s` : `${Math.floor(ms / 60_000)} min ${Math.round((ms % 60_000) / 1_000)} s`
}

// Days and budgets follow the UTC calendar, so the labels do as well.
export const day = (iso: string): string => new Date(iso).toLocaleDateString('en', { day: 'numeric', month: 'short', timeZone: 'UTC' })

export const hour = (iso: string): string =>
  new Date(iso).toLocaleTimeString('en', { hour: '2-digit', minute: '2-digit', hourCycle: 'h23', timeZone: 'UTC' })

export const dateTime = (iso: string): string =>
  new Date(iso).toLocaleString('en', {
    day: 'numeric',
    month: 'short',
    hour: '2-digit',
    minute: '2-digit',
    second: '2-digit',
    hourCycle: 'h23',
    timeZone: 'UTC',
  })

/** Round axis values from zero up to at least `max`. */
export function ticks(max: number, about = 4): number[] {
  if (max <= 0) return [0, 1]
  const rough = max / about
  const magnitude = 10 ** Math.floor(Math.log10(rough))
  const step = [1, 2, 2.5, 5, 10].map((factor) => factor * magnitude).find((candidate) => candidate >= rough)!
  return Array.from({ length: Math.ceil(max / step) + 1 }, (_, index) => Number((index * step).toPrecision(12)))
}
