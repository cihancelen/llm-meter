import { type ComponentType, useCallback, useEffect, useState } from 'react'
import { type App as ClientApp, type Meta, adminKey } from './api'
import { SignIn } from './components/SignIn'
import { UnknownCost } from './components/UnknownCost'
import { ErrorNote } from './components/ui'
import { providerName } from './format'
import { Apps } from './pages/Apps'
import { Budgets } from './pages/Budgets'
import { Overview, type PageProps } from './pages/Overview'
import { Requests } from './pages/Requests'
import { type PageName, routeHref, useRoute } from './route'
import { setUnauthorizedHandler, useApi } from './useApi'

const PAGES: Record<PageName, { title: string; Page: ComponentType<PageProps> }> = {
  overview: { title: 'Overview', Page: Overview },
  requests: { title: 'Requests', Page: Requests },
  budgets: { title: 'Budgets', Page: Budgets },
  apps: { title: 'Apps', Page: Apps },
}

export function App() {
  const [signedIn, setSignedIn] = useState(() => adminKey.get() !== null)
  const signOut = useCallback(() => {
    adminKey.clear()
    setSignedIn(false)
  }, [])
  useEffect(() => void setUnauthorizedHandler(signOut), [signOut])

  return signedIn ? <Dashboard onSignOut={signOut} /> : <SignIn onSignedIn={() => setSignedIn(true)} />
}

function Dashboard({ onSignOut }: { onSignOut: () => void }) {
  const { page, filters, setFilters } = useRoute()
  const meta = useApi<Meta>('/meta')
  const apps = useApi<ClientApp[]>('/apps')
  const { title, Page } = PAGES[page]
  const imitated = meta.data?.providers.filter((provider) => provider.hasKey && !provider.isOfficial) ?? []
  const withoutKey = meta.data?.providers.filter((provider) => !provider.hasKey) ?? []
  const oldPrices = meta.data?.providers.filter((provider) => provider.hasKey && provider.pricesAreOld) ?? []

  useEffect(() => {
    document.title = `${title} · LLM Meter`
  }, [title])

  return (
    <div className="mx-auto max-w-7xl px-3 pb-12 sm:px-6">
      <header className="flex flex-wrap items-center gap-x-6 gap-y-2 py-4">
        <a href={routeHref('overview', filters)} className="flex items-center gap-2.5 text-lg font-semibold">
          <img src="/favicon.svg" alt="" className="size-7" />
          LLM Meter
        </a>
        <nav className="order-last -mx-1 flex w-full overflow-x-auto sm:order-none sm:mx-0 sm:w-auto" aria-label="Main">
          {Object.entries(PAGES).map(([name, entry]) => (
            <a
              key={name}
              href={routeHref(name as PageName, filters)}
              aria-current={name === page ? 'page' : undefined}
              className="text-muted hover:text-ink aria-[current]:text-ink aria-[current]:border-bad-fill border-b-2 border-transparent px-2.5 py-1.5 font-medium"
            >
              {entry.title}
            </a>
          ))}
        </nav>
        <div className="ml-auto flex gap-2">
          <ThemeButton />
          <button type="button" className="button" onClick={onSignOut}>
            Sign out
          </button>
        </div>
      </header>
      <main className="space-y-4">
        <div className="border-warn/40 text-warn space-y-1 rounded-md border border-dashed px-3 py-2 text-sm empty:hidden">
          {imitated.length > 0 && (
            <p>
              <b className="font-semibold">No real money.</b> {new Intl.ListFormat('en').format(imitated.map(({ provider }) => providerName(provider)))} requests go to{' '}
              {[...new Set(imitated.map((provider) => provider.host))].join(', ')}, not to the real provider.
            </p>
          )}
          {apps.data?.some((app) => app.isDemo && (!filters.appId || app.id === filters.appId)) && (
            <p>
              <b className="font-semibold">Includes demo data.</b> Apps marked “demo” contain invented users and requests.
            </p>
          )}
          {oldPrices.length > 0 && (
            <p>
              <b className="font-semibold">Prices may be out of date.</b>{' '}
              {oldPrices.map(({ provider, pricesCheckedOn }) => `${providerName(provider)} was last checked on ${pricesCheckedOn}`).join(', ')}. Compare
              them with the provider's page, or update LLM Meter.
            </p>
          )}
          {meta.data?.unpricedModelsAllowed && (
            <p>
              <b className="font-semibold">Models without a price are allowed.</b> They cost money that neither this dashboard nor a budget can
              count. This is the default in Development only.
            </p>
          )}
        </div>
        {meta.data && withoutKey.length === meta.data.providers.length && (
          <ErrorNote message="No provider is configured, so every request is refused. Set at least one provider key and restart the gateway." />
        )}
        <ErrorNote message={apps.error} />
        <UnknownCost filters={filters} />
        <Page filters={filters} setFilters={setFilters} apps={apps.data ?? []} reloadApps={apps.reload} />
      </main>
      <footer className="text-muted mt-8 text-sm">
        {meta.data && (
          <>
            Prices: version {meta.data.pricingVersion}, checked against{' '}
            {meta.data.providers.map((provider, index) => (
              <span key={provider.provider}>
                {index > 0 && ', '}
                <a className="hover:text-ink underline" href={provider.priceSourceUrl} target="_blank" rel="noreferrer">
                  {providerName(provider.provider)}
                </a>{' '}
                on {provider.pricesCheckedOn}
              </span>
            ))}
            . Days are UTC.{withoutKey.length > 0 && ` Not configured: ${withoutKey.map(({ provider }) => providerName(provider)).join(', ')}.`}
          </>
        )}
      </footer>
    </div>
  )
}

const THEME_KEY = 'llm-meter-theme'

export function applyStoredTheme() {
  const stored = localStorage.getItem(THEME_KEY)
  if (stored) document.documentElement.dataset.theme = stored
}

function ThemeButton() {
  const toggle = () => {
    const root = document.documentElement
    const isDark = (root.dataset.theme ?? (matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light')) === 'dark'
    root.dataset.theme = isDark ? 'light' : 'dark'
    localStorage.setItem(THEME_KEY, root.dataset.theme)
  }
  return (
    <button type="button" className="button px-2.5!" onClick={toggle} aria-label="Switch between light and dark">
      <svg width="16" height="16" viewBox="0 0 16 16" aria-hidden>
        <circle cx="8" cy="8" r="6.5" fill="none" stroke="currentColor" strokeWidth="1.5" />
        <path d="M8 1.5a6.5 6.5 0 0 1 0 13z" fill="currentColor" />
      </svg>
    </button>
  )
}
