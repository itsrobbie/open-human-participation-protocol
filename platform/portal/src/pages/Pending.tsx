import { useEffect, useRef, useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { api, client } from '../api/client'
import { useToast } from '../components/Toast'
import { ErrorState } from '../components/ErrorState'
import { PendingSkeleton } from '../components/Skeleton'
import { SaveChoiceForm, SavedChoices } from '../components/SavedChoices'
import { QuestionAnswer, type Answer, type PendingRequest } from '../components/QuestionAnswer'
import { link, muted, plainText, primary, Reference, secondary, surface, timestamp } from '../components/QuestionDetails'

const pendingKey = ['web-approvals-pending']
const poll = 3000

async function getInbox(signal: AbortSignal, checkPolicy: boolean): Promise<PendingRequest[] | null> {
  if (checkPolicy) {
    const { data, response } = await client.GET('/api/web-approvals/status', { signal })
    if (!response.ok || !data) throw new Error('Status unavailable')
    if ((data as { enabled: boolean }).enabled !== true) return null
  }
  const { data, response } = await client.GET('/api/web-approvals/pending', { signal })
  if (response.status === 403 || response.status === 401) return null
  if (!response.ok || !Array.isArray(data)) throw new Error('Questions unavailable')
  return (data as PendingRequest[]).map(request => request.requiresDevice ? {
    ...request, actionSummary: '', description: null, rationale: null,
    options: null, category: null, placeholder: null, delegatedTo: null,
  } : request)
}

export function Pending() {
  return (
    <div className="mx-auto max-w-3xl text-[#101D3B] [overflow-wrap:anywhere] dark:text-slate-50">
      <div className="mb-2 flex flex-wrap items-center justify-between gap-2">
        <h1 className="text-3xl font-bold tracking-tight" data-testid="ohpp.pending.heading">Questions</h1>
        <a href="#saved-choices" className={`py-2 text-sm ${link}`}>Saved choices</a>
      </div>
      <BrowserPending />
      <SavedChoices />
    </div>
  )
}

type Outcome = 'sending' | 'assigning' | 'assigned' | 'sent' | 'rejected' | 'assignmentFailed' | 'uncertain' | 'conflict' | 'expired'
type Action = { answer: Answer } | { delegateUserId: string }

function BrowserPending() {
  const cache = useQueryClient()
  const [outcomes, setOutcomes] = useState(new Map<string, Outcome>())
  const busy = useRef(false)
  const sending = [...outcomes.values()].some(state => state === 'sending' || state === 'assigning')
  const inbox = useQuery({
    queryKey: pendingKey,
    // The pending endpoint checks eligibility on every poll. Recheck status
    // before loading the first list and after any access denial.
    queryFn: ({ signal }) => getInbox(signal, !cache.getQueryData(pendingKey)),
    refetchInterval: poll,
    enabled: !sending,
    networkMode: 'always',
    staleTime: 0, gcTime: 0, retry: false,
  })

  function update(id: string, outcome?: Outcome) {
    setOutcomes(previous => {
      const next = new Map(previous)
      if (outcome) next.set(id, outcome)
      else next.delete(id)
      return next
    })
  }

  // Keep answers out of the mutation cache. Never replay a write on reconnect.
  async function submit(request: PendingRequest, action: Action) {
    if (busy.current || inbox.isError || !cache.getQueryData<PendingRequest[]>(pendingKey)?.includes(request)) return
    const id = request.id
    if (request.expiresAt && !(Date.parse(request.expiresAt) > Date.now())) {
      update(id, 'expired')
      return
    }
    const assign = 'delegateUserId' in action
    busy.current = true
    update(id, assign ? 'assigning' : 'sending')
    await cache.cancelQueries({ queryKey: pendingKey })
    const params = { path: { requestId: id } }
    try {
      const { response } = assign
        ? await client.POST('/api/web-approvals/{requestId}/delegate', { params, body: action })
        : await client.POST('/api/web-approvals/{requestId}/resolve', { params, body: action.answer })
      if (response.ok) {
        update(id, assign ? 'assigned' : 'sent')
        void cache.invalidateQueries({ queryKey: ['history'] })
        void cache.invalidateQueries({ queryKey: ['user-summary'] })
      } else if (response.status === 403 || response.status === 401) {
        cache.setQueryData(pendingKey, null)
        update(id)
      } else if (response.status === 400 || response.status === 422) {
        update(id, assign ? 'assignmentFailed' : 'rejected')
      } else if (response.status === 410) {
        update(id, 'expired')
      } else {
        update(id, [404, 409].includes(response.status) ? 'conflict' : 'uncertain')
      }
    } catch {
      update(id, 'uncertain')
    } finally {
      busy.current = false
    }
  }

  if (inbox.isPending) return <PendingSkeleton />
  if (inbox.data === null) return <PhoneNotice retry={() => void inbox.refetch()} failed={inbox.isError} />

  const requests = inbox.data ?? []
  const visible = requests.filter(request => !['sent', 'conflict', 'expired'].includes(outcomes.get(request.id) ?? ''))
  const stale = inbox.isError || inbox.isPaused
  return (
    <>
      {stale && (
        <div role="alert" className="my-4">
          <ErrorState
            message={`Couldn’t refresh questions. Check your connection.${inbox.dataUpdatedAt ? ' Last updated ' + timestamp(inbox.dataUpdatedAt) : ''}`}
            onRetry={() => void inbox.refetch()}
          />
        </div>
      )}
      {[...outcomes].map(([id, state]) => {
        const current = requests.find(item => item.id === id)
        const unresolved = state === 'uncertain' && !current
        if (state === 'conflict' || unresolved || state === 'expired' || state === 'sent') {
          return <Result key={id} id={id} state={state} />
        }
        return null
      })}
      {!stale && visible.length === 0 && !sending && (
        <div className={`my-5 ${surface}`} data-testid="ohpp.pending.empty">
          <h2 className="text-lg font-semibold">No questions waiting</h2>
          <p className={muted}>Questions from services you connect will appear here automatically.</p>
          <a className={`mt-3 inline-block py-2 ${link}`} href="/register-app">Connect a service</a>
        </div>
      )}
      {visible.length > 0 && (
        <div className="space-y-5">
          <p className={muted}><span className="mr-2 inline-block size-2 rounded-full bg-[#FF5B30]" />
            {visible.length} waiting · Check the service and details before you reply. Choosing an option doesn’t send it.
          </p>
          {visible.map(request => (
            <RequestCard
              key={JSON.stringify(request)} request={request} state={outcomes.get(request.id)}
              locked={sending || stale}
              onDecision={action => void submit(request, action)}
              check={async () => {
                const result = await inbox.refetch()
                if (result.isSuccess && result.data?.some(item => item.id === request.id)) update(request.id)
              }}
            />
          ))}
        </div>
      )}
      {inbox.data && <OwnResolverId />}
    </>
  )
}

function PhoneNotice({ retry, failed }: { retry: () => void; failed: boolean }) {
  const summary = useQuery({
    queryKey: ['user-summary'], queryFn: api.getUserSummary, retry: false, refetchInterval: 15000,
  })
  return (
    <div className={`mt-5 space-y-3 ${surface}`} data-testid="ohpp.pending.disabled-notice">
      <h2 className="text-xl font-semibold">Open OHPP on your enrolled iPhone</h2>
      {typeof summary.data?.pendingCount === 'number' && <p>{summary.data.pendingCount} waiting</p>}
      <p className={muted}>You can’t answer or assign questions here while a device with a key is connected. If you’ve lost access, ask the service for a new question after setting up a replacement.</p>
      {failed && <p role="alert">Couldn’t refresh access.</p>}
      <button type="button" className={secondary} onClick={retry}>Check again</button>
    </div>
  )
}

function Result({ id, state }: { id: string; state: Outcome }) {
  const check = state === 'conflict' || state === 'uncertain'
  const status = useQuery({
    queryKey: ['question-outcome', id],
    queryFn: async () => {
      const entry = await api.getHistoryDetail(id)
      return entry?.requestId === id && ['Resolved', 'Expired', 'Cancelled'].includes(entry.status)
        ? entry.status : null
    },
    enabled: check, retry: false, gcTime: 0,
    refetchInterval: query => query.state.data || query.state.dataUpdateCount + query.state.errorUpdateCount >= 4 ? false : poll,
  })
  const message = state === 'sent' ? 'Answer recorded by your provider. Check with the service for the outcome.'
    : state === 'expired' || status.data === 'Expired' ? 'Time ran out. Ask the service for a new question.'
    : status.data === 'Resolved' ? 'Already answered. Check the recorded answer in History.'
    : status.data === 'Cancelled' ? 'The question was cancelled.'
    : status.isFetching ? 'Checking the record…'
    : 'We couldn’t confirm the result. Check History or contact the service before trying again.'
  return (
    <div className={`my-4 space-y-2 ${surface}`} role="status">
      <p className="font-semibold">{message}</p>
      <Reference id={id} />
      <a className={`inline-block py-2 ${link}`} href="/history">View History</a>
      {check && !status.data && <button type="button" data-testid={`ohpp.pending.check-status.${id}`} className={`ml-3 ${secondary}`} onClick={() => void status.refetch()}>Check status</button>}
    </div>
  )
}

function RequestCard({ request, state, locked, onDecision, check }: {
  request: PendingRequest
  state?: Outcome
  locked: boolean
  onDecision: (action: Action) => void
  check: () => Promise<void>
}) {
  const [closed, setClosed] = useState(false)
  const heading = useRef<HTMLHeadingElement>(null)
  const { id, appId, category, delegatedToMe, expiresAt } = request
  const assigned = !delegatedToMe && request.delegatedTo
  const owner = !delegatedToMe && !assigned && !request.masked && request.type.toLowerCase() === 'select'
    && !!request.options?.some(option => !option.freeText && option.key?.trim() && option.label?.trim())
    && new Set(request.options.map(option => option.key)).size === request.options.length
  const waiting = state === 'sending' || state === 'assigning'
  const uncertain = state === 'uncertain'
  const deadline = expiresAt ? Date.parse(expiresAt) : Infinity
  const [expired, setExpired] = useState(!(deadline > Date.now()))

  useEffect(() => {
    if (!Number.isFinite(deadline) || expired) return
    let timer: number
    function tick() {
      const remaining = deadline - Date.now()
      if (remaining <= 0) setExpired(true)
      else timer = window.setTimeout(tick, Math.min(remaining, 2147483647))
    }
    tick()
    return () => window.clearTimeout(timer)
  }, [deadline, expired])

  return (
    <article className={`space-y-4 ${surface}`} data-testid={`ohpp.pending.card.${id}`} aria-labelledby={`question-${id}`}>
      <div className="flex flex-wrap items-center justify-between gap-2 text-sm">
        <p className="font-semibold text-[#184BEB] dark:text-blue-300">From <bdi data-testid={`ohpp.pending.sender.${appId}`}>{request.appName && request.appName !== appId ? `${request.appName} (${appId})` : appId}</bdi></p>
        {expiresAt && <p className="rounded-lg bg-orange-50 px-2.5 py-1 text-orange-900 dark:bg-orange-950 dark:text-orange-200">
          Reply by <time dateTime={expiresAt}>{timestamp(expiresAt)}</time>
        </p>}
      </div>
      <h2 ref={heading} tabIndex={-1} className="text-xl font-bold tracking-tight sm:text-2xl" id={`question-${id}`}>
        <bdi>{request.requiresDevice ? 'Private question' : request.actionSummary}</bdi>
      </h2>
      {request.requiresDevice ? (
        <p className={muted} data-testid={`ohpp.pending.requires-device.${id}`}>
          This question requires your enrolled device. If it’s no longer available, ask the service for a new question.
        </p>
      ) : <>
        {!closed && (request.description || request.rationale) && (
          <div className={`space-y-2 whitespace-pre-line border-l-2 border-blue-200 pl-4 dark:border-blue-500 ${muted}`}>
            {request.description && <p dir="auto">{plainText(request.description)}</p>}
            {request.rationale && <p dir="auto">{plainText(request.rationale)}</p>}
          </div>
        )}
        {delegatedToMe && <p className={muted} data-testid={`ohpp.pending.delegated-to-me.${id}`}>Delegated to you. You can answer once and can’t pass this question on.</p>}
        {waiting && <p role="status" className="font-semibold">{state === 'sending' ? 'Sending…' : 'Assigning…'}</p>}
        {assigned || state === 'assigned' ? (
          <p role="status" data-testid={`ohpp.pending.assigned.${id}`}>
            Assigned to delegate <bdi>{assigned}</bdi>. Waiting for their answer. You can no longer answer this question.
          </p>
        ) : expired && !waiting && !uncertain ? (
          <p role="status">Time ran out. Ask the service for a new question.</p>
        ) : (
          <>
            {uncertain && (
              <div className="space-y-2" role="alert">
                <p>We couldn’t check whether your answer or assignment arrived. Check status before sending again.</p>
                <button type="button" className={secondary} onClick={() => void check()}>Check status</button>
              </div>
            )}
            {state === 'rejected' && <p role="alert">The provider rejected this answer. Review it and try again.</p>}
            <fieldset aria-labelledby={`question-${id}`} className="min-w-0 border-t border-slate-200 pt-4 dark:border-slate-700" disabled={locked || uncertain}>
              {closed ? (
                <button type="button" className={secondary} data-testid="ohpp.pending.reopen" onClick={() => {
                  setClosed(false)
                  heading.current?.focus()
                }}>Answer yourself</button>
              ) : (
                <QuestionAnswer
                  key={request.masked && (locked || !!state) ? state ?? 'locked' : 'draft'}
                  request={request}
                  onSend={answer => onDecision({ answer })}
                  onClose={() => {
                    setClosed(true)
                    heading.current?.focus()
                  }}
                />
              )}
              {owner && !closed && (
                <DelegateAssignmentForm
                  request={request}
                  onDelegate={onDecision}
                  isDelegating={state === 'assigning'}
                  delegateError={state === 'assignmentFailed' ? 'Could not assign this delegate. Check the ID and try again.' : null}
                />
              )}
            </fieldset>
            {owner && !closed && !locked && !uncertain && appId.trim() && category?.trim() && (
              <SaveChoiceForm
                requestId={id} appId={appId} category={category}
                options={request.options?.filter(option => option.key?.trim() && option.label?.trim() && !option.freeText) ?? []}
              />
            )}
          </>
        )}
      </>}
      <div className="space-y-1">
        <Reference id={id} />
        <details className="text-sm">
          <summary className="w-fit cursor-pointer py-2 font-medium">Question details</summary>
          <p className={muted}>Asked {timestamp(request.createdAt)}{category && ` · ${category}`}</p>
          <p className={muted}>The provider records the answer and how it was given. Only the service can confirm the outcome.</p>
        </details>
      </div>
    </article>
  )
}

/**
 * The signed-in user's own Resolver user ID, from POST /api/users/me
 * (CreateOrGetProfile returns the User record, whose `id` is the Resolver user UUID).
 * Owners share this ID so someone can assign a request to them.
 */
async function getMyResolverUserId(): Promise<string> {
  const { data, error } = await client.POST('/api/users/me')
  if (error) throw new Error('Failed to fetch your Resolver user ID')
  const id = (data as { id?: unknown } | undefined)?.id
  if (typeof id !== 'string' || !id) throw new Error('Resolver user ID missing from profile response')
  return id
}

// --- Own Resolver user ID (shareable so others can assign requests to you) ---

function OwnResolverId() {
  const [open, setOpen] = useState(false)
  const { data: userId, isError, refetch } = useQuery({
    queryKey: ['resolver-user-id'], queryFn: getMyResolverUserId, enabled: open, retry: false, gcTime: 0,
  })
  const { toast } = useToast()
  const [copied, setCopied] = useState(false)

  const copy = async (userId: string) => {
    try {
      await navigator.clipboard.writeText(userId)
      setCopied(true)
      toast('Your Resolver user ID copied.', 'success')
    } catch {
      toast('Select the ID to copy it manually.', 'error')
    }
  }

  return (
    <div className="my-4" data-testid="ohpp.pending.own-id">
      <button type="button" aria-expanded={open} data-testid="ohpp.pending.own-id.open" className={secondary} onClick={() => setOpen(!open)}>
        {open ? 'Hide my ID' : 'Share my ID to answer for someone else'}
      </button>
      {open && (
        <div className="mt-3 space-y-2">
          <p className={muted}>Only share your Resolver user ID with someone you trust on this provider. They can assign you a question. They can’t access your account.</p>
          {isError ? <ErrorState message="Couldn’t load your ID." onRetry={() => void refetch()} /> : !userId ? <p role="status">Loading ID…</p> : (
            <div className="flex flex-wrap items-center gap-2">
              <span
                className="font-mono text-sm break-all text-slate-800 dark:text-slate-100"
                data-testid="ohpp.pending.own-id.value"
              >
                {userId}
              </span>
              <button
                type="button"
                data-testid="ohpp.pending.own-id.copy"
                onClick={() => void copy(userId)}
                className={secondary}
              >
                {copied ? 'Copied' : 'Copy my Resolver user ID'}
              </button>
            </div>
          )}
        </div>
      )}
    </div>
  )
}

// --- Delegate assignment (owner of a pending single-select request) ---

const UUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

function DelegateAssignmentForm({
  request,
  onDelegate,
  isDelegating,
  delegateError,
}: {
  request: PendingRequest
  onDelegate: (input: { delegateUserId: string }) => void
  isDelegating: boolean
  delegateError: string | null
}) {
  const [open, setOpen] = useState(false)
  const { data: myUserId, isError, refetch } = useQuery({
    queryKey: ['resolver-user-id'], queryFn: getMyResolverUserId, enabled: open, retry: false, gcTime: 0,
  })
  const [delegateId, setDelegateId] = useState('')
  const [stage, setStage] = useState<'idle' | 'review'>('idle')
  const [validationError, setValidationError] = useState<string | null>(null)

  const inputId = `delegate-user-id-${request.id}`

  const review = () => {
    const candidate = delegateId.trim()
    if (!UUID_PATTERN.test(candidate)) {
      setValidationError(
        "Enter a valid Resolver user ID (a UUID, e.g. 22222222-2222-2222-2222-222222222222).",
      )
      setStage('idle')
      return
    }
    if (myUserId && candidate.toLowerCase() === myUserId.toLowerCase()) {
      setValidationError('You cannot assign this request to yourself. Enter another Resolver user ID.')
      setStage('idle')
      return
    }
    setValidationError(null)
    setStage('review')
  }

  const confirm = () => {
    if (stage === 'review' && myUserId && delegateId.trim().toLowerCase() !== myUserId.toLowerCase()) {
      onDelegate({ delegateUserId: delegateId.trim() })
    }
  }

  if (!open) {
    return (
      <div className="pt-3 mt-3 border-t border-gray-100 dark:border-slate-700">
        <button
          type="button"
          data-testid={`ohpp.pending.delegate.open.${request.id}`}
          onClick={() => setOpen(true)}
          className={secondary}
        >
          Let someone else answer
        </button>
      </div>
    )
  }

  return (
    <div className="pt-3 mt-3 border-t border-gray-100 dark:border-slate-700">
      <p className="text-sm font-medium text-gray-800 dark:text-slate-100 mb-1">
        Assign this request to a delegate
      </p>
      <p className="text-sm text-gray-600 dark:text-slate-400 mb-3">
        They’ll see the question, details, reasons, deadline and choices. Use an ID from this provider.
        We can’t verify who owns the ID. Check it directly with the person before sharing.
      </p>
      {isError && <ErrorState message="Couldn’t check your ID." onRetry={() => void refetch()} />}

      <label htmlFor={inputId} className="block text-sm text-gray-700 dark:text-slate-300 mb-1">
        Delegate's Resolver user ID
      </label>
      <div className="flex flex-wrap gap-2">
        <input
          id={inputId}
          data-testid={`ohpp.pending.delegate.input.${request.id}`}
          type="text"
          autoComplete="off"
          spellCheck={false}
          value={delegateId}
          onChange={(e) => {
            setStage('idle')
            setDelegateId(e.target.value)
            setValidationError(null)
          }}
          placeholder="22222222-2222-2222-2222-222222222222"
          aria-invalid={validationError ? true : undefined}
          aria-describedby={validationError ? `${inputId}-error` : undefined}
          className="flex-1 w-full min-w-0 basis-56 border border-gray-300 dark:border-slate-600 rounded-md px-3 py-2 text-base font-mono focus:ring-2 focus:ring-blue-500 focus:border-blue-500 dark:bg-slate-800 dark:text-slate-100"
        />
        <button
          type="button"
          data-testid={`ohpp.pending.delegate.review.${request.id}`}
          onClick={review}
          disabled={isDelegating || !myUserId}
          className={primary}
        >
          Review assignment
        </button>
        <button
          type="button"
          data-testid={`ohpp.pending.delegate.cancel.${request.id}`}
          onClick={() => {
            setDelegateId('')
            setOpen(false)
            setStage('idle')
            setValidationError(null)
          }}
          disabled={isDelegating}
          className={secondary}
        >
          Cancel
        </button>
      </div>

      {validationError && (
        <p
          id={`${inputId}-error`}
          role="alert"
          className="text-sm text-red-700 dark:text-red-300 mt-2"
          data-testid={`ohpp.pending.delegate.validation-error.${request.id}`}
        >
          {validationError}
        </p>
      )}

      {stage === 'review' && (
        <div
          className="mt-4 border border-blue-200 dark:border-blue-700 bg-blue-50 dark:bg-blue-900/20 rounded-md p-4"
          data-testid={`ohpp.pending.delegate.confirm-panel.${request.id}`}
        >
          <p className="text-sm text-blue-900 dark:text-blue-100">
            Assign this request to Resolver user{' '}
            <span className="font-mono break-all">{delegateId.trim()}</span>?
          </p>
          <p className="text-sm text-blue-800 dark:text-blue-200 mt-2">
            They can submit one answer to <bdi>{request.appId}</bdi> and can’t pass this on.
            You’ll no longer be able to answer. You can’t take it back after assigning it.
          </p>
          {delegateError && (
            <p role="alert" className="text-sm text-red-700 dark:text-red-300 mt-2">
              {delegateError}
            </p>
          )}
          <div className="flex flex-wrap gap-2 mt-4">
            <button
              type="button"
              data-testid={`ohpp.pending.delegate.confirm.${request.id}`}
              onClick={confirm}
              disabled={isDelegating}
              className={primary}
            >
              {isDelegating ? 'Assigning…' : 'Confirm assignment'}
            </button>
            <button
              type="button"
              data-testid={`ohpp.pending.delegate.back.${request.id}`}
              onClick={() => setStage('idle')}
              disabled={isDelegating}
              className={secondary}
            >
              Back
            </button>
          </div>
        </div>
      )}
    </div>
  )
}
