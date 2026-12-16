import { usd } from '../format'

const DIGITS = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9]

/** The total on a mechanical counter. As on a real meter, the red wheels are the decimals. */
export function Counter({ amount, isLowerBound }: { amount: number; isLowerBound: boolean }) {
  const decimals = amount < 1 ? 4 : 2
  const [integer = '0', fraction = ''] = amount.toFixed(decimals).split('.')
  const wheels = integer.padStart(decimals === 2 ? 5 : 3, '0')

  return (
    <div
      role="img"
      aria-label={`${isLowerBound ? 'At least ' : ''}${usd(amount)} spent`}
      className="inline-flex items-center gap-[0.12em] rounded-lg bg-[#0a0e0d] p-[0.22em] font-mono text-[clamp(2rem,9vw,3.6rem)] leading-none font-medium text-[#eef3f0] tabular-nums shadow-[inset_0_2px_6px_#000]"
    >
      <span className="px-[0.12em] text-[0.55em] text-[#96a59d]">{isLowerBound && '≥'}$</span>
      {[...wheels].map((digit, index) => (
        <Wheel key={index - wheels.length} digit={Number(digit)} color="#25302c" />
      ))}
      {[...fraction].map((digit, index) => (
        <Wheel key={index} digit={Number(digit)} color="#b02a20" />
      ))}
    </div>
  )
}

function Wheel({ digit, color }: { digit: number; color: string }) {
  return (
    <span className="drum rounded-[0.1em] px-[0.14em]" style={{ '--drum': color } as React.CSSProperties}>
      <span style={{ transform: `translateY(${-digit * 10}%)` }}>
        {DIGITS.map((value) => (
          <i key={value}>{value}</i>
        ))}
      </span>
    </span>
  )
}
