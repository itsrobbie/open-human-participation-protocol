export const surface = 'min-w-0 rounded-2xl border border-slate-200 bg-white p-4 shadow-sm sm:p-6 dark:border-slate-700 dark:bg-slate-800'
export const muted = 'text-sm leading-6 text-slate-600 dark:text-slate-300'
export const primary = 'min-h-11 rounded-xl bg-[#184BEB] px-4 py-2.5 text-sm font-semibold text-white hover:bg-blue-800 disabled:opacity-50 dark:bg-blue-600 dark:hover:bg-blue-700'
export const secondary = 'min-h-11 rounded-xl border border-slate-300 px-4 py-2 text-sm font-semibold hover:bg-slate-100 disabled:opacity-50 dark:border-slate-600 dark:hover:bg-slate-700'
export const field = 'block w-full min-w-0 rounded-xl border border-slate-300 bg-white p-3 text-base font-normal dark:border-slate-500 dark:bg-slate-900 dark:[color-scheme:dark]'
export const link = 'font-semibold text-[#184BEB] underline underline-offset-4 dark:text-blue-300'

const dateTime = new Intl.DateTimeFormat(undefined, {
  day: 'numeric', month: 'short', year: 'numeric', hour: 'numeric', minute: '2-digit', timeZoneName: 'short',
})

export function timestamp(value: string | number) {
  const date = new Date(value)
  return Number.isFinite(date.getTime()) ? dateTime.format(date) : 'Time unavailable'
}

// Plain text only. Never create HTML, links or remote images from service content.
export function plainText(value: string) {
  return value
    .replace(/^ {0,3}(?:#{1,6}|>)\s+/gm, '')
    .replace(/^ {0,3}[-*+] /gm, '• ')
    .replace(/!?\[([^\]\n]*)\]\([^()\n]*\)/g, '$1')
    .replace(/(\*\*|__|~~|`)([^\n]+?)\1/g, '$2')
    .replace(/(^|\s)([*_])([^\n]+?)\2(?=\s|[.,!?]|$)/g, '$1$3')
}

export function Reference({ id }: { id: string }) {
  return <p className="text-xs leading-5 text-slate-600 dark:text-slate-300">Reference <bdi className="font-mono">{id}</bdi></p>
}
