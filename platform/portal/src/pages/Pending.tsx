import { useState } from 'react'
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query'
import { ensureFreshToken } from '../auth/token'
import { useToast } from '../components/Toast'
import { ErrorState } from '../components/ErrorState'
import { PendingSkeleton } from '../components/Skeleton'
import { SaveChoiceForm, SavedChoices } from '../components/SavedChoices'
import { formatRelativeTime, formatDateTime } from '../utils/time'
import { EmptyState } from '../components/EmptyState'
import { client } from '../api/client'

// --- Types matching the enriched API response ---

interface WebApprovalsStatus {
  enabled: boolean
  reason: string | null
}

interface RequestOption {
  key: string
  label: string
  freeText?: boolean
}

interface PendingRequest {
  id: string
  appId: string
  category?: string | null
  requiresDevice?: boolean
  actionSummary: string
  description: string | null
  rationale: string | null
  type: string
  options: RequestOption[] | null
  placeholder: string | null
  masked: boolean
  keyboard: string | null
  expiresAt: string | null
  createdAt: string
  /** Set on the owner's copy once the request has been assigned to a delegate. */
  delegatedTo?: string | null
  /** True on the delegate's copy when the owner assigned this request to the signed-in user. */
  delegatedToMe?: boolean | null
}

interface ResolvePayload {
  requestId: string
  selectedOption?: string
  selectedOptions?: string[]
  value?: string
}

// --- API calls ---

async function getWebApprovalsStatus(): Promise<WebApprovalsStatus> {
  const token = await ensureFreshToken()
  const res = await fetch('/api/web-approvals/status', {
    headers: { Authorization: `Bearer ${token}` },
  })
  if (!res.ok) throw new Error('Failed to fetch status')
  return res.json()
}

async function getPendingRequests(): Promise<PendingRequest[]> {
  const token = await ensureFreshToken()
  const res = await fetch('/api/web-approvals/pending', {
    headers: { Authorization: `Bearer ${token}` },
  })
  if (!res.ok) throw new Error('Failed to fetch pending')
  return res.json()
}

async function resolveRequest(payload: ResolvePayload): Promise<void> {
  const token = await ensureFreshToken()
  const { requestId, ...body } = payload
  const res = await fetch(`/api/web-approvals/${requestId}/resolve`, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      Authorization: `Bearer ${token}`,
    },
    body: JSON.stringify(body),
  })
  if (!res.ok) {
    const errorBody = await res.text()
    throw new Error(errorBody || 'Failed to resolve')
  }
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

async function delegateRequest(requestId: string, delegateUserId: string): Promise<void> {
  const { error, response } = await client.POST('/api/web-approvals/{requestId}/delegate', {
    params: { path: { requestId } },
    body: { delegateUserId },
  })
  if (error || !response.ok) {
    const detail = (error as { error?: unknown } | undefined)?.error
    throw new Error(typeof detail === 'string' && detail ? detail : `Assignment failed (${response.status})`)
  }
}

// --- Page component ---

export function Pending() {
  return (
    <div>
      <div className="mb-4 flex flex-wrap items-baseline justify-between gap-2">
        <h1 className="text-2xl font-bold" data-testid="ohpp.pending.heading">Pending Requests</h1>
        <a href="#saved-choices" className="text-sm font-medium text-indigo-700 hover:underline dark:text-indigo-300">
          Saved choices
        </a>
      </div>
      <BrowserPending />
      <SavedChoices />
    </div>
  )
}

