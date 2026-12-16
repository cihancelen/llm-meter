import type { ReactNode } from 'react'

export function Tag({ tone = 'muted', children, title }: { tone?: 'muted' | 'warn' | 'bad' | 'good'; children: ReactNode; title?: string }) {
  const tones = { muted: 'text-muted border-line', warn: 'text-warn border-warn/40', bad: 'text-bad border-bad/40', good: 'text-good border-good/40' }
  return (
    <span title={title} className={`inline-block rounded border px-1.5 py-px text-xs font-medium whitespace-nowrap ${tones[tone]}`}>
      {children}
    </span>
  )
}

export function ErrorNote({ message }: { message?: string }) {
  if (!message) return null
  return (
    <p role="alert" className="text-bad bg-bad-soft rounded-md px-3 py-2 text-sm">
      {message}
    </p>
  )
}

export function Empty({ children }: { children: ReactNode }) {
  return <p className="text-muted px-4 py-8 text-center text-sm">{children}</p>
}

export function Field({ label, hint, children }: { label: string; hint?: string; children: ReactNode }) {
  return (
    <label className="block text-sm">
      <span className="mb-1 block font-medium">{label}</span>
      {children}
      {hint && <span className="text-muted mt-1 block text-xs">{hint}</span>}
    </label>
  )
}

/** A set of exclusive choices built on radio inputs, which gives arrow-key support for free. */
export function Segmented<T extends string>(props: { label: string; value: T; options: [T, string][]; onChange: (value: T) => void }) {
  return (
    <fieldset className="border-line bg-surface flex rounded-md border p-0.5">
      <legend className="sr-only">{props.label}</legend>
      {props.options.map(([value, text]) => (
        <label
          key={value}
          className="has-checked:bg-ink has-checked:text-surface has-focus-visible:outline-series text-muted flex min-h-8 cursor-pointer items-center rounded px-2.5 text-sm font-medium whitespace-nowrap has-focus-visible:outline-2"
        >
          <input
            type="radio"
            className="sr-only"
            name={props.label}
            checked={props.value === value}
            onChange={() => props.onChange(value)}
          />
          {text}
        </label>
      ))}
    </fieldset>
  )
}
