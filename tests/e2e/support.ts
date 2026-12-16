import { randomUUID } from 'node:crypto'
import { expect } from '@playwright/test'

export const GATEWAY = `http://localhost:${process.env.GATEWAY_PORT ?? 5140}`
export const MOCK = `http://localhost:${process.env.MOCK_PORT ?? 5143}`
export const ADMIN_KEY = 'end-to-end-admin-key'

export interface MeterApp {
  id: string
  name: string
  key: string
}

export interface MeterRecord {
  provider: string
  model: string
  streamed: boolean
  user: string | null
  feature: string | null
  usageStatus: string
  inputTokens: number | null
  cachedInputTokens: number | null
  outputTokens: number | null
  costUsd: number | null
}

async function admin<T>(path: string, body?: unknown): Promise<T> {
  const response = await fetch(`${GATEWAY}/api${path}`, {
    method: body ? 'POST' : 'GET',
    headers: { Authorization: `Bearer ${ADMIN_KEY}`, 'Content-Type': 'application/json' },
    body: body ? JSON.stringify(body) : undefined,
  })
  expect(response.ok, `${path} answered ${response.status}`).toBe(true)
  return response.json() as Promise<T>
}

/** Every test gets an app of its own, so tests can run in parallel and on a database that is not empty. */
export async function createApp(label: string): Promise<MeterApp> {
  const name = `${label} ${randomUUID().slice(0, 8)}`
  const { app, key } = await admin<{ app: { id: string }; key: string }>('/apps', { name })
  return { id: app.id, name, key }
}

export const limitApp = (app: MeterApp, limitUsd: number) =>
  admin('/budgets', { appId: app.id, scope: 'App', period: 'Daily', limitUsd })

/** Records are written in the background, so this waits until the expected number has arrived. */
export async function recordsOf(app: MeterApp, count = 1): Promise<MeterRecord[]> {
  let records: MeterRecord[] = []
  await expect
    .poll(async () => (records = await admin<MeterRecord[]>(`/reports/requests?appId=${app.id}`)).length)
    .toBe(count)
  return records
}

/** Understood by the mock provider, which then reports these token counts. */
export const mockUsage = (usage: string) => ({ 'X-Mock-Usage': usage })

export const attribution = { 'X-Meter-User': 'ada', 'X-Meter-Feature': 'sdk-test' }