function BrowserPending() {
  const queryClient = useQueryClient()
  const { toast } = useToast()

  const { data: status, isLoading: statusLoading, error: statusError, refetch: refetchStatus } = useQuery({
    queryKey: ['web-approvals-status'],
    queryFn: getWebApprovalsStatus,
  })

  const { data: pending, isLoading: pendingLoading } = useQuery({
    queryKey: ['web-approvals-pending'],
    queryFn: getPendingRequests,
    enabled: status?.enabled === true,
    refetchInterval: 3000,
  })

  const resolveMutation = useMutation({
    mutationFn: (payload: ResolvePayload) => resolveRequest(payload),
    onMutate: async (payload) => {
      await queryClient.cancelQueries({ queryKey: ['web-approvals-pending'] })
      const previous = queryClient.getQueryData<PendingRequest[]>(['web-approvals-pending'])
      queryClient.setQueryData<PendingRequest[]>(
        ['web-approvals-pending'],
        (old) => old?.filter((r) => r.id !== payload.requestId) ?? []
      )
      return { previous }
    },
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['history'] })
      toast('Response submitted.', 'success')
    },
    onError: (_error, _payload, context) => {
      if (context?.previous) {
        queryClient.setQueryData(['web-approvals-pending'], context.previous)
      }
      toast('Failed to submit response.', 'error')
    },
    onSettled: () => {
      queryClient.invalidateQueries({ queryKey: ['web-approvals-pending'] })
    },
  })

  const delegateMutation = useMutation({
    mutationFn: ({ requestId, delegateUserId }: { requestId: string; delegateUserId: string }) =>
      delegateRequest(requestId, delegateUserId),
    onSuccess: () => {
      // The pending list now carries delegatedTo; refetch so the owner's card
      // switches to the assigned state and the answer controls disappear.
      queryClient.invalidateQueries({ queryKey: ['web-approvals-pending'] })
      toast('Request assigned to your delegate.', 'success')
    },
    onError: (error) => {
      toast(error instanceof Error && error.message ? error.message : 'Could not assign this delegate.', 'error')
    },
  })

  const { data: myUserId } = useQuery({
    queryKey: ['resolver-user-id'],
    queryFn: getMyResolverUserId,
    enabled: status?.enabled === true,
    retry: false,
  })

  if (statusLoading) return <PendingSkeleton />
  if (statusError) return <ErrorState message="Failed to load approval status." onRetry={() => refetchStatus()} />

  if (!status?.enabled) {
    return (
      <div className="bg-yellow-50 dark:bg-yellow-900/20 border border-yellow-200 dark:border-yellow-700 rounded-lg p-6" data-testid="ohpp.pending.disabled-notice">
        <h2 className="font-semibold text-yellow-800 dark:text-yellow-200 mb-2">Web approvals disabled</h2>
        <p className="text-yellow-700 dark:text-yellow-300 text-sm">
          You have a registered device with a key. Respond to requests from your device instead.
        </p>
        <p className="text-yellow-600 dark:text-yellow-400 text-xs mt-2">
          Web responses are only available when no devices with keys are connected — this prevents
          agents from responding through the browser.
        </p>
      </div>
    )
  }

  return (
    <>
      <p className="text-gray-600 dark:text-slate-400 text-sm mb-6">
        Respond to participation requests directly in the browser.
      </p>

      {myUserId && (
        <OwnResolverId userId={myUserId} />
      )}

      {pendingLoading && <PendingSkeleton />}

      {pending?.length === 0 && (
        <div data-testid="ohpp.pending.empty">
          <EmptyState
            icon="pending"
            title="No pending requests"
            description="Requests will appear here when apps need your participation."
          />
        </div>
      )}

      <div className="space-y-4" aria-live="polite" aria-relevant="additions removals">
        {pending?.map((req) => (
          <RequestCard
            key={req.id}
            request={req}
            onResolve={(payload) => resolveMutation.mutate(payload)}
            isResolving={resolveMutation.isPending}
            myUserId={myUserId}
            onDelegate={({ delegateUserId }) =>
              delegateMutation.mutate({ requestId: req.id, delegateUserId })
            }
            isDelegating={delegateMutation.isPending && delegateMutation.variables?.requestId === req.id}
            delegateError={
              delegateMutation.isError && delegateMutation.variables?.requestId === req.id
                ? 'Could not assign this delegate. Check the Resolver user ID and try again.'
                : null
            }
          />
        ))}
      </div>
    </>
  )
}

// --- Request card: renders type-specific UI ---

