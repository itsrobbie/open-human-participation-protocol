import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { client } from '../api/client'
import type { components } from '../api/schema'
import { primary as primaryButton, secondary as secondaryButton, surface } from './QuestionDetails'
import { ConfirmDialog } from './ConfirmDialog'
import { useToast } from './Toast'

type CreateRule = components['schemas']['CreateRuleRequest']
type Rule = components['schemas']['RuleResponse']

const rulesKey = ['participation-rules']
const requiredDevice = 'requiredDevice'
const labelField = 'autoRespondOptionLabel'
const selectStyle = 'mt-1 block min-h-11 w-full min-w-0 rounded-xl border border-gray-300 dark:border-slate-600 bg-white dark:bg-slate-800 px-3 py-2 text-base'

function Scope({ appId, category }: { appId: string; category: string }) {
  return (
    <dl className="flex flex-wrap gap-x-5 gap-y-1 text-sm">
      <div className="min-w-0">
        <dt className="text-xs text-gray-600 dark:text-slate-400">App ID</dt>
        <dd className="break-all font-mono">{appId}</dd>
      </div>
      <div className="min-w-0">
        <dt className="text-xs text-gray-600 dark:text-slate-400">Category</dt>
        <dd className="break-all font-mono">{category}</dd>
      </div>
    </dl>
  )
}

export function SaveChoiceForm({
  requestId,
  appId,
  category,
  options,
}: {
  requestId: string
  appId: string
  category: string
  options: { key: string; label: string }[]
}) {
  const queryClient = useQueryClient()
  const { toast } = useToast()
  const [open, setOpen] = useState(false)
  const [mode, setMode] = useState('')
  const [optionKey, setOptionKey] = useState('')
  const [acknowledgedOption, setAcknowledgedOption] = useState<string | null>(null)

  const save = useMutation({
    mutationFn: async (body: CreateRule) => {
      const { response } = await client.POST('/api/rules', {
        body, headers: { 'Idempotency-Key': requestId },
      })
      if (!response.ok) throw new Error('Could not save choice')
    },
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: rulesKey })
      toast('Choice saved.', 'success')
      closeForm()
    },
  })

  function closeForm() {
    setOpen(false)
    setMode('')
    setOptionKey('')
    setAcknowledgedOption(null)
    save.reset()
  }

  const automatic = mode === 'automatic'
  const option = options.find(({ key }) => key === optionKey)
  const name = automatic ? `Auto-answer ${optionKey} for ${appId} / ${category}` : 'Require enrolled device'
  const tooLong = name.length > 256 || (option?.label.length ?? 0) > 2048
  const acknowledgement = automatic && !tooLong && option?.label.trim() ? JSON.stringify([option.key, option.label]) : mode === requiredDevice ? requiredDevice : undefined
  const acknowledged = acknowledgement !== undefined && acknowledgedOption === acknowledgement

  return (
    <div className="mt-3 border-t border-gray-100 pt-3 dark:border-slate-700">
      {open ? (
        <form
          data-testid={`ohpp.pending.choice.form.${requestId}`}
          onSubmit={(event) => {
            event.preventDefault()
            if (!acknowledged || save.isPending) return
            save.mutate({
              name,
              appId,
              authLevel: automatic ? 'none' : requiredDevice,
              autoRespondEnabled: automatic,
              autoRespondOption: automatic ? optionKey : null,
              autoRespondValue: null,
              enabled: true,
              conditions: [
                { field: 'category', operator: 'equals', value: category },
                ...(automatic && option ? [{ field: labelField, operator: 'equals', value: option.label }] : []),
              ],
            })
          }}
        >
          <fieldset disabled={save.isPending} className="min-w-0 space-y-3 rounded-xl bg-slate-50 p-4 dark:bg-slate-900/40">
            <h3 className="font-medium">Save a choice for this app and category</h3>
            <Scope appId={appId} category={category} />
            <p className="text-sm text-gray-600 dark:text-slate-400">
              Applies to future questions from this service in this exact category until you disable or remove it. Answer this question separately.
            </p>
            <label className="block text-sm font-medium">
              For future requests
              <select
                className={selectStyle}
                data-testid={`ohpp.pending.choice.mode.${requestId}`}
                value={mode}
                onChange={(event) => {
                  setMode(event.target.value)
                  setOptionKey('')
                  setAcknowledgedOption(null)
                }}
              >
                <option value="">Choose what should happen</option>
                <option value="automatic" disabled={options.length === 0}>Answer automatically</option>
                <option value={requiredDevice}>Require my enrolled device</option>
              </select>
            </label>
            {automatic && (
              <>
                <label className="block text-sm font-medium">
                  Answer option
                  <select
                    className={selectStyle}
                    data-testid={`ohpp.pending.choice.option.${requestId}`}
                    value={optionKey}
                    onChange={(event) => {
                      setOptionKey(event.target.value)
                      setAcknowledgedOption(null)
                    }}
                  >
                    <option value="">Choose an answer</option>
                    {options.map(({ key, label }) => <option key={key} value={key}>{label}</option>)}
                  </select>
                </label>
                <p className="text-sm text-gray-600 dark:text-slate-400">
                  {option && <>Automatically send <strong className="whitespace-pre-wrap">{option.label}</strong> (key <code>{option.key}</code>). </>}
                  Both the label and key must match. Other details can change. Earlier rules and device requirements can take precedence.
                </p>
                {tooLong && <p role="alert">The rule description or answer label is too long to save. Choose another answer or respond directly.</p>}
              </>
            )}
            {mode === requiredDevice && (
              <p className="text-sm text-gray-600 dark:text-slate-400">
                Without an enrolled device, future questions in this scope will stay unanswered. Turning this off later won’t release a question that already needs a device.
              </p>
            )}
            <label className="flex items-start gap-2 text-sm">
              <input
                type="checkbox"
                className="mt-1 size-5 shrink-0 accent-[#184BEB]"
                data-testid={`ohpp.pending.choice.acknowledge.${requestId}`}
                checked={acknowledged}
                disabled={acknowledgement === undefined}
                onChange={(event) => setAcknowledgedOption(event.target.checked ? acknowledgement ?? null : null)}
              />
              I want this choice to apply to future requests in the app and category shown above.
            </label>
            {save.isError && <p className="text-sm text-red-700 dark:text-red-300" role="alert">Could not confirm the save. Check Saved choices before trying again.</p>}
            <div className="flex flex-wrap gap-2">
              <button
                type="submit"
                className={primaryButton}
                disabled={!acknowledged || save.isPending}
                data-testid={`ohpp.pending.choice.save.${requestId}`}
              >
                {save.isPending ? 'Saving…' : 'Save choice'}
              </button>
              <button type="button" data-testid={`ohpp.pending.choice.cancel.${requestId}`} className={secondaryButton} onClick={closeForm}>Cancel</button>
            </div>
          </fieldset>
        </form>
      ) : (
        <button
          type="button"
          className={secondaryButton}
          data-testid={`ohpp.pending.choice.open.${requestId}`}
          onClick={() => setOpen(true)}
        >
          Save a choice for next time
        </button>
      )}
    </div>
  )
}

