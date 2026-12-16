import { useState } from 'react'
import { type App, type AppWithKey, api } from '../api'
import { Dialog } from '../components/Dialog'
import { Actions, type DialogProps, useSubmit } from '../components/form'
import { Empty, ErrorNote, Field, Tag } from '../components/ui'
import { day } from '../format'
import type { PageProps } from './Overview'

type OpenDialog = { kind: 'create' } | { kind: 'edit' | 'rotate' | 'revoke'; app: App } | { kind: 'key'; issued: AppWithKey }

export function Apps({ apps, reloadApps }: PageProps) {
  const [dialog, setDialog] = useState<OpenDialog>()
  const close = () => setDialog(undefined)
  const done = () => {
    close()
    reloadApps()
  }
  const showKey = (issued: AppWithKey) => {
    setDialog({ kind: 'key', issued })
    reloadApps()
  }

  return (
    <div className="space-y-4">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="text-lg font-semibold">Apps and keys</h1>
          <p className="text-muted text-sm">Each product gets its own gateway key. Provider keys stay on the server.</p>
        </div>
        <button type="button" className="button button-primary" onClick={() => setDialog({ kind: 'create' })}>
          Add app
        </button>
      </div>
      <ul className="panel divide-line divide-y">
        {apps.length === 0 && (
          <li>
            <Empty>No apps yet. Add one to get a gateway key.</Empty>
          </li>
        )}
        {apps.map((app) => (
          <li key={app.id} className="flex flex-wrap items-center justify-between gap-3 p-4">
            <div className="min-w-0">
              <h2 className="flex flex-wrap items-center gap-2 font-semibold">
                <span className="break-words">{app.name}</span>
                {app.isDemo && <Tag tone="warn">demo</Tag>}
                {app.revokedAt && <Tag tone="bad">key revoked</Tag>}
              </h2>
              <p className="text-muted mt-0.5 text-sm">
                <span className="figure">{app.keyPrefix}…</span> created {day(app.createdAt)}
                {!app.injectStreamUsage && ', stream usage not requested'}
              </p>
            </div>
            <div className="flex flex-wrap gap-2">
              <button type="button" className="button" onClick={() => setDialog({ kind: 'edit', app })}>
                Edit
              </button>
              <button type="button" className="button" onClick={() => setDialog({ kind: 'rotate', app })}>
                New key
              </button>
              {!app.revokedAt && (
                <button type="button" className="button button-danger" onClick={() => setDialog({ kind: 'revoke', app })}>
                  Revoke key
                </button>
              )}
            </div>
          </li>
        ))}
      </ul>
      {dialog?.kind === 'create' && <CreateDialog onClose={close} onIssued={showKey} />}
      {dialog?.kind === 'edit' && <EditDialog app={dialog.app} onClose={close} onDone={done} />}
      {dialog?.kind === 'rotate' && <RotateDialog app={dialog.app} onClose={close} onIssued={showKey} />}
      {dialog?.kind === 'revoke' && <RevokeDialog app={dialog.app} onClose={close} onDone={done} />}
      {dialog?.kind === 'key' && <KeyDialog issued={dialog.issued} onClose={close} />}
    </div>
  )
}

interface IssueProps {
  onClose: () => void
  onIssued: (issued: AppWithKey) => void
}

function AppFields({ app }: { app?: App }) {
  return (
    <>
      <Field label="Name">
        <input name="name" required maxLength={100} defaultValue={app?.name} className="input" autoComplete="off" />
      </Field>
      <label className="flex gap-2.5 text-sm">
        <input type="checkbox" name="inject" defaultChecked={app?.injectStreamUsage ?? true} className="accent-series mt-0.5 size-4 shrink-0" />
        <span>
          <span className="font-medium">Ask OpenAI for usage when streaming</span>
          <span className="text-muted block text-xs">
            Adds one last chunk without choices to Chat Completions streams. Turn it off if a client cannot handle that; costs are then
            estimated.
          </span>
        </span>
      </label>
    </>
  )
}