function RequestCard({
  request,
  onResolve,
  isResolving,
  myUserId,
  onDelegate,
  isDelegating,
  delegateError,
}: {
  request: PendingRequest
  onResolve: (payload: ResolvePayload) => void
  isResolving: boolean
  myUserId?: string
  onDelegate: (input: { delegateUserId: string }) => void
  isDelegating: boolean
  delegateError: string | null
}) {
  const isSingleSelect = request.type.toLowerCase() === 'select'
  const isDelegatedToMe = request.delegatedToMe === true
  const assignedTo = isDelegatedToMe ? null : request.delegatedTo
  const requiresDevice = request.requiresDevice === true
  const isOwnerSelect = !requiresDevice && isSingleSelect && !assignedTo && !isDelegatedToMe
  const category = request.category
  return (
    <div
      data-testid={`ohpp.pending.card.${request.id}`}
      className="bg-white dark:bg-slate-800 rounded-lg p-5 shadow-sm dark:shadow-slate-900/20 border border-gray-200 dark:border-slate-700"
    >
      <div className="flex justify-between items-start mb-3">
        <div className="flex items-start gap-3">
          <RequestTypeIcon type={request.type} />
          <div>
            <p className="font-medium text-lg">{request.actionSummary}</p>
            <p className="text-sm text-gray-500 dark:text-slate-400 mt-1">
              From: <span className="font-mono text-xs">{request.appId}</span>
            </p>
          </div>
        </div>
        <span className="text-xs text-gray-600 dark:text-slate-300">
          {formatRelativeTime(request.createdAt)}
        </span>
      </div>

      {/* Description (from the requesting app) */}
      {request.description && (
        <p className="text-sm text-gray-700 dark:text-slate-300 mb-3 whitespace-pre-line">
          {request.description}
        </p>
      )}

      {/* Rationale */}
      {request.rationale && (
        <p className="text-xs text-gray-500 dark:text-slate-400 italic mb-3">
          {request.rationale}
        </p>
      )}

      {isDelegatedToMe && (
        <p
          className="text-xs font-medium text-violet-800 dark:text-violet-200 bg-violet-50 dark:bg-violet-900/20 border border-violet-200 dark:border-violet-700 rounded-md px-3 py-2 mb-3"
          data-testid={`ohpp.pending.delegated-to-me.${request.id}`}
        >
          Delegated to you by the request owner. Answering submits your decision for this
          request; you cannot delegate it further.
        </p>
      )}

      {assignedTo && (
        <p
          className="text-xs font-medium text-violet-800 dark:text-violet-200 bg-violet-50 dark:bg-violet-900/20 border border-violet-200 dark:border-violet-700 rounded-md px-3 py-2 mb-3"
          data-testid={`ohpp.pending.assigned.${request.id}`}
          role="status"
        >
          Assigned to delegate{' '}
          <span className="font-mono break-all">{assignedTo}</span>. Waiting for their
          answer — you can no longer answer this request.
        </p>
      )}

      {request.expiresAt && (
        <p className="text-xs text-orange-700 dark:text-orange-400 mb-3">
          Expires: {formatDateTime(request.expiresAt)}
        </p>
      )}

      {requiresDevice ? (
        <p
          className="rounded-md bg-yellow-50 px-3 py-2 text-sm text-yellow-800 dark:bg-yellow-900/20 dark:text-yellow-200"
          data-testid={`ohpp.pending.requires-device.${request.id}`}
        >
          This request requires your enrolled device. No enrolled device is available to answer it.
        </p>
      ) : assignedTo ? (
        <p className="pt-3 border-t border-gray-100 dark:border-slate-700 text-sm text-gray-600 dark:text-slate-300">
          This request is with your delegate{request.expiresAt ? ' until it expires' : ''}. It
          will leave this list once they answer.
        </p>
      ) : (
        <div className="pt-3 border-t border-gray-100 dark:border-slate-700">
          <ResponseInput
            request={request}
            onResolve={onResolve}
            isResolving={isResolving}
          />
        </div>
      )}

      {isOwnerSelect && (
        <DelegateAssignmentForm
          request={request}
          myUserId={myUserId}
          onDelegate={onDelegate}
          isDelegating={isDelegating}
          delegateError={delegateError}
        />
      )}
      {isOwnerSelect && request.appId.trim() && category?.trim() && (
        <SaveChoiceForm
          key={JSON.stringify([request.appId, category])}
          requestId={request.id}
          appId={request.appId}
          category={category}
          options={request.options?.filter((option) => option.key?.trim() && !option.freeText) ?? []}
        />
      )}
    </div>
  )
}

