import { useState } from 'react'
import type { components } from '../api/schema'
import { field, muted, primary, secondary, timestamp } from './QuestionDetails'

export type Answer = components['schemas']['WebResolveRequest']

// The generated pending endpoint has no response schema yet.
export interface PendingRequest {
  id: string
  appId: string
  appName?: string
  category?: string | null
  requiresDevice?: boolean
  actionSummary: string
  description: string | null
  rationale: string | null
  type: string
  options: { key: string; label: string; freeText?: boolean }[] | null
  placeholder: string | null
  masked: boolean
  keyboard: string | null
  expiresAt: string | null
  createdAt: string
  delegatedTo?: string | null
  delegatedToMe?: boolean | null
}

function localInstant(value: string) {
  const instant = new Date(value)
  if (!Number.isFinite(instant.getTime())) return null
  // A local time skipped by daylight saving must not silently shift.
  const local = new Date(instant.getTime() - instant.getTimezoneOffset() * 60000)
  return local.toISOString().slice(0, 16) === value ? instant : null
}

const inputLabels = new Map([
  ['text', 'Your answer'], ['number', 'Number'], ['date', 'Date'], ['datetime', 'Date and time'],
])

export function QuestionAnswer({ request, onSend, onClose }: {
  request: PendingRequest
  onSend: (answer: Answer) => void
  onClose: () => void
}) {
  const [selected, setSelected] = useState<string[]>([])
  const [value, setValue] = useState('')
  const { appId, masked, placeholder, keyboard } = request
  const type = request.type.toLowerCase()
  const multi = type === 'multiselect'
  const choice = type === 'select' || multi
  const options = request.options ?? []
  const label = inputLabels.get(type)
  const instant = type === 'datetime' && value ? localInstant(value) : null
  const valid = type === 'datetime' ? !!instant
    : type === 'number' ? /^-?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?$/.test(value) && Number.isFinite(Number(value))
    : !!value.trim()
  const inputMode = type === 'number' ? 'decimal' : keyboard === 'numeric' || keyboard === 'number' ? 'numeric'
    : keyboard === 'email' || keyboard === 'url' || keyboard === 'tel' || keyboard === 'decimal' ? keyboard : undefined
  const unsupported = (request.delegatedToMe && type !== 'select')
    || (masked && type !== 'text' && type !== 'number')
    || (choice ? !options.length || new Set(options.map(option => option.key)).size !== options.length : !label)
  const close = <button type="button" className={secondary} data-testid="ohpp.pending.close" onClick={onClose}>Close without answering</button>

  if (type === 'signature' && !request.delegatedToMe && !masked) {
    return (
      <div className="space-y-3">
        <p className={muted}>
          Acknowledge sends “acknowledged” to <bdi>{appId}</bdi> from this browser.
          It doesn’t create a handwritten or device signature.
        </p>
        <div className="flex flex-wrap gap-2">
          <button type="button" className={primary} data-testid="ohpp.pending.signature.submit"
            onClick={() => onSend({ value: 'acknowledged' })}>Acknowledge</button>
          {close}
        </div>
      </div>
    )
  }

  if (unsupported) {
    return (
      <div className="space-y-3">
        <p className={muted}>
          This browser can’t send this answer format.
          {' '}Ask the service for another way to answer.
        </p>
        {type === 'signature' && <button disabled className={secondary} data-testid="ohpp.pending.signature.submit">Signature unavailable</button>}
        {close}
      </div>
    )
  }

  const names = selected.map(key => options.find(option => option.key === key)?.label)
  const answer: Answer = choice
    ? multi ? { selectedOptions: selected } : { selectedOption: selected[0] }
    : { value: instant?.toISOString() ?? value }

  return (
    <div className="space-y-4">
      {choice ? (
        <fieldset className="min-w-0 space-y-2">
          <legend className="mb-2 text-sm font-semibold">{multi ? 'Choose one or more' : 'Choose one answer'}</legend>
          {options.map(option => {
            const active = selected.includes(option.key)
            const disabled = !!option.freeText || !option.key?.trim() || !option.label?.trim()
            const style = `flex min-h-12 w-full items-center gap-3 rounded-xl border px-4 py-3 text-left font-medium ${active
              ? 'border-[#184BEB] bg-blue-50 text-blue-900 dark:border-blue-400 dark:bg-blue-950 dark:text-blue-100'
              : 'border-slate-300 dark:border-slate-600'} ${disabled ? 'cursor-not-allowed' : 'cursor-pointer hover:border-blue-500'}`
            const content = <span><bdi>{option.label}</bdi>{disabled && <span className={muted}> · {option.freeText ? 'Extra text isn’t supported here' : 'Unavailable'}</span>}</span>
            return multi ? (
              <label key={option.key} className={style}>
                <input
                  type="checkbox" className="size-5 shrink-0 accent-[#184BEB]"
                  data-testid={`ohpp.pending.multioption.${option.key}`}
                  checked={active} disabled={disabled}
                  onChange={() => setSelected(active ? selected.filter(key => key !== option.key) : [...selected, option.key])}
                />
                {content}
              </label>
            ) : (
              <button
                type="button" key={option.key} className={style} disabled={disabled} aria-pressed={active}
                data-testid={`ohpp.pending.option.${option.key}`}
                onClick={() => setSelected([option.key])}
              >
                <span aria-hidden="true" className={`size-5 shrink-0 rounded-full border ${active ? 'border-[6px] border-[#184BEB] dark:border-blue-400' : 'border-slate-400'}`} />
                {content}
              </button>
            )
          })}
        </fieldset>
      ) : (
        <div className="space-y-2">
          <label className="block text-sm font-semibold">
            <span>{label}{type === 'datetime' && ` · ${Intl.DateTimeFormat().resolvedOptions().timeZone}`}</span>
            <input
              className={`mt-2 ${field}`}
              type={masked ? 'password' : type === 'datetime' ? 'datetime-local' : type}
              inputMode={inputMode} step={type === 'number' && !masked ? 'any' : undefined}
              data-testid="ohpp.pending.input.field" autoComplete={masked ? 'new-password' : 'off'}
              autoCapitalize="off" spellCheck={false} value={value} placeholder={placeholder ?? undefined}
              onChange={event => setValue(event.target.value)}
              aria-invalid={!!value && !valid}
            />
          </label>
          {masked && <p className={muted}>Hidden on screen. Your provider and the service can read the answer. Never enter a password or sign-in code.</p>}
          {instant && <p className={muted}>You’ll send {timestamp(instant.getTime())}.</p>}
          {value && !valid && <p role="alert">Enter a valid {type === 'datetime' ? 'local date and time' : 'answer'}.</p>}
        </div>
      )}
      <div className="flex flex-col gap-2 sm:flex-row sm:flex-wrap">
        <button
          type="button" className={primary} disabled={choice ? !selected.length : !valid}
          data-testid={`ohpp.pending.${choice ? type : 'input'}.submit`}
          onClick={() => onSend(answer)}
        >
          Send {names.length ? <>‘<bdi>{names.join(', ')}</bdi>’</> : 'answer'} to <bdi>{appId}</bdi>
        </button>
        {close}
      </div>
    </div>
  )
}