const appBody = (form: FormData) => ({ name: form.get('name'), injectStreamUsage: form.get('inject') === 'on' })

function CreateDialog({ onClose, onIssued }: IssueProps) {
  const { error, busy, onSubmit } = useSubmit(
    async (form) => onIssued(await api<AppWithKey>('/apps', { method: 'POST', body: appBody(form) })),
    () => {},
  )
  return (
    <Dialog title="Add app" onClose={onClose}>
      <form onSubmit={onSubmit} className="space-y-4">
        <AppFields />
        <ErrorNote message={error} />
        <Actions busy={busy} submit="Add app" onClose={onClose} />
      </form>
    </Dialog>
  )
}

function EditDialog({ app, onClose, onDone }: DialogProps & { app: App }) {
  const { error, busy, onSubmit } = useSubmit((form) => api(`/apps/${app.id}`, { method: 'PUT', body: appBody(form) }), onDone)
  return (
    <Dialog title={`Edit ${app.name}`} onClose={onClose}>
      <form onSubmit={onSubmit} className="space-y-4">
        <AppFields app={app} />
        <ErrorNote message={error} />
        <Actions busy={busy} submit="Save" onClose={onClose} />
      </form>
    </Dialog>
  )
}

function RotateDialog({ app, onClose, onIssued }: IssueProps & { app: App }) {
  const { error, busy, onSubmit } = useSubmit(
    async () => onIssued(await api<AppWithKey>(`/apps/${app.id}/rotate-key`, { method: 'POST' })),
    () => {},
  )
  return (
    <Dialog title={`New key for ${app.name}`} onClose={onClose}>
      <form onSubmit={onSubmit} className="space-y-4">
        <p className="text-sm">The current key stops working at once. Clients need the new one.</p>
        <ErrorNote message={error} />
        <Actions busy={busy} submit="Create new key" onClose={onClose} />
      </form>
    </Dialog>
  )
}

function RevokeDialog({ app, onClose, onDone }: DialogProps & { app: App }) {
  const { error, busy, onSubmit } = useSubmit(() => api(`/apps/${app.id}/revoke`, { method: 'POST' }), onDone)
  return (
    <Dialog title={`Revoke the key of ${app.name}`} onClose={onClose}>
      <form onSubmit={onSubmit} className="space-y-4">
        <p className="text-sm">Its requests will be refused until you create a new key. Recorded usage is kept.</p>
        <ErrorNote message={error} />
        <Actions busy={busy} submit="Revoke key" onClose={onClose} />
      </form>
    </Dialog>
  )
}

function KeyDialog({ issued, onClose }: { issued: AppWithKey; onClose: () => void }) {
  const [copied, setCopied] = useState(false)
  const copy = async () => {
    await navigator.clipboard.writeText(issued.key)
    setCopied(true)
  }
  const { origin } = window.location
  return (
    <Dialog title={`Key for ${issued.app.name}`} onClose={onClose}>
      <div className="space-y-4 text-sm">
        <p>Copy it now. Only a hash is stored, so it cannot be shown again.</p>
        <code className="figure bg-sunken border-line block rounded-md border p-3 break-all select-all">{issued.key}</code>
        <dl className="space-y-2">
          <div>
            <dt className="text-muted">Base URL for OpenAI clients</dt>
            <dd className="figure break-all">{origin}/openai/v1</dd>
          </div>
          <div>
            <dt className="text-muted">Base URL for Anthropic clients</dt>
            <dd className="figure break-all">{origin}/anthropic</dd>
          </div>
        </dl>
        <div className="flex justify-end gap-2">
          {/* The clipboard API needs HTTPS or localhost; elsewhere the key can still be selected. */}
          {window.isSecureContext && (
            <button type="button" className="button" onClick={copy}>
              <span aria-live="polite">{copied ? 'Copied' : 'Copy key'}</span>
            </button>
          )}
          <button type="button" className="button button-primary" onClick={onClose}>
            Done
          </button>
        </div>
      </div>
    </Dialog>
  )
}
