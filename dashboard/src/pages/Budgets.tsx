import { useState } from 'react'
import { type App, type Budget, type BudgetScope, api } from '../api'
import { Dialog } from '../components/Dialog'
import { Actions, type DialogProps, useSubmit } from '../components/form'
import { Empty, ErrorNote, Field, Tag } from '../components/ui'
import { dateTime, usd } from '../format'
import { useApi } from '../useApi'
import type { PageProps } from './Overview'

const REFRESH_MS = 5_000

type OpenDialog = { kind: 'create' } | { kind: 'edit' | 'delete'; budget: Budget }

export function Budgets({ apps, filters }: PageProps) {
  const { data, error, reload } = useApi<Budget[]>('/budgets', REFRESH_MS)
  const [dialog, setDialog] = useState<OpenDialog>()
  const budgets = data?.filter((budget) => !filters.appId || budget.appId === filters.appId)
  const appName = (id: string) => apps.find((app) => app.id === id)?.name ?? 'Unknown app'

  const close = () => setDialog(undefined)
  const done = () => {
    close()
    reload()
  }

  return (
    <div className="space-y-4">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="text-lg font-semibold">Budgets</h1>
          <p className="text-muted text-sm">Once a limit is reached, the gateway answers with status 429 until the period ends.</p>
        </div>
        <button type="button" className="button button-primary" disabled={apps.length === 0} onClick={() => setDialog({ kind: 'create' })}>
          Add budget
        </button>
      </div>
      <ErrorNote message={error} />
      {budgets?.length === 0 && (
        <div className="panel">
          <Empty>{apps.length === 0 ? 'Add an app first, then give it a budget.' : 'No budgets yet. Spending is measured but not limited.'}</Empty>
        </div>
      )}
      <ul className="grid items-start gap-4 lg:grid-cols-2">
        {budgets?.map((budget) => (
          <li key={budget.id} className="panel p-4">
            <div className="flex items-start justify-between gap-3">
              <div className="min-w-0">
                <h2 className="font-semibold">{describe(budget)}</h2>
                <p className="text-muted text-sm">
                  {appName(budget.appId)}, resets {dateTime(budget.resetsAt)} UTC
                </p>
              </div>
              <p className="shrink-0 text-right">
                <span className="font-mono text-lg font-medium tracking-tight">{usd(budget.limitUsd)}</span>
                <span className="text-muted block text-xs">per {budget.period === 'Daily' ? 'day' : 'month'}</span>
              </p>
            </div>
            <div className="my-4 space-y-3">
              {budget.topSpenders.length === 0 && <p className="text-muted text-sm">Nothing spent in this period.</p>}
              {budget.topSpenders.map((spender) => (
                <Meter key={spender.subject} label={budget.scope === 'App' ? 'Whole app' : spender.subject} limit={budget.limitUsd} {...spender} />
              ))}
            </div>
            <div className="flex items-center gap-2">
              <button type="button" className="button" onClick={() => setDialog({ kind: 'edit', budget })}>
                Change limit
              </button>
              <button type="button" className="button button-danger" onClick={() => setDialog({ kind: 'delete', budget })}>
                Delete
              </button>
              {budget.subjectsOverLimit > 0 && (
                <span className="ml-auto">
                  <Tag tone="bad">{budget.subjectsOverLimit} blocked now</Tag>
                </span>
              )}
            </div>
          </li>
        ))}
      </ul>
      {dialog?.kind === 'create' && <CreateDialog apps={apps} initialAppId={filters.appId} onClose={close} onDone={done} />}
      {dialog?.kind === 'edit' && <EditDialog budget={dialog.budget} onClose={close} onDone={done} />}
      {dialog?.kind === 'delete' && <DeleteDialog budget={dialog.budget} onClose={close} onDone={done} />}
    </div>
  )
}

function describe({ scope, subject }: Budget): string {
  if (scope === 'App') return 'Whole app'
  return subject === null ? `Each ${scope.toLowerCase()}` : `${scope} ${subject}`
}

