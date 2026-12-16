import { expect, test } from '@playwright/test'
import OpenAI from 'openai'
import { GATEWAY, createApp, mockUsage, recordsOf } from '../support'

// Z.ai documents the OpenAI SDK with https://api.z.ai/api/paas/v4 as its base URL, which has no /v1.
for (const path of ['/zai/api/paas/v4', '/zai']) {
  test(`streamed chat completions with the base URL ${path}`, async () => {
    const app = await createApp('zai')
    const client = new OpenAI({ baseURL: GATEWAY + path, apiKey: app.key })

    const stream = await client.chat.completions.create(
      { model: 'glm-5.4', messages: [{ role: 'user', content: 'Hello' }], stream: true },
      { headers: mockUsage('input=1000;cached=500;output=200') },
    )
    let text = ''
    for await (const chunk of stream) text += chunk.choices[0]?.delta.content ?? ''

    expect(text).toBeTruthy()
    expect(await recordsOf(app)).toMatchObject([
      { provider: 'Zai', model: 'glm-5.4', streamed: true, usageStatus: 'Reported', inputTokens: 1000, cachedInputTokens: 500, outputTokens: 200 },
    ])
  })
}
