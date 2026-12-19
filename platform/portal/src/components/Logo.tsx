export function Logo({ size = 32 }: { size?: number }) {
  return (
    <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 100 100" width={size} height={size} aria-hidden="true" className="signal" fill="none">
      <circle cx="50" cy="22" r="16.5" fill="#FF5B30"/>
      <path fill="#184BEB" d="M4 14L25 35V36Q25 48 42 48H47V67H42Q25 67 25 83V93H4V81Q4 65 16 57Q4 49 4 32Z"/>
      <g transform="translate(100 0) scale(-1 1)">
        <path fill="#184BEB" d="M4 14L25 35V36Q25 48 42 48H47V67H42Q25 67 25 83V93H4V81Q4 65 16 57Q4 49 4 32Z"/>
      </g>
    </svg>
  )
}
