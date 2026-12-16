import { type ReactNode, useEffect, useId, useRef } from 'react'

/** The native dialog brings focus handling, Escape and the inert background along. */
export function Dialog({ title, onClose, children }: { title: string; onClose: () => void; children: ReactNode }) {
  const dialog = useRef<HTMLDialogElement>(null)
  const titleId = useId()
  useEffect(() => dialog.current?.showModal(), [])

  return (
    <dialog
      ref={dialog}
      aria-labelledby={titleId}
      onClose={onClose}
      className="panel text-ink m-auto w-[min(28rem,calc(100vw-1.5rem))] p-5 shadow-xl backdrop:bg-black/50"
    >
      <h2 id={titleId} className="mb-4 text-lg font-semibold">
        {title}
      </h2>
      {children}
    </dialog>
  )
}
