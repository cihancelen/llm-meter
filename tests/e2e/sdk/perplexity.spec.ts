import { expect, test } from '@playwright/test'
import OpenAI from 'openai'
import { GATEWAY, attribution, createApp, recordsOf } from '../support'

// The body ExampleApp's providerCall.ts sends to Perplexity, with fetch and without streaming.
const exampleAppBody = {
  temperature: 0.1,
  response_format: { type: 'json_schema', json_schema: { schema: { type: 'object', properties: { competitors: { type: 'array' } } } } },
  web_search_options: { search_context_size: 'high' },
  max_tokens: 1800,
  model: 'sonar-pro',
  messages: [
    { role: 'system', content: 'You are a market research analyst.' },
    { role: 'user', content: 'Find the top competitors of a meal-planning app for students.' },
  ],
  stream: false,
}

// Outside Development, as here, a model without a published price is refused before anything is sent.
test('a Sonar search is refused while Perplexity publishes no price for it', async () => {
  const app = await createApp('perplexity')
  const response = await fetch(`${GATEWAY}/perplexity/chat/completions`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${app.key}`, ...attribution },
    body: JSON.stringify(exampleAppBody),
  })

  expect(response.status).toBe(400)
  expect(response.headers.get('x-meter-error')).toBe('unpriced_model')
  expect(await response.json()).toMatchObject({ error: { code: 'unpriced_model', type: 'llm_meter_error' } })
})

test('moderations are forwarded and recorded at no cost', async () => {
  const app = await createApp('moderation')
  const client = new OpenAI({ baseURL: `${GATEWAY}/openai/v1`, apiKey: app.key })

  const result = await client.moderations.create({ model: 'omni-moderation-latest', input: 'A friendly bakery logo.' }, { headers: attribution })

  expect(result.results[0]?.flagged).toBe(false)
  expect(await recordsOf(app)).toMatchObject([{ provider: 'OpenAI', model: 'omni-moderation-latest', usageStatus: 'Reported', costUsd: 0 }])
})
