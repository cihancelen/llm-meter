import { randomUUID } from 'node:crypto'
import { type Page, expect, test } from '@playwright/test'
import { ADMIN_KEY, GATEWAY, createApp, mockUsage, recordsOf } from '../support'

async function signIn(page: Page, hash = '') {
  await page.goto(`/${hash}`)
  await page.getByLabel('Admin key').fill(ADMIN_KEY)
  await page.getByRole('button', { name: 'Sign in' }).click()
  await expect(page.getByRole('navigation', { name: 'Main' })).toBeVisible()
}

/** One call of 100,000 input and 20,000 output tokens. */
const call = (key: string, user: string) =>
  fetch(`${GATEWAY}/openai/v1/chat/completions`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${key}`, 'X-Meter-User': user, ...mockUsage('input=100000;output=20000') },
    body: JSON.stringify({ model: 'gpt-6.2-sol', messages: [{ role: 'user', content: 'Hello' }] }),
  })

test('a wrong admin key is refused', async ({ page }) => {
  await page.goto('/')
  await page.getByLabel('Admin key').fill('local-dev-admin-key')
  await page.getByRole('button', { name: 'Sign in' }).click()

  await expect(page.getByRole('alert')).toHaveText('This admin key was not accepted.')
})

test('from a new app to a budget that stops it', async ({ page }) => {
  const name = `Flow ${randomUUID().slice(0, 8)}`
  const dialog = page.getByRole('dialog')
  await signIn(page)

  await page.getByRole('link', { name: 'Apps' }).click()
  await page.getByRole('button', { name: 'Add app' }).click()
  await dialog.getByLabel('Name').fill(name)
  await dialog.getByRole('button', { name: 'Add app' }).click()
  const key = await dialog.locator('code').innerText()
  await dialog.getByRole('button', { name: 'Done' }).click()

  await page.getByRole('link', { name: 'Budgets' }).click()
  await page.getByRole('button', { name: 'Add budget' }).click()
  await dialog.getByRole('combobox', { name: /^App\b/ }).selectOption({ label: name })
  await dialog.getByLabel('Limit in US dollars').fill('0.01')
  await dialog.getByRole('button', { name: 'Add budget' }).click()
  await expect(dialog).toBeHidden()

  // The first call is let in and costs more than the limit, so the second one is stopped.
  expect((await call(key, 'grace')).status).toBe(200)
  expect((await call(key, 'grace')).status).toBe(429)

  await page.getByRole('link', { name: 'Requests' }).click()
  await page.getByRole('combobox', { name: 'App' }).selectOption({ label: name })
  await expect(async () => {
    await page.getByRole('button', { name: 'Refresh' }).click()
    await expect(page.getByText('429 over budget')).toBeVisible({ timeout: 1_000 })
  }).toPass()
  await expect(page.getByText('200 completed')).toBeVisible()

  await page.getByRole('link', { name: 'Overview' }).click()
  await expect(page.getByText('1 request stopped')).toBeVisible()
  await expect(page.getByRole('region', { name: 'Spend by user' }).getByRole('button', { name: /grace/ })).toBeVisible()
  await expect(page.getByRole('region', { name: 'Spend by provider' }).getByRole('button', { name: /OpenAI/ })).toBeVisible()
})

test('requests of unknown cost are announced on every page and can be listed', async ({ page }) => {
  const app = await createApp('unknown')
  await call(app.key, 'ada')
  // Z.ai charges for a web search but does not report how many there were.
  await fetch(`${GATEWAY}/zai/chat/completions`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${app.key}`, 'X-Mock-Scenario': 'web-search' },
    body: JSON.stringify({ model: 'glm-5.4', messages: [{ role: 'user', content: 'Hello' }] }),
  })
  await recordsOf(app, 2)

  await signIn(page, `#/overview?appId=${app.id}`)
  const banner = page.getByRole('region', { name: 'Unknown cost' })
  for (const name of ['Budgets', 'Apps', 'Overview']) {
    await page.getByRole('link', { name }).click()
    await expect(banner).toContainText('1 request of unknown cost is missing from the total')
  }
  await expect(page.getByRole('img', { name: /^At least \$/ })).toBeVisible()

  await banner.getByRole('link', { name: 'Show it' }).click()
  await expect(page.getByRole('row').filter({ hasText: 'glm-5.4' })).toContainText('no price')
  await expect(page.getByRole('row').filter({ hasText: 'gpt-6.2-sol' })).toBeHidden()
})
