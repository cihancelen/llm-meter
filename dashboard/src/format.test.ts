import { describe, expect, it } from 'vitest'
import { count, duration, ticks, usd } from './format'

describe('usd', () => {
  it.each([
    [0, '$0.00'],
    [0.00000006, '<$0.0001'],
    [0.0034, '$0.0034'],
    [0.5, '$0.5000'],
    [5.004, '$5.00'],
    [1234.5, '$1,234.50'],
  ])('shows %d as %s', (amount, expected) => expect(usd(amount)).toBe(expected))
})

describe('count and duration', () => {
  it('shortens large numbers only', () => expect([count(9_999), count(18_456_191)]).toEqual(['9,999', '18.5M']))
  it('picks a fitting unit', () => expect([duration(80), duration(4_230), duration(125_000)]).toEqual(['80 ms', '4.2 s', '2 min 5 s']))
})

describe('ticks', () => {
  it.each([0.0037, 1, 4.9, 7.3, 163])('covers %d with round steps', (max) => {
    const values = ticks(max)
    expect(values[0]).toBe(0)
    expect(values.at(-1)).toBeGreaterThanOrEqual(max)
    expect(values.length).toBeLessThanOrEqual(6)
  })
  it('has an axis even without data', () => expect(ticks(0)).toEqual([0, 1]))
})