function readChoice(rule: Rule) {
  const conditions = rule.conditions ?? []
  const condition = conditions.find(item => item.field === 'category')
  const label = conditions.find(item => item.field === labelField)
  if (!rule.id || !rule.appId?.trim() || !rule.name?.trim() || typeof rule.enabled !== 'boolean'
    || !condition || conditions.length !== (label ? 2 : 1)
    || condition.operator !== 'equals' || !condition.value?.trim()) return null

  const automatic = rule.authLevel === 'none' && rule.autoRespondEnabled === true
    && !!rule.autoRespondOption?.trim() && !rule.autoRespondValue
  const device = rule.authLevel === requiredDevice && rule.autoRespondEnabled === false
    && rule.autoRespondOption == null && rule.autoRespondValue == null
  if (!automatic && !device) return null
  if (label && (!automatic || label.operator !== 'equals' || !label.value?.trim())) return null

  return {
    id: rule.id,
    category: condition.value,
    appId: rule.appId,
    name: rule.name,
    authLevel: rule.authLevel,
    autoRespondEnabled: rule.autoRespondEnabled,
    autoRespondOption: rule.autoRespondOption ?? null,
    autoRespondValue: rule.autoRespondValue ?? null,
    enabled: rule.enabled,
    optionLabel: label?.value,
    conditions: conditions.map(({ field, operator, value }) => ({ field, operator, value })),
  }
}

type Choice = NonNullable<ReturnType<typeof readChoice>>