// --- Own Resolver user ID (shareable so others can assign requests to you) ---

function OwnResolverId({ userId }: { userId: string }) {
  const { toast } = useToast()
  const [copied, setCopied] = useState(false)

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(userId)
      setCopied(true)
      toast('Your Resolver user ID copied.', 'success')
    } catch {
      toast('Could not copy automatically — select the ID to copy it manually.', 'error')
    }
  }

  return (
    <div
      className="bg-slate-50 dark:bg-slate-800 border border-slate-200 dark:border-slate-700 rounded-lg p-4 mb-6"
      data-testid="ohpp.pending.own-id"
    >
      <p className="text-sm font-medium text-slate-800 dark:text-slate-100">Your Resolver user ID</p>
      <p className="text-xs text-slate-600 dark:text-slate-400 mt-1 mb-3">
        Share this ID with someone who owns a single-select request so they can assign it to you
        to answer. Sharing it only lets them delegate one of their requests to you — it does not
        sign you in or share your other requests.
      </p>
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
          onClick={() => void copy()}
          className="px-3 py-1.5 rounded-md text-sm font-medium bg-slate-200 dark:bg-slate-700 text-slate-800 dark:text-slate-100 hover:bg-slate-300 dark:hover:bg-slate-600 transition-colors"
        >
          {copied ? 'Copied' : 'Copy my Resolver user ID'}
        </button>
      </div>
    </div>
  )
}

// --- Delegate assignment (owner of a pending single-select request) ---

const UUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

