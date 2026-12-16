import Anthropic from '@anthropic-ai/sdk'
import { expect, test } from '@playwright/test'
import { GATEWAY, attribution, createApp, mockUsage, recordsOf } from '../support'

const request = { model: 'claude-haiku-5-5', max_tokens: 500, messages: [{ role: 'user' as const, content: 'Hello' }] }
const headers = { ...attribution, ...mockUsage('input=1000;cached=500;output=200') }

test('messages', async () => {
  const app = await createApp('anthropic')
  const client = new Anthropic({ baseURL: `${GATEWAY}/anthropic`, apiKey: app.key })

  const answer = await client.messages.create(request, { headers })

  expect(answer.usage.output_tokens).toBe(200)
  expect(await recordsOf(app)).toMatchObject([{ provider: 'Anthropic', user: 'ada', inputTokens: 1000, cachedInputTokens: 500, outputTokens: 200 }])
})

test('streamed messages', async () => {
  const app = await createApp('anthropic')
  const client = new Anthropic({ baseURL: `${GATEWAY}/anthropic`, apiKey: app.key })

  expect(await client.messages.stream(request, { headers }).finalText()).toBeTruthy()

  expect(await recordsOf(app)).toMatchObject([{ streamed: true, usageStatus: 'Reported', outputTokens: 200 }])
})

test('refusals arrive as typed errors', async () => {
  const app = await createApp('anthropic')
  const client = new Anthropic({ baseURL: `${GATEWAY}/anthropic`, apiKey: app.key })

  const error = await client.messages.create({ ...request, model: 'not-a-model' }).catch((caught) => caught)

  expect(error).toBeInstanceOf(Anthropic.BadRequestError)
  expect(error.message).toContain('not-a-model')
})
