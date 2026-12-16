import { expect, test } from '@playwright/test'
import OpenAI from 'openai'
import { GATEWAY, attribution, createApp, limitApp, mockUsage, recordsOf } from '../support'

const messages = [{ role: 'user' as const, content: 'Hello' }]
const headers = { ...attribution, ...mockUsage('input=1000;cached=500;output=200') }

test('chat completions', async () => {
  const app = await createApp('openai')
  const client = new OpenAI({ baseURL: `${GATEWAY}/openai/v1`, apiKey: app.key })

  const answer = await client.chat.completions.create({ model: 'gpt-6.2-sol', messages }, { headers })

  expect(answer.choices[0]?.message.content).toBeTruthy()
  expect(await recordsOf(app)).toMatchObject([
    { provider: 'OpenAI', model: 'gpt-6.2-sol', user: 'ada', feature: 'sdk-test', usageStatus: 'Reported', inputTokens: 1000, cachedInputTokens: 500, outputTokens: 200 },
  ])
})

test('streamed chat completions, and the extra usage chunk does no harm', async () => {
  const app = await createApp('openai')
  const client = new OpenAI({ baseURL: `${GATEWAY}/openai/v1`, apiKey: app.key })

  const stream = client.chat.completions.stream({ model: 'gpt-6.2-sol', messages }, { headers })

  expect(await stream.finalContent()).toBeTruthy()
  expect(await recordsOf(app)).toMatchObject([{ streamed: true, usageStatus: 'Reported', outputTokens: 200 }])
})

test('streamed responses', async () => {
  const app = await createApp('openai')
  const client = new OpenAI({ baseURL: `${GATEWAY}/openai/v1`, apiKey: app.key })

  let text = ''
  for await (const event of await client.responses.create({ model: 'gpt-6.2-sol', input: 'Hello', stream: true }, { headers })) {
    if (event.type === 'response.output_text.delta') text += event.delta
  }

  expect(text).toBeTruthy()
  expect(await recordsOf(app)).toMatchObject([{ streamed: true, usageStatus: 'Reported', outputTokens: 200 }])
})

test('embeddings, which the SDK asks for in base64', async () => {
  const app = await createApp('openai')
  const client = new OpenAI({ baseURL: `${GATEWAY}/openai/v1`, apiKey: app.key })

  const answer = await client.embeddings.create(
    { model: 'text-embedding-3-small', input: ['one', 'two'] },
    { headers: mockUsage('input=1000000') },
  )

  expect(answer.data).toHaveLength(2)
  expect(answer.data[0]?.embedding.every(Number.isFinite)).toBe(true)
  expect(await recordsOf(app)).toMatchObject([{ model: 'text-embedding-3-small', inputTokens: 1_000_000, outputTokens: 0, costUsd: 0.02 }])
})

test('refusals arrive as typed errors and are not retried', async () => {
  const app = await createApp('openai')
  const client = new OpenAI({ baseURL: `${GATEWAY}/openai/v1`, apiKey: app.key })

  const unpriced = await client.chat.completions.create({ model: 'not-a-model', messages }).catch((error) => error)
  expect(unpriced).toBeInstanceOf(OpenAI.BadRequestError)
  expect(unpriced).toMatchObject({ code: 'unpriced_model', message: expect.stringContaining('not-a-model') })

  await limitApp(app, 0.0001)
  await client.chat.completions.create({ model: 'gpt-6.2-sol', messages }, { headers })
  const blocked = await client.chat.completions.create({ model: 'gpt-6.2-sol', messages }).catch((error) => error)
  expect(blocked).toBeInstanceOf(OpenAI.RateLimitError)
  await recordsOf(app, 2) // A retry would have left a third record.
})