function DelegateAssignmentForm({
  request,
  myUserId,
  onDelegate,
  isDelegating,
  delegateError,
}: {
  request: PendingRequest
  myUserId?: string
  onDelegate: (input: { delegateUserId: string }) => void
  isDelegating: boolean
  delegateError: string | null
}) {
  const [open, setOpen] = useState(false)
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
    onDelegate({ delegateUserId: delegateId.trim() })
  }

  if (!open) {
    return (
      <div className="pt-3 mt-3 border-t border-gray-100 dark:border-slate-700">
        <button
          type="button"
          data-testid={`ohpp.pending.delegate.open.${request.id}`}
          onClick={() => setOpen(true)}
          className="px-4 py-2 rounded-md text-sm font-medium bg-white dark:bg-slate-800 text-indigo-700 dark:text-indigo-300 border border-indigo-300 dark:border-indigo-600 hover:bg-indigo-50 dark:hover:bg-indigo-900/20 transition-colors"
        >
          Assign to a delegate instead
        </button>
      </div>
    )
  }

  return (
    <div className="pt-3 mt-3 border-t border-gray-100 dark:border-slate-700">
      <p className="text-sm font-medium text-gray-800 dark:text-slate-100 mb-1">
        Assign this request to a delegate
      </p>
      <p className="text-xs text-gray-600 dark:text-slate-400 mb-3">
        The delegate will see this request — its summary, description, rationale, expiry and
        options — and can submit one answer for it. Once assigned, you can no longer answer it
        yourself. The delegate must be an existing user of this Resolver, and they answer in the
        browser under the usual web-approval limits.
      </p>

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
            setDelegateId(e.target.value)
            setValidationError(null)
          }}
          placeholder="22222222-2222-2222-2222-222222222222"
          aria-invalid={validationError ? true : undefined}
          aria-describedby={validationError ? `${inputId}-error` : undefined}
          className="flex-1 min-w-52 border border-gray-300 dark:border-slate-600 rounded-md px-3 py-2 text-sm font-mono focus:ring-2 focus:ring-indigo-500 focus:border-indigo-500 dark:bg-slate-800 dark:text-slate-100"
        />
        <button
          type="button"
          data-testid={`ohpp.pending.delegate.review.${request.id}`}
          onClick={review}
          disabled={isDelegating}
          className="px-4 py-2 rounded-md text-sm font-medium bg-indigo-600 text-white hover:bg-indigo-700 disabled:opacity-50 transition-colors"
        >
          Review assignment
        </button>
        <button
          type="button"
          data-testid={`ohpp.pending.delegate.cancel.${request.id}`}
          onClick={() => {
            setOpen(false)
            setStage('idle')
            setValidationError(null)
          }}
          disabled={isDelegating}
          className="px-4 py-2 rounded-md text-sm font-medium text-gray-700 dark:text-slate-300 bg-gray-100 dark:bg-slate-700 rounded-md hover:bg-gray-200 dark:hover:bg-slate-600 disabled:opacity-50 transition-colors"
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
          className="mt-4 border border-indigo-200 dark:border-indigo-700 bg-indigo-50 dark:bg-indigo-900/20 rounded-md p-4"
          data-testid={`ohpp.pending.delegate.confirm-panel.${request.id}`}
        >
          <p className="text-sm text-indigo-900 dark:text-indigo-100">
            Assign this request to Resolver user{' '}
            <span className="font-mono break-all">{delegateId.trim()}</span>?
          </p>
          <p className="text-xs text-indigo-800 dark:text-indigo-200 mt-2">
            They will see this request and can submit one answer for it. You will stay assigned
            until they answer or the request expires, and you will no longer be able to answer
            it yourself. This cannot be chained to another delegate.
          </p>
          {delegateError && (
            <p role="alert" className="text-sm text-red-700 dark:text-red-300 mt-2">
              {delegateError}
            </p>
          )}
          <div className="flex gap-2 mt-4">
            <button
              type="button"
              data-testid={`ohpp.pending.delegate.confirm.${request.id}`}
              onClick={confirm}
              disabled={isDelegating}
              className="px-4 py-2 rounded-md text-sm font-medium bg-indigo-600 text-white hover:bg-indigo-700 disabled:opacity-50 transition-colors"
            >
              {isDelegating ? 'Assigning…' : 'Confirm assignment'}
            </button>
            <button
              type="button"
              data-testid={`ohpp.pending.delegate.back.${request.id}`}
              onClick={() => setStage('idle')}
              disabled={isDelegating}
              className="px-4 py-2 rounded-md text-sm font-medium text-gray-700 dark:text-slate-300 bg-gray-100 dark:bg-slate-700 hover:bg-gray-200 dark:hover:bg-slate-600 disabled:opacity-50 transition-colors"
            >
              Back
            </button>
          </div>
        </div>
      )}
    </div>
  )
}

// --- Type-specific response inputs ---

function ResponseInput({
  request,
  onResolve,
  isResolving,
}: {
  request: PendingRequest
  onResolve: (payload: ResolvePayload) => void
  isResolving: boolean
}) {
  const type = request.type.toLowerCase()

  if (type === 'select' && request.options && request.options.length > 0) {
    return <SelectResponse request={request} onResolve={onResolve} isResolving={isResolving} />
  }

  if (type === 'multiselect' && request.options && request.options.length > 0) {
    return <MultiselectResponse request={request} onResolve={onResolve} isResolving={isResolving} />
  }

  if (type === 'text' || type === 'number' || type === 'date' || type === 'datetime') {
    return <InputResponse request={request} onResolve={onResolve} isResolving={isResolving} />
  }

  if (type === 'signature') {
    return <SignatureResponse request={request} onResolve={onResolve} isResolving={isResolving} />
  }

  // Fallback for unknown types — show a text input
  return <InputResponse request={request} onResolve={onResolve} isResolving={isResolving} />
}

