import { defineConfig, devices } from '@playwright/test'
import { ADMIN_KEY, GATEWAY, MOCK } from './support'

const root = '../..'
const database = `Host=localhost;Port=${process.env.POSTGRES_PORT ?? 5142};Database=llm_meter_e2e;Username=llm_meter;Password=${process.env.POSTGRES_PASSWORD ?? 'local-dev-only'}`
const run = (project: string) => `dotnet run --project ${root}/src/${project} -c Release --no-launch-profile`

export default defineConfig({
  fullyParallel: true,
  forbidOnly: !!process.env.CI,
  retries: 0, // A test that only passes sometimes should be seen.
  reporter: process.env.CI ? [['github'], ['html', { open: 'never' }]] : 'list',
  use: { baseURL: GATEWAY, trace: 'retain-on-failure' },
  projects: [
    { name: 'sdk', testDir: 'sdk' },
    { name: 'browser', testDir: 'browser', use: devices['Desktop Chrome'] },
  ],
  // Never reuses running servers, because a gateway on this port might be connected to a real provider.
  webServer: [
    { command: run('LlmMeter.MockUpstream'), port: Number(new URL(MOCK).port), timeout: 120_000, env: { ASPNETCORE_URLS: MOCK } },
    {
      command: run('LlmMeter.Gateway'),
      url: `${GATEWAY}/readyz`,
      timeout: 120_000,
      env: {
        ASPNETCORE_URLS: GATEWAY,
        ASPNETCORE_ENVIRONMENT: 'Production',
        ConnectionStrings__Postgres: database,
        Admin__Key: ADMIN_KEY,
        Proxy__Providers__OpenAI__BaseUrl: `${MOCK}/openai`,
        Proxy__Providers__OpenAI__ApiKey: 'mock-key',
        Proxy__Providers__Anthropic__BaseUrl: `${MOCK}/anthropic`,
        Proxy__Providers__Anthropic__ApiKey: 'mock-key',
        Proxy__Providers__Zai__BaseUrl: `${MOCK}/zai/api/paas/v4`,
        Proxy__Providers__Zai__ApiKey: 'mock-key',
        Proxy__Providers__Perplexity__BaseUrl: `${MOCK}/perplexity`,
        Proxy__Providers__Perplexity__ApiKey: 'mock-key',
        Proxy__Google__Project: 'mock-project',
        Proxy__Google__BaseUrl: `${MOCK}/google`,
        Proxy__Google__MockAccessToken: 'mock-key',
      },
    },
  ],
})