function Meter(props: { label: string; spentUsd: number; reservedUsd: number; limit: number }) {
  const { label, spentUsd, reservedUsd, limit } = props
  const share = (100 * spentUsd) / limit
  const reservedShare = Math.min((100 * reservedUsd) / limit, Math.max(0, 100 - share))
  const state = share >= 100 ? 'bad' : share >= 80 ? 'warn' : 'ok'
  const fill = { ok: 'bg-series', warn: 'bg-warn-fill', bad: 'bg-bad-fill' }[state]

  return (
    <div>
      <div className="flex items-baseline justify-between gap-3 text-sm">
        <span className="truncate">{label}</span>
        <span className="figure shrink-0">
          {state === 'bad' && <span className="text-bad mr-2 font-sans font-medium">limit reached</span>}
          {state === 'warn' && <span className="text-warn mr-2 font-sans font-medium">close to limit</span>}
          {usd(spentUsd)} <span className="text-muted">{Math.floor(share)}%</span>
        </span>
      </div>
      <div
        role="meter"
        aria-label={`${label}: ${usd(spentUsd)} of ${usd(limit)} spent`}
        aria-valuemin={0}
        aria-valuemax={100}
        aria-valuenow={Math.min(100, Math.floor(share))}
        className={`mt-1 flex h-2 overflow-hidden rounded ${state === 'bad' ? 'bg-bad-soft' : 'bg-series-soft'}`}
      >
        <span className={fill} style={{ width: `${Math.min(100, share)}%` }} />
        <span className={`${fill} opacity-40`} style={{ width: `${reservedShare}%` }} />
      </div>
      {reservedUsd > 0 && <p className="text-muted mt-0.5 text-xs">{usd(reservedUsd)} reserved for running requests</p>}
    </div>
  )
}

function LimitField({ initial }: { initial?: number }) {
  return (
    <Field label="Limit in US dollars">
      <input name="limit" type="number" min="0.01" step="0.01" required defaultValue={initial} className="input figure text-sm!" />
    </Field>
  )
}

function CreateDialog({ apps, initialAppId, onClose, onDone }: DialogProps & { apps: App[]; initialAppId?: string }) {
  const [scope, setScope] = useState<BudgetScope>('User')
  const { error, busy, onSubmit } = useSubmit(
    (form) =>
      api('/budgets', {
        method: 'POST',
        body: {
          appId: form.get('app'),
          scope,
          subject: String(form.get('subject') ?? '').trim() || null,
          period: form.get('period'),
          limitUsd: Number(form.get('limit')),
        },
      }),
    onDone,
  )
  return (
    <Dialog title="Add budget" onClose={onClose}>
      <form onSubmit={onSubmit} className="space-y-4">
        <Field label="App">
          <select name="app" className="input" defaultValue={initialAppId}>
            {apps.map((app) => (
              <option key={app.id} value={app.id}>
                {app.name}
              </option>
            ))}
          </select>
        </Field>
        <Field label="Applies to">
          <select className="input" value={scope} onChange={(event) => setScope(event.target.value as BudgetScope)}>
            <option value="User">Users</option>
            <option value="Feature">Features</option>
            <option value="App">The whole app</option>
          </select>
        </Field>
        {scope !== 'App' && (
          <Field
            label={`Only this ${scope.toLowerCase()} (optional)`}
            hint={`Leave empty to give each ${scope.toLowerCase()} this limit. Otherwise enter the value sent as X-Meter-${scope}.`}
          >
            <input name="subject" className="input" autoComplete="off" />
          </Field>
        )}
        <Field label="Period">
          <select name="period" className="input">
            <option value="Daily">Per day (UTC)</option>
            <option value="Monthly">Per month (UTC)</option>
          </select>
        </Field>
        <LimitField />
        <ErrorNote message={error} />
        <Actions busy={busy} submit="Add budget" onClose={onClose} />
      </form>
    </Dialog>
  )
}

function EditDialog({ budget, onClose, onDone }: DialogProps & { budget: Budget }) {
  const { error, busy, onSubmit } = useSubmit(
    (form) => api(`/budgets/${budget.id}`, { method: 'PUT', body: { limitUsd: Number(form.get('limit')) } }),
    onDone,
  )
  return (
    <Dialog title={`Change limit: ${describe(budget)}`} onClose={onClose}>
      <form onSubmit={onSubmit} className="space-y-4">
        <LimitField initial={budget.limitUsd} />
        <p className="text-muted text-sm">The new limit applies to the next request. What was already spent still counts.</p>
        <ErrorNote message={error} />
        <Actions busy={busy} submit="Save limit" onClose={onClose} />
      </form>
    </Dialog>
  )
}

function DeleteDialog({ budget, onClose, onDone }: DialogProps & { budget: Budget }) {
  const { error, busy, onSubmit } = useSubmit(() => api(`/budgets/${budget.id}`, { method: 'DELETE' }), onDone)
  return (
    <Dialog title={`Delete budget: ${describe(budget)}`} onClose={onClose}>
      <form onSubmit={onSubmit} className="space-y-4">
        <p className="text-sm">Requests it blocks now will go through again. Recorded spend is kept.</p>
        <ErrorNote message={error} />
        <Actions busy={busy} submit="Delete budget" onClose={onClose} />
      </form>
    </Dialog>
  )
}