export function SavedChoices() {
  const queryClient = useQueryClient()
  const { toast } = useToast()
  const [removal, setRemoval] = useState<Choice | null>(null)
  const rules = useQuery({
    queryKey: rulesKey,
    queryFn: async () => {
      const { data, response } = await client.GET('/api/rules')
      if (!response.ok || !Array.isArray(data)) throw new Error('Could not load choices')
      return data
    },
  })

  const change = useMutation({
    mutationFn: async ({ choice, remove }: { choice: Choice; remove: boolean }) => {
      const { id, category: _category, optionLabel: _label, ...fields } = choice
      const params = { path: { id } }
      const { response } = remove
        ? await client.DELETE('/api/rules/{id}', { params })
        : await client.PUT('/api/rules/{id}', { params, body: { ...fields, enabled: !fields.enabled } })
      if (!response.ok) throw new Error('Could not update choice')
    },
    onSuccess: () => queryClient.invalidateQueries({ queryKey: rulesKey }),
    onError: () => toast('Could not update your saved choice. Try again.', 'error'),
  })

  const choices = rules.data?.map(readChoice).filter((choice) => choice !== null) ?? []

  return (
    <section
      id="saved-choices"
      aria-labelledby="saved-choices-heading"
      data-testid="ohpp.pending.choices"
      className={`mt-6 scroll-mt-6 ${surface}`}
    >
      <h2 id="saved-choices-heading" className="text-xl font-semibold">Saved choices</h2>
      <p className="mt-1 text-sm text-slate-600 dark:text-slate-300">Changes affect future questions only. Other active rules may still apply.</p>
      {rules.isPending && <p role="status" className="mt-2 text-sm text-gray-600 dark:text-slate-400">Loading choices…</p>}
      {rules.isError && (
        <p role="alert" className="mt-2 text-sm text-red-700 dark:text-red-300">
          Could not load your saved choices.{' '}
          <button type="button" data-testid="ohpp.pending.choices.retry" className="underline" onClick={() => void rules.refetch()}>Try again</button>
        </p>
      )}
      {rules.isSuccess && choices.length === 0 && (
        <p className="mt-2 text-sm text-gray-600 dark:text-slate-400">
          No saved choices. You can set one when a service asks you to choose one answer in a category.
        </p>
      )}
      {choices.length > 0 && (
        <ul className="mt-2 divide-y divide-gray-200 dark:divide-slate-700">
          {choices.map((choice) => (
            <li
              key={choice.id}
              data-testid={`ohpp.pending.choice.rule.${choice.id}`}
              className="flex flex-wrap items-center justify-between gap-3 py-3"
            >
              <div className="min-w-0 space-y-2">
                <div className="flex flex-wrap items-baseline gap-2">
                  <p className="text-sm font-medium break-all">
                    {choice.autoRespondEnabled ? <>Auto-answer {choice.optionLabel && <strong className="whitespace-pre-wrap">{choice.optionLabel}</strong>} · key <code>{choice.autoRespondOption}</code></> : 'Require enrolled device'}
                  </p>
                  <span
                    className="rounded-full bg-slate-100 px-2 py-0.5 text-xs text-slate-700 dark:bg-slate-700 dark:text-slate-200"
                    data-testid={`ohpp.pending.choice.status.${choice.id}`}
                  >
                    {choice.enabled ? 'Enabled' : 'Disabled'}
                  </span>
                </div>
                {choice.autoRespondEnabled && !choice.optionLabel && (
                  <p className="text-sm">No label recorded. Remove this rule and give fresh consent on a new question.</p>
                )}
                <Scope appId={choice.appId} category={choice.category} />
              </div>
              <div className="flex flex-wrap gap-2">
                {(!choice.autoRespondEnabled || choice.optionLabel || choice.enabled) && (
                  <button
                    type="button"
                    className={secondaryButton}
                    disabled={change.isPending || rules.isError}
                    data-testid={`ohpp.pending.choice.toggle.${choice.id}`}
                    onClick={() => change.mutate({ choice, remove: false })}
                  >
                    {choice.enabled ? 'Disable' : 'Re-enable'}
                  </button>
                )}
                <button
                  type="button"
                  className="rounded-md px-3 py-1.5 text-sm font-medium text-red-700 hover:bg-red-50 disabled:opacity-50 dark:text-red-300 dark:hover:bg-red-900/20"
                  disabled={change.isPending || rules.isError}
                  data-testid={`ohpp.pending.choice.remove.${choice.id}`}
                  onClick={() => setRemoval(choice)}
                >
                  Remove
                </button>
              </div>
            </li>
          ))}
        </ul>
      )}
      {removal && (
        <ConfirmDialog
          open
          onOpenChange={(open) => { if (!open) setRemoval(null) }}
          title="Remove saved choice?"
          description={`Remove this choice for app ${removal.appId} and category ${removal.category} from your saved choices.`}
          confirmLabel="Remove choice"
          variant="danger"
          onConfirm={() => change.mutate({ choice: removal, remove: true })}
        />
      )}
    </section>
  )
}