function SelectResponse({
  request,
  onResolve,
  isResolving,
}: {
  request: PendingRequest
  onResolve: (payload: ResolvePayload) => void
  isResolving: boolean
}) {
  return (
    <div className="flex flex-wrap gap-2">
      {request.options!.map((option) => (
        <button
          key={option.key}
          data-testid={`ohpp.pending.option.${option.key}`}
          onClick={() => onResolve({ requestId: request.id, selectedOption: option.key })}
          disabled={isResolving}
          className="px-4 py-2 rounded-md text-sm font-medium bg-indigo-600 text-white hover:bg-indigo-700 disabled:opacity-50 transition-colors"
        >
          {option.label}
        </button>
      ))}
    </div>
  )
}

function MultiselectResponse({
  request,
  onResolve,
  isResolving,
}: {
  request: PendingRequest
  onResolve: (payload: ResolvePayload) => void
  isResolving: boolean
}) {
  const [selected, setSelected] = useState<string[]>([])

  const toggle = (key: string) => {
    setSelected((prev) =>
      prev.includes(key) ? prev.filter((k) => k !== key) : [...prev, key]
    )
  }

  return (
    <div>
      <div className="space-y-2 mb-3">
        {request.options!.map((option) => (
          <label key={option.key} className="flex items-center gap-2 text-sm cursor-pointer">
            <input
              type="checkbox"
              data-testid={`ohpp.pending.multioption.${option.key}`}
              checked={selected.includes(option.key)}
              onChange={() => toggle(option.key)}
              className="rounded border-gray-300 dark:border-slate-600 text-indigo-600 focus:ring-indigo-500"
            />
            <span className="text-gray-700 dark:text-slate-300">{option.label}</span>
          </label>
        ))}
      </div>
      <button
        data-testid="ohpp.pending.multiselect.submit"
        onClick={() => onResolve({ requestId: request.id, selectedOptions: selected })}
        disabled={isResolving || selected.length === 0}
        className="px-4 py-2 rounded-md text-sm font-medium bg-indigo-600 text-white hover:bg-indigo-700 disabled:opacity-50 transition-colors"
      >
        Submit
      </button>
    </div>
  )
}

function InputResponse({
  request,
  onResolve,
  isResolving,
}: {
  request: PendingRequest
  onResolve: (payload: ResolvePayload) => void
  isResolving: boolean
}) {
  const [value, setValue] = useState('')

  const inputType = request.type.toLowerCase() === 'number' ? 'number'
    : request.type.toLowerCase() === 'date' ? 'date'
    : request.type.toLowerCase() === 'datetime' ? 'datetime-local'
    : 'text'

  return (
    <div className="flex gap-2">
      <input
        type={inputType}
        data-testid="ohpp.pending.input.field"
        value={value}
        onChange={(e) => setValue(e.target.value)}
        placeholder={request.placeholder ?? 'Your response...'}
        className="flex-1 border border-gray-300 dark:border-slate-600 rounded-md px-3 py-2 text-sm focus:ring-2 focus:ring-indigo-500 focus:border-indigo-500 dark:bg-slate-800 dark:text-slate-100"
      />
      <button
        data-testid="ohpp.pending.input.submit"
        onClick={() => onResolve({ requestId: request.id, value })}
        disabled={isResolving || !value.trim()}
        className="px-4 py-2 rounded-md text-sm font-medium bg-indigo-600 text-white hover:bg-indigo-700 disabled:opacity-50 transition-colors"
      >
        Submit
      </button>
    </div>
  )
}

function SignatureResponse({
  request,
  onResolve,
  isResolving,
}: {
  request: PendingRequest
  onResolve: (payload: ResolvePayload) => void
  isResolving: boolean
}) {
  return (
    <button
      data-testid="ohpp.pending.signature.submit"
      onClick={() => onResolve({ requestId: request.id, value: 'acknowledged' })}
      disabled={isResolving}
      className="px-4 py-2 rounded-md text-sm font-medium bg-indigo-600 text-white hover:bg-indigo-700 disabled:opacity-50 transition-colors"
    >
      I acknowledge
    </button>
  )
}

