import type { App } from '../api'
import type { Filters } from '../route'
import { providerName } from '../format'
import { Segmented } from './ui'

interface Props {
  filters: Filters
  apps: App[]
  onChange: (change: Partial<Filters>) => void
}

export function FilterBar({ filters, apps, onChange }: Props) {
  const chips = (['user', 'feature', 'model', 'provider', 'unknownCost'] as const).filter((name) => filters[name] !== undefined)
  return (
    <div className="flex flex-wrap items-center gap-2">
      <select
        aria-label="App"
        className="input w-auto! max-w-full"
        value={filters.appId ?? ''}
        onChange={(event) => onChange({ appId: event.target.value || undefined })}
      >
        <option value="">All apps</option>
        {apps.map((app) => (
          <option key={app.id} value={app.id}>
            {app.name}
          </option>
        ))}
      </select>
      <Segmented
        label="Period"
        value={filters.range}
        options={[
          ['Day', '24 hours'],
          ['Week', '7 days'],
          ['Month', '30 days'],
        ]}
        onChange={(range) => onChange({ range })}
      />
      {chips.map((name) => (
        <button key={name} type="button" className="button gap-2" onClick={() => onChange({ [name]: undefined })}>
          <span className="max-w-52 truncate">
            <Chip name={name} value={filters[name]!} />
          </span>
          <span aria-hidden>×</span>
          <span className="sr-only">Remove filter</span>
        </button>
      ))}
    </div>
  )
}

function Chip({ name, value }: { name: keyof Filters; value: string }) {
  if (name === 'unknownCost') return 'unknown cost only'
  return (
    <>
      <span className="text-muted">{name}</span> {name === 'provider' ? providerName(value) : value || 'not attributed'}
    </>
  )
}
