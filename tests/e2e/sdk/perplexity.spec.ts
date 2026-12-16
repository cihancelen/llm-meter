import { expect, test } from '@playwright/test'
import OpenAI from 'openai'
import { GATEWAY, attribution, createApp, mockUsage, recordsOf } from '../support'

// A typical research request sent with fetch and without streaming.
const researchBody = {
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
    body: JSON.stringify(researchBody),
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

// Perplexity documents OpenAI's SDK as a client for its Agent API, with the base URL ending in /v1.
for (const stream of [false, true]) {
  test(`an Agent API run is priced with its searches${stream ? ', streamed' : ''}`, async () => {
    const app = await createApp('perplexity-agent')
    const client = new OpenAI({ baseURL: `${GATEWAY}/perplexity/v1`, apiKey: app.key })
    const request = {
      model: 'openai/gpt-6-luna',
      input: 'What changed in the EU AI Act this month?',
      // search_type is Perplexity's own field, which OpenAI's types do not know.
      tools: [{ type: 'web_search', search_type: 'fast' }] as unknown as OpenAI.Responses.Tool[],
    }
    const headers = { ...attribution, ...mockUsage('input=6000;cached=4000;output=1000'), 'X-Mock-Tools': 'search_web=2' }

    let text = ''
    if (stream) {
      for await (const event of await client.responses.create({ ...request, stream: true }, { headers })) {
        if (event.type === 'response.output_text.delta') text += event.delta
      }
    } else {
      text = (await client.responses.create(request, { headers })).output_text
    }

    expect(text).toContain('synthetic')
    const [record] = await recordsOf(app)
    // $0.00114 in tokens and two fast searches at $0.001.
    expect(record).toMatchObject({ provider: 'Perplexity', model: 'openai/gpt-6-luna', streamed: stream, usageStatus: 'Reported', costUsd: 0.00314 })
  })
}