// --- Request type icons ---

const typeConfig: Record<string, { color: string; icon: React.ReactNode; label: string }> = {
  select: {
    color: 'bg-blue-100 text-blue-700 dark:bg-blue-900/30 dark:text-blue-300',
    label: 'Select',
    icon: (
      <svg className="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor" aria-hidden="true">
        <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M9 5H7a2 2 0 00-2 2v12a2 2 0 002 2h10a2 2 0 002-2V7a2 2 0 00-2-2h-2M9 5a2 2 0 002 2h2a2 2 0 002-2M9 5a2 2 0 012-2h2a2 2 0 012 2" />
      </svg>
    ),
  },
  multiselect: {
    color: 'bg-purple-100 text-purple-700 dark:bg-purple-900/30 dark:text-purple-300',
    label: 'Multi',
    icon: (
      <svg className="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor" aria-hidden="true">
        <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M4 6h16M4 10h16M4 14h16M4 18h16" />
      </svg>
    ),
  },
  text: {
    color: 'bg-slate-100 text-slate-700 dark:bg-slate-700 dark:text-slate-300',
    label: 'Text',
    icon: (
      <svg className="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor" aria-hidden="true">
        <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M11 5H6a2 2 0 00-2 2v11a2 2 0 002 2h11a2 2 0 002-2v-5m-1.414-9.414a2 2 0 112.828 2.828L11.828 15H9v-2.828l8.586-8.586z" />
      </svg>
    ),
  },
  number: {
    color: 'bg-amber-100 text-amber-700 dark:bg-amber-900/30 dark:text-amber-300',
    label: '#',
    icon: (
      <svg className="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor" aria-hidden="true">
        <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M7 20l4-16m2 16l4-16M6 9h14M4 15h14" />
      </svg>
    ),
  },
  signature: {
    color: 'bg-emerald-100 text-emerald-700 dark:bg-emerald-900/30 dark:text-emerald-300',
    label: 'Sign',
    icon: (
      <svg className="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor" aria-hidden="true">
        <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M15.232 5.232l3.536 3.536m-2.036-5.036a2.5 2.5 0 113.536 3.536L6.5 21.036H3v-3.572L16.732 3.732z" />
      </svg>
    ),
  },
  date: {
    color: 'bg-cyan-100 text-cyan-700 dark:bg-cyan-900/30 dark:text-cyan-300',
    label: 'Date',
    icon: (
      <svg className="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor" aria-hidden="true">
        <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M8 7V3m8 4V3m-9 8h10M5 21h14a2 2 0 002-2V7a2 2 0 00-2-2H5a2 2 0 00-2 2v12a2 2 0 002 2z" />
      </svg>
    ),
  },
  datetime: {
    color: 'bg-cyan-100 text-cyan-700 dark:bg-cyan-900/30 dark:text-cyan-300',
    label: 'DateTime',
    icon: (
      <svg className="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor" aria-hidden="true">
        <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M12 8v4l3 3m6-3a9 9 0 11-18 0 9 9 0 0118 0z" />
      </svg>
    ),
  },
}

function RequestTypeIcon({ type }: { type: string }) {
  const config = typeConfig[type] ?? {
    color: 'bg-slate-100 text-slate-600 dark:bg-slate-700 dark:text-slate-400',
    label: type,
    icon: (
      <svg className="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor" aria-hidden="true">
        <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M8.228 9c.549-1.165 2.03-2 3.772-2 2.21 0 4 1.343 4 3 0 1.4-1.278 2.575-3.006 2.907-.542.104-.994.54-.994 1.093m0 3h.01M21 12a9 9 0 11-18 0 9 9 0 0118 0z" />
      </svg>
    ),
  }

  return (
    <div className={`flex items-center justify-center w-9 h-9 rounded-lg shrink-0 ${config.color}`} title={config.label}>
      {config.icon}
    </div>
  )
}
