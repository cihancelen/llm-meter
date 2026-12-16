import { type FormEvent, useState } from 'react'
import { adminKey, api, type Meta } from '../api'
import { ErrorNote, Field } from './ui'

export function SignIn({ onSignedIn }: { onSignedIn: () => void }) {
  const [error, setError] = useState<string>()
  const [busy, setBusy] = useState(false)

  const submit = async (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault()
    adminKey.set(String(new FormData(event.currentTarget).get('key')).trim())
    setBusy(true)
    try {
      await api<Meta>('/meta')
      onSignedIn()
    } catch (caught) {
      adminKey.clear()
      setError(caught instanceof Error ? caught.message : 'Signing in failed.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <main className="grid min-h-dvh place-items-center p-4">
      <form onSubmit={submit} className="panel w-full max-w-sm space-y-4 p-6">
        <h1 className="flex items-center gap-2.5 text-xl font-semibold">
          <img src="/favicon.svg" alt="" className="size-7" />
          LLM Meter
        </h1>
        <Field label="Admin key" hint="The value of Admin__Key on the server. It is kept until you close this tab.">
          <input name="key" type="password" required autoFocus autoComplete="current-password" className="input" />
        </Field>
        <ErrorNote message={error} />
        <button type="submit" disabled={busy} className="button button-primary w-full">
          Sign in
        </button>
      </form>
    </main>
  )
}
