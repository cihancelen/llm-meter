import { type KeyboardEvent, useEffect, useRef, useState } from 'react'
import type { SpendPoint, TimeSeries } from '../api'
import { count, day, hour, requests, ticks, usd } from '../format'

const HEIGHT = 220
const MARGIN = { top: 18, right: 4, bottom: 24, left: 52 }

export function SpendChart({ series }: { series: TimeSeries }) {
  const container = useRef<HTMLDivElement>(null)
  const [width, setWidth] = useState(0)
  const [active, setActive] = useState<number | null>(null)

  useEffect(() => {
    const observer = new ResizeObserver(([entry]) => setWidth(entry!.contentRect.width))
    observer.observe(container.current!)
    return () => observer.disconnect()
  }, [])

  const { points, hourly } = series
  const label = (point: SpendPoint) => (hourly ? hour(point.start) : day(point.start))
  const axis = ticks(Math.max(...points.map((point) => point.costUsd)))
  const top = axis.at(-1)!
  const plotWidth = Math.max(0, width - MARGIN.left - MARGIN.right)
  const plotHeight = HEIGHT - MARGIN.top - MARGIN.bottom
  const band = plotWidth / points.length
  const bar = Math.max(1, Math.min(24, band - 2))
  const y = (value: number) => MARGIN.top + plotHeight * (1 - value / top)
  const labelEvery = Math.ceil(points.length / Math.max(1, Math.floor(plotWidth / 64)))

  const onKeyDown = (event: KeyboardEvent) => {
    const step = { ArrowLeft: -1, ArrowRight: 1 }[event.key]
    if (step) {
      event.preventDefault()
      setActive((current) => Math.min(points.length - 1, Math.max(0, (current ?? (step > 0 ? -1 : points.length)) + step)))
    } else if (event.key === 'Escape') {
      setActive(null)
    }
  }

  const current = active === null ? undefined : points[active]
  return (
    <div>
      <div
        ref={container}
        className="relative"
        role="group"
        tabIndex={0}
        aria-label="Spend over time. Use the left and right arrow keys to read single values."
        onKeyDown={onKeyDown}
        onBlur={() => setActive(null)}
        onPointerLeave={() => setActive(null)}
      >
        <svg width={width} height={HEIGHT} aria-hidden className="block">
          {axis.map((value) => (
            <g key={value}>
              <line x1={MARGIN.left} x2={width - MARGIN.right} y1={y(value)} y2={y(value)} stroke="var(--line)" />
              <text x={MARGIN.left - 8} y={y(value)} dy="0.32em" textAnchor="end" className="fill-muted font-mono text-[10px]">
                {axisLabel(value, axis[1]!)}
              </text>
            </g>
          ))}
          {points.map((point, index) => {
            const x = MARGIN.left + index * band
            return (
              <g key={point.start} onPointerEnter={() => setActive(index)} onPointerDown={() => setActive(index)}>
                <rect x={x} y={MARGIN.top} width={band} height={plotHeight} fill={active === index ? 'var(--sunken)' : 'transparent'} />
                {point.costUsd > 0 && <path d={column(x + (band - bar) / 2, y(point.costUsd), bar, y(0))} fill="var(--series)" />}
                {point.unknownCostRequests > 0 && (
                  <path d={`M${x + band / 2},${y(point.costUsd) - 11}l5,9h-10z`} fill="var(--warn-fill)" stroke="var(--surface)" />
                )}
                {index % labelEvery === 0 && (
                  <text x={x + band / 2} y={HEIGHT - 8} textAnchor="middle" className="fill-muted text-[11px]">
                    {label(point)}
                  </text>
                )}
              </g>
            )
          })}
        </svg>
        {current && active !== null && (
          <div
            role="status"
            className="panel pointer-events-none absolute top-1 z-10 w-44 px-3 py-2 text-sm shadow-lg"
            style={{ left: Math.min(Math.max(0, MARGIN.left + (active + 0.5) * band - 88), Math.max(0, width - 176)) }}
          >
            <p className="figure text-base! font-medium">{usd(current.costUsd)}</p>
            <p className="text-muted">
              {hourly ? `${day(current.start)}, ${hour(current.start)}` : day(current.start)} UTC
              <br />
              {requests(current.requests)}
              {current.unknownCostRequests > 0 && <b className="text-warn font-medium">, {count(current.unknownCostRequests)} of unknown cost</b>}
              {current.blockedRequests > 0 && `, ${count(current.blockedRequests)} blocked`}
            </p>
          </div>
        )}
      </div>
      {points.some((point) => point.unknownCostRequests > 0) && (
        <p className="text-muted flex items-center gap-1.5 text-sm">
          <svg width="12" height="10" aria-hidden>
            <path d="M6,0l6,10h-12z" fill="var(--warn-fill)" />
          </svg>
          Includes requests of unknown cost, so the bar is too low.
        </p>
      )}
      <details className="text-sm">
        <summary className="text-muted hover:text-ink inline-block py-1">Show as table</summary>
        <div className="max-h-64 overflow-auto">
          <table className="w-full text-left">
            <thead className="text-muted bg-surface sticky top-0">
              <tr>
                <th className="py-1 font-medium">{hourly ? 'Hour (UTC)' : 'Day (UTC)'}</th>
                <th className="text-right font-medium">Spend</th>
                <th className="text-right font-medium">Requests</th>
                <th className="text-right font-medium">Unknown cost</th>
                <th className="text-right font-medium">Blocked</th>
              </tr>
            </thead>
            <tbody>
              {points.map((point) => (
                <tr key={point.start} className="border-line border-t">
                  <td className="py-1">{label(point)}</td>
                  <td className="figure text-right">{usd(point.costUsd)}</td>
                  <td className="figure text-right">{count(point.requests)}</td>
                  <td className="figure text-right">{count(point.unknownCostRequests)}</td>
                  <td className="figure text-right">{count(point.blockedRequests)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </details>
    </div>
  )
}

/** A bar with a rounded top that stands square on the axis. */
function column(x: number, top: number, width: number, bottom: number): string {
  const radius = Math.min(4, width / 2, bottom - top)
  return `M${x},${bottom}V${top + radius}q0,${-radius} ${radius},${-radius}h${width - 2 * radius}q${radius},0 ${radius},${radius}V${bottom}Z`
}

function axisLabel(value: number, step: number): string {
  // Enough decimals for the step, so 2.5 is never rounded to 3.
  const digits = Number.isInteger(step) ? 0 : Math.max(2, Math.ceil(-Math.log10(step)) + 1)
  return `$${value.toFixed(value === 0 ? 0 : digits)}`
}
