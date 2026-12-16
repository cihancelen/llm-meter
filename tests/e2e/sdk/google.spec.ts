import { ApiError, GoogleGenAI } from '@google/genai'
import { expect, test } from '@playwright/test'
import { GATEWAY, type MeterApp, attribution, createApp, mockUsage, recordsOf } from '../support'

const headers = { ...attribution, ...mockUsage('input=1000;cached=500;output=200;thoughts=100') }
const connect = (app: MeterApp) => new GoogleGenAI({ vertexai: true, apiKey: app.key, httpOptions: { baseUrl: `${GATEWAY}/google`, headers } })
const request = { model: 'gemini-4-argon', contents: 'Hello' }
const expected = { provider: 'Google', model: 'gemini-4-argon', user: 'ada', usageStatus: 'Reported', inputTokens: 1000, cachedInputTokens: 500, outputTokens: 300 }

test('generateContent', async () => {
  const app = await createApp('google')

  const answer = await connect(app).models.generateContent(request)

  expect(answer.text).toBeTruthy()
  expect(answer.usageMetadata?.thoughtsTokenCount).toBe(100)
  expect(await recordsOf(app)).toMatchObject([{ ...expected, streamed: false }])
})

test('generateContentStream', async () => {
  const app = await createApp('google')

  let text = ''
  for await (const chunk of await connect(app).models.generateContentStream(request)) text += chunk.text ?? ''

  expect(text).toBeTruthy()
  expect(await recordsOf(app)).toMatchObject([{ ...expected, streamed: true }])
})

test('a chat session', async () => {
  const app = await createApp('google')
  const chat = connect(app).chats.create({ model: 'gemini-4-argon' })

  await chat.sendMessage({ message: 'Hello' })
  await chat.sendMessage({ message: 'And again' })

  await recordsOf(app, 2)
})

test('countTokens is free and leaves no record', async () => {
  const app = await createApp('google')

  expect((await connect(app).models.countTokens(request)).totalTokens).toBe(42)

  await recordsOf(app, 0)
})

test('refusals arrive as ApiError', async () => {
  const app = await createApp('google')

  const error = await connect(app).models.generateContent({ ...request, model: 'not-a-model' }).catch((caught) => caught)

  expect(error).toBeInstanceOf(ApiError)
  expect(error.status).toBe(400)
  expect(error.message).toContain('not-a-model')
})

test('project settings in the environment of the client are ignored, because the key is given explicitly', async () => {
  const app = await createApp('google')
  process.env.GOOGLE_CLOUD_PROJECT = 'someone-else'
  process.env.GOOGLE_CLOUD_LOCATION = 'us-central1'
  try {
    expect((await connect(app).models.generateContent(request)).text).toBeTruthy()
  } finally {
    delete process.env.GOOGLE_CLOUD_PROJECT
    delete process.env.GOOGLE_CLOUD_LOCATION
  }
})

test('without vertexai: true the SDK calls another API, which the gateway refuses', async () => {
  const app = await createApp('google')
  const client = new GoogleGenAI({ vertexai: false, apiKey: app.key, httpOptions: { baseUrl: `${GATEWAY}/google` } })

  await expect(client.models.generateContent(request)).rejects.toMatchObject({ status: 404 })
})
