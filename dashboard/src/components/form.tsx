import { type FormEvent, useState } from 'react'

export interface DialogProps {
  onClose: () => void
  onDone: () => void
}

/** Runs a form's request and keeps the message if the gateway refuses it. */
export function useSubmit(send: (form: FormData) => Promise<unknown>, onDone: () => void) {
  const [error, setError] = useState<string>()
  const [busy, setBusy] = useState(false)
  const onSubmit = async (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault()
    setBusy(true)
    try {
      await send(new FormData(event.currentTarget))
      onDone()
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : 'The request failed.')
      setBusy(false)
    }
  }
  return { error, busy, onSubmit }
}

export function Actions({ busy, submit, onClose }: { busy: boolean; submit: string; onClose: () => void }) {
  return (
    <div className="flex justify-end gap-2 pt-1">
      <button type="button" className="button" onClick={onClose}>
        Cancel
      </button>
      <button type="submit" className="button button-primary" disabled={busy}>
        {submit}
      </button>
    </div>
  )
}
