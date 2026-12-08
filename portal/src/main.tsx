import { useState } from 'react'
import { createRoot } from 'react-dom/client'
import { QueryClient, QueryClientProvider, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useForm } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import { z } from 'zod'
import createClient from 'openapi-fetch'
import {
  Activity, ArrowDownRight, ArrowRight, ArrowUpRight, BadgeCheck, Banknote, Building2, Calculator,
  Check, ChevronDown, CircleAlert, ClipboardList, Clock3, Database, FileCheck2, FileText,
  Landmark, LogOut, Menu, ScanLine, ShieldCheck, SlidersHorizontal,
} from 'lucide-react'
import { UserManager, WebStorageStateStore } from 'oidc-client-ts'
import type { components, paths } from './contract'
import './style.css'

type Evaluation = components['schemas']['EvaluationResponse']
type Scorecard = components['schemas']['Scorecard']
type Change = components['schemas']['ChangeView']
type Session = { token: string; name: string; roles: string[]; organizations: string[]; subject: string }
const fixtures: Record<string, Session> = {
  'Jamuna operator': { token: 'dev-operator', name: 'Jamuna operator', roles: ['Operator'], organizations: ['JBPLC'], subject: 'operator' },
  'Jamuna designer': { token: 'dev-designer', name: 'Jamuna designer', roles: ['Designer'], organizations: ['JBPLC'], subject: 'maker' },
  'Jamuna approver': { token: 'dev-approver', name: 'Jamuna approver', roles: ['Approver'], organizations: ['JBPLC'], subject: 'checker' },
  'Jamuna auditor': { token: 'dev-auditor', name: 'Jamuna auditor', roles: ['Auditor'], organizations: ['JBPLC'], subject: 'auditor' },
  'Padma operator': { token: 'dev-demo', name: 'Padma operator', roles: ['Operator'], organizations: ['PADMA'], subject: 'demo' },
}
const demoEnabled = import.meta.env.VITE_DEMO === 'true'
const oidc = import.meta.env.VITE_OIDC_AUTHORITY && import.meta.env.VITE_OIDC_CLIENT_ID
  ? new UserManager({
      authority: import.meta.env.VITE_OIDC_AUTHORITY, client_id: import.meta.env.VITE_OIDC_CLIENT_ID,
      redirect_uri: window.location.origin, post_logout_redirect_uri: window.location.origin,
      response_type: 'code', scope: import.meta.env.VITE_OIDC_SCOPE ?? 'openid profile',
      userStore: new WebStorageStateStore({ store: window.sessionStorage }),
    })
  : null
const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
const bdt = (value: number) => new Intl.NumberFormat('en-BD', { maximumFractionDigits: 2 }).format(value)
const label = (value: string) => value.replaceAll('_', ' ').replaceAll(':', ' · ')
const moneyField = z.string().regex(/^(?:\d+(?:\.\d{1,2})?)?$/, 'Enter a nonnegative amount with up to two decimals')
const formSchema = z.object({
  account: z.string().regex(/^\d{1,32}$/, 'Enter a valid numeric account number'),
  emi: moneyField, cards: moneyField, segment: z.string(), fields: z.string(),
})
type Inputs = z.infer<typeof formSchema>
type Client = ReturnType<typeof createClient<paths>>
const choices = [
  { id: 'evaluate', title: 'Evaluate', icon: Calculator, roles: ['Operator'] },
  { id: 'history', title: 'History', icon: Clock3, roles: ['Operator', 'Auditor'] },
  { id: 'scorecard', title: 'Scorecard', icon: SlidersHorizontal, roles: ['Designer', 'Approver', 'Auditor'] },
  { id: 'facts', title: 'Facts and Sources', icon: Database, roles: ['Designer', 'Approver', 'Auditor'] },
  { id: 'changes', title: 'Changes', icon: ClipboardList, roles: ['Designer', 'Approver', 'Auditor'] },
] as const
type Screen = typeof choices[number]['id']

function dataOrThrow<T>(response: { data?: T; error?: unknown; response: Response }): T {
  if (response.response.ok) return response.data as T
  const problem = response.error as { detail?: string; title?: string } | undefined
  throw new Error(problem?.detail ?? problem?.title ?? `Request failed (HTTP ${response.response.status})`)
}
function ErrorNotice({ error }: { error: unknown }) {
  return error instanceof Error ? <div className="notice error" role="alert"><CircleAlert size={16} />{error.message}</div> : null
}

function App({ initial }: { initial: Session }) {
  const [session, setSession] = useState(initial)
  const [org, setOrg] = useState(initial.organizations[0] ?? '')
  const [screen, setScreen] = useState<Screen>('evaluate')
  const [menuOpen, setMenuOpen] = useState(false)
  const available = choices.filter(choice => choice.roles.some(role => session.roles.includes(role)))
  const active = available.find(choice => choice.id === screen) ?? available[0]
  const api = createClient<paths>({ headers: { Authorization: `Bearer ${session.token}` } })

  return <div className="shell">
    <aside className={menuOpen ? 'sidebar sidebar-open' : 'sidebar'}>
      <div className="brand"><div className="brand-icon"><Landmark size={23} strokeWidth={1.7} /></div><div><strong>Jamuna Bank</strong><span>Credit Decisioning</span></div></div>
      <div className="nav-label">WORKSPACE</div>
      <nav aria-label="Workspace">
        {choices.map(choice => {
          const Icon = choice.icon
          const enabled = available.some(entry => entry.id === choice.id)
          return <button key={choice.id} disabled={!enabled} className={active?.id === choice.id ? 'nav-item active' : 'nav-item'}
            aria-current={active?.id === choice.id ? 'page' : undefined}
            onClick={() => { setScreen(choice.id); setMenuOpen(false) }}><Icon size={18} />{choice.title}</button>
        })}
      </nav>
      <div className="sidebar-bottom">
        {demoEnabled && <div className="environment"><span />Development environment</div>}
        <div className="identity"><div className="avatar">{session.name.split(' ').map(part => part[0]).slice(0, 2).join('')}</div><div><strong>{session.name}</strong><small>{session.roles.join(', ')}</small></div>
          {!demoEnabled && <button className="icon-button" title="Sign out" onClick={() => void oidc?.signoutRedirect()}><LogOut size={16} /></button>}</div>
      </div>
    </aside>
    <main>
      <header className="topbar">
        <div className="breadcrumb"><button className="icon-button mobile-menu" aria-label="Toggle navigation" onClick={() => setMenuOpen(!menuOpen)}><Menu size={21} /></button>
          <Landmark size={17} /><span>Credit workspace</span><span className="slash">/</span><strong>{active?.title ?? 'Access'}</strong></div>
        {demoEnabled ? <label className="role-picker"><ShieldCheck size={16} /><select aria-label="Development role" value={session.name} onChange={event => {
          const next = fixtures[event.target.value]
          queryClient.clear()
          setSession(next)
          setOrg(next.organizations[0])
        }}>{Object.keys(fixtures).map(name => <option key={name}>{name}</option>)}</select><ChevronDown size={14} /></label>
          : <label className="role-picker"><Building2 size={16} /><select aria-label="Active organization" value={org} onChange={event => setOrg(event.target.value)}>
            {session.organizations.map(code => <option key={code}>{code}</option>)}</select><ChevronDown size={14} /></label>}
      </header>
      <div className="page" key={`${session.subject}/${org}/${active?.id}`}>
        {active?.id === 'evaluate' && <Evaluate api={api} org={org} />}
        {active?.id === 'history' && <History api={api} org={org} canReplay={session.roles.includes('Auditor')} />}
        {(active?.id === 'scorecard' || active?.id === 'facts') && <Configuration api={api} org={org} facts={active.id === 'facts'} />}
        {active?.id === 'changes' && <Changes api={api} org={org} session={session} />}
        {!active && <div className="panel"><h1>Workspace access</h1><p>Your session has no credit workspace role.</p></div>}
      </div>
    </main>
  </div>
}

function Evaluate({ api, org }: { api: Client; org: string }) {
  const [advanced, setAdvanced] = useState(false)
  const [submitted, setSubmitted] = useState<{ signature: string; id: string }>()
  const { register, handleSubmit, formState: { errors }, reset } = useForm<Inputs>({
    resolver: zodResolver(formSchema), defaultValues: { account: '', emi: '', cards: '', segment: '', fields: '' },
  })
  const evaluate = useMutation({
    mutationFn: async ({ account, emi, cards, segment, fields }: Inputs) => {
      const custom: unknown = fields.trim() ? JSON.parse(fields) : {}
      if (custom === null || typeof custom !== 'object' || Array.isArray(custom)) throw new Error('Organization fields must be a JSON object')
      const extra = { ...custom, ...(segment ? { segment } : {}) }
      const payload = { organizationCode: org, accountNo: account, fields: extra,
        ...(emi ? { aggregate_emi_of_other_bank: emi } : {}),
        ...(cards ? { aggregate_card_limit_of_other_bank: cards } : {}) }
      const signature = JSON.stringify(payload)
      const id = submitted?.signature === signature ? submitted.id : crypto.randomUUID()
      setSubmitted({ signature, id })
      return dataOrThrow(await api.POST('/api/v1/scoring/evaluate', { body: { ...payload, requestId: id } }))
    },
  })
  return <>
    <div className="page-heading"><div><h1>Eligibility check</h1><p>Calculate the maximum loan amount an account is eligible for.</p></div>
      <div className="heading-meta"><span className="live-dot" />{org === 'JBPLC' ? 'Jamuna e-Loan' : 'Padma demo'}</div></div>
    <div className="overview"><div className="overview-icon"><ShieldCheck size={23} /></div><div><strong>Published scorecard</strong><p>Each check uses the active rules for the selected organization.</p></div><span className="currency-tag">BDT</span></div>
    <div className="evaluate-grid">
      <section className="panel form-panel">
        <div className="panel-heading"><div className="section-icon"><ScanLine size={20} /></div><div><h2>Account details</h2><p>Enter the account and available obligations.</p></div></div>
        <form onSubmit={handleSubmit(values => evaluate.mutate(values))}>
          <label>Organization <span className="required">*</span><div className="input-icon"><Building2 size={17} /><input value={org === 'JBPLC' ? 'Jamuna Bank PLC (JBPLC)' : org} readOnly /></div></label>
          <label>Account number <span className="required">*</span><input placeholder="Enter account number" inputMode="numeric" autoComplete="off" {...register('account')} />
            {errors.account && <small className="field-error">{errors.account.message}</small>}</label>
          {org === 'JBPLC' && <div className="field-pair">
            <label>Other-bank EMI<div className="input-icon prefix"><span>৳</span><input placeholder="0" inputMode="decimal" {...register('emi')} /></div>
              {errors.emi && <small className="field-error">{errors.emi.message}</small>}</label>
            <label>Other-bank card limit<div className="input-icon prefix"><span>৳</span><input placeholder="0" inputMode="decimal" {...register('cards')} /></div>
              {errors.cards && <small className="field-error">{errors.cards.message}</small>}</label>
          </div>}
          <button type="button" className="advanced" aria-expanded={advanced} onClick={() => setAdvanced(!advanced)}><SlidersHorizontal size={16} /> Organization fields <ChevronDown size={16} className={advanced ? 'rotate' : ''} /></button>
          {advanced && <div className="advanced-fields">
            {org === 'JBPLC' && <label>Segment<select {...register('segment')}><option value="">Default</option><option value="EMPLOYEE">Employee</option></select></label>}
            <label>Additional fields<textarea rows={3} placeholder='{}' {...register('fields')} /></label>
          </div>}
          <ErrorNotice error={evaluate.error} />
          <div className="form-actions">
            <button className="button primary" disabled={evaluate.isPending}><Calculator size={17} />{evaluate.isPending ? 'Checking eligibility…' : 'Run eligibility check'}<ArrowRight size={16} /></button>
            {demoEnabled && <button type="button" className="button text" onClick={() => {
              reset({ account: '0345512008', emi: org === 'JBPLC' ? '30000' : '', cards: org === 'JBPLC' ? '500000' : '', segment: '', fields: '' })
              evaluate.reset()
              setSubmitted(undefined)
            }}>Use sample</button>}
          </div>
        </form>
      </section>
      <section className="panel result-panel" aria-live="polite">
        <div className="panel-heading"><div className="section-icon"><Activity size={20} /></div><div><h2>Eligibility result</h2><p>Decision and scoring explanation</p></div></div>
        {evaluate.data ? <Result result={evaluate.data} /> : <div className="result-empty">
          <div className="empty-emblem"><Banknote size={35} strokeWidth={1.4} /><span><ArrowDownRight size={13} /></span></div>
          <h3>{evaluate.isPending ? 'Evaluating account' : 'Ready to evaluate'}</h3>
          <p>{evaluate.isPending ? 'Checking the account against the published rules.' : 'Run an eligibility check to see the maximum eligible amount and what drove the decision.'}</p>
        </div>}
      </section>
    </div>
    <footer><ShieldCheck size={15} /> Account details are masked in decision history.</footer>
  </>
}

function Result({ result }: { result: Evaluation | components['schemas']['Evaluation'] }) {
  const positive = (result.eligibleAmount ?? 0) > 0
  const outcome = positive ? 'Eligible' : label(result.status ?? 'Unknown')
  return <div className="result-content">
    <div className={positive ? 'offer eligible' : 'offer'}>
      <span className="status-pill">{positive ? <BadgeCheck size={14} /> : <CircleAlert size={14} />}{outcome}</span>
      <span className="offer-label">Maximum eligible amount</span>
      <strong>৳ {bdt(result.eligibleAmount ?? 0)}</strong>
      {result.limitDriver && <span className="offer-driver">{label(result.limitDriver)}</span>}
    </div>
    <div className="stats"><div><span>Score</span><strong>{result.score ?? '—'}</strong></div><div><span>Grade</span><strong>{result.grade ?? '—'}</strong></div><div><span>Trials</span><strong>{result.trials?.count ?? '—'}</strong></div></div>
    {!!result.missingFacts?.length && <div className="notice"><CircleAlert size={16} />Missing facts: {result.missingFacts.join(', ')}</div>}
    {!!result.reasonCodes?.length && <ul className="reason-list">{result.reasonCodes.map(code => <li key={code}>{label(code)}</li>)}</ul>}
    <details><summary>Scoring breakdown</summary>
      {result.categories?.map(category => <div className="detail-item" key={category.code}><strong>{label(category.code ?? '')}</strong><span>{category.points} / {category.max}{category.cap != null && ` · Cap ৳ ${bdt(category.cap)}`}</span>
        {category.parameters?.map(parameter => <small key={parameter.code}>{label(parameter.code ?? '')} · {parameter.band ?? '—'} · {parameter.points ?? '—'}</small>)}</div>)}
    </details>
    <details><summary>Hard gates</summary>
      {result.gates?.map(gate => <div className="detail-item" key={gate.code}><strong>{label(gate.code ?? '')}</strong><span>{gate.passed == null ? 'Missing' : gate.passed ? 'Passed' : 'Failed'}</span>
        {gate.passed === false && <small>{gate.message}</small>}</div>)}
    </details>
    {'configVersion' in result && <div className="version" title={result.configHash ?? ''}>Snapshot v{result.configVersion} · {result.configHash?.slice(0, 12)}</div>}
  </div>
}

function History({ api, org, canReplay }: { api: Client; org: string; canReplay: boolean }) {
  const [filter, setFilter] = useState('')
  const [account, setAccount] = useState('')
  const [selected, setSelected] = useState<Evaluation>()
  const history = useQuery({
    queryKey: ['history', org, account],
    queryFn: async () => dataOrThrow(await api.GET('/api/v1/scoring/evaluations', { params: { query: { org, account: account || undefined } } })),
  })
  const replay = useMutation({
    mutationFn: async (id: string) => dataOrThrow(await api.POST('/api/v1/scoring/evaluations/{id}/replay', { params: { path: { id }, query: { org } } })),
  })
  return <>
    <div className="page-heading"><div><h1>Evaluation history</h1><p>Review past eligibility decisions and their published snapshots.</p></div></div>
    <section className="panel stack">
      <form className="inline-form" onSubmit={event => { event.preventDefault(); setAccount(filter); setSelected(undefined); replay.reset() }}>
        <label>Account number<input placeholder="Filter by account" value={filter} onChange={event => setFilter(event.target.value)} pattern="[0-9]{1,32}" /></label>
        <button className="button primary">Search</button>
      </form>
      <ErrorNotice error={history.error} />
      {history.isPending && <p>Loading evaluations…</p>}
      {history.data?.length === 0 && <p className="muted">No evaluations found.</p>}
      {!!history.data?.length && <div className="table-wrap"><table><thead><tr><th>Account</th><th>Outcome</th><th>Eligible amount</th><th>Snapshot</th><th>Evaluated</th><th /></tr></thead>
        <tbody>{history.data.map(row => <tr key={row.evaluationId}><td>{row.account}</td><td>{label(row.status ?? '')}</td>
          <td>৳ {bdt(row.eligibleAmount ?? 0)}</td><td>v{row.configVersion}</td><td>{row.evaluatedAt && new Date(row.evaluatedAt).toLocaleString()}</td>
          <td><button className="button text" onClick={() => { setSelected(row); replay.reset() }}>View <ArrowUpRight size={14} /></button></td></tr>)}</tbody>
      </table></div>}
    </section>
    {selected && <section className="panel stack"><div className="panel-heading"><div className="section-icon"><FileText size={19} /></div><div><h2>Decision details</h2><p>{selected.evaluationId}</p></div></div>
      <Result result={selected} />
      {canReplay && selected.evaluationId && <button className="button secondary" disabled={replay.isPending} onClick={() => replay.mutate(selected.evaluationId!)}>Replay saved decision</button>}
      {replay.data && <div className="notice">{replay.data.matches ? 'Replay matches the stored decision.' : 'Replay produced a different decision.'}</div>}
      <ErrorNotice error={replay.error} />
    </section>}
  </>
}

function Configuration({ api, org, facts }: { api: Client; org: string; facts: boolean }) {
  const live = useQuery({ queryKey: ['live', org], queryFn: async () => dataOrThrow(await api.GET('/api/v1/admin/config/live', { params: { query: { org } } })) })
  const card = live.data?.scorecard
  return <>
    <div className="page-heading"><div><h1>{facts ? 'Facts and sources' : 'Published scorecard'}</h1>
      <p>{facts ? 'Review data bindings, dependencies, and source resilience.' : 'Review the active eligibility settings, thresholds, and limits.'}</p></div>
      {live.data && <div className="heading-meta"><span className="live-dot" />Version {live.data.configVersion}</div>}</div>
    <ErrorNotice error={live.error} />
    {live.isPending && <p>Loading configuration…</p>}
    {card && (facts ? <>
      <section className="panel stack"><h2>Fact definitions</h2><div className="table-wrap"><table><thead><tr><th>Fact</th><th>Type</th><th>Binding</th><th>Required</th><th>Sensitive</th></tr></thead>
        <tbody>{card.facts?.map(fact => <tr key={fact.code}><td>{fact.code}</td><td>{fact.type}</td><td>{fact.source ?? (fact.expression ? 'Derived' : 'Request')}</td><td>{fact.required ? 'Yes' : 'No'}</td><td>{fact.sensitive ? 'Yes' : 'No'}</td></tr>)}</tbody>
      </table></div></section>
      <section className="panel stack"><h2>Configured sources</h2><div className="table-wrap"><table><thead><tr><th>Source</th><th>Inputs</th><th>Timeout</th><th>Retries</th><th>Error policy</th></tr></thead>
        <tbody>{card.sources?.map(source => <tr key={source.code}><td>{source.code}</td><td>{Object.values(source.inputs ?? {}).join(', ')}</td><td>{source.timeoutMs} ms</td><td>{source.retries}</td><td>{label(source.onError ?? '')}</td></tr>)}</tbody>
      </table></div></section>
    </> : <>
      <section className="panel stack"><h2>Trial settings</h2><div className="stats"><div><span>Minimum</span><strong>৳ {bdt(card.minAmount ?? 0)}</strong></div>
        <div><span>Maximum</span><strong>৳ {bdt(card.maxAmount ?? 0)}</strong></div><div><span>Step</span><strong>৳ {bdt(card.step ?? 0)}</strong></div></div></section>
      <section className="panel stack"><h2>Grade limits</h2><div className="table-wrap"><table><thead><tr><th>Grade</th><th>Score range</th><th>Limit</th><th>Decision</th></tr></thead>
        <tbody>{card.grades?.map(grade => <tr key={grade.code}><td>{grade.code}</td><td>{grade.min}–{grade.max}</td><td>{grade.limit == null ? '—' : `৳ ${bdt(grade.limit)}`}</td><td>{label(grade.decision ?? '')}</td></tr>)}</tbody>
      </table></div></section>
      <section className="panel stack"><h2>Rules and bands</h2>
        {card.gates?.map(gate => <div className="detail-item" key={gate.code}><strong>{label(gate.code ?? '')}</strong><span>{gate.action}</span><small>{gate.message}</small></div>)}
        {card.categories?.map(category => <details key={category.code}><summary>{label(category.code ?? '')} · {category.max} points</summary>
          {category.rules?.map(rule => <div className="detail-item" key={rule.below}><strong>Below {rule.below}</strong><span>{label(rule.action ?? '')}{rule.cap != null && ` · ৳ ${bdt(rule.cap)}`}</span><small>{rule.message}</small></div>)}
          {category.parameters?.map(parameter => <div className="detail-item" key={parameter.code}><strong>{label(parameter.code ?? '')}</strong><span>{parameter.evaluator}</span>
            {parameter.bands?.map(band => <small key={band.code}>{band.code} · {band.value ?? `[${band.min ?? '−∞'}, ${band.max ?? '+∞'})`} · {band.points} points</small>)}</div>)}
        </details>)}
      </section>
    </>)}
  </>
}

function Changes({ api, org, session }: { api: Client; org: string; session: Session }) {
  const client = useQueryClient()
  const designer = session.roles.includes('Designer')
  const approver = session.roles.includes('Approver')
  const auditor = session.roles.includes('Auditor')
  const [selected, setSelected] = useState<Change>()
  const [draftJson, setDraftJson] = useState('')
  const [note, setNote] = useState('')
  const [sample, setSample] = useState('0345512008')
  const [message, setMessage] = useState('')
  const changes = useQuery({ queryKey: ['changes', org], queryFn: async () => dataOrThrow(await api.GET('/api/v1/admin/changes', { params: { query: { org } } })) })
  const audit = useQuery({ queryKey: ['audit', org], enabled: auditor, queryFn: async () => dataOrThrow(await api.GET('/api/v1/admin/audit', { params: { query: { org } } })) })
  function select(change: Change) {
    setSelected(change)
    setDraftJson(JSON.stringify(change.scorecard, null, 2))
    setMessage('')
    setNote('')
  }
  const command = useMutation({
    mutationFn: async (action: 'create' | 'save' | 'validate' | 'submit' | 'approve' | 'reject') => {
      const query = { org }
      if (action === 'create') return dataOrThrow(await api.POST('/api/v1/admin/changes', { params: { query }, body: {} }))
      if (!selected?.id) throw new Error('Select a change')
      const params = { query, path: { id: selected.id } }
      switch (action) {
        case 'save': return dataOrThrow(await api.PUT('/api/v1/admin/changes/{id}', { params, body: { scorecard: JSON.parse(draftJson) as Scorecard } }))
        case 'validate': dataOrThrow(await api.POST('/api/v1/admin/changes/{id}/validate', { params })); return undefined
        case 'submit': return dataOrThrow(await api.POST('/api/v1/admin/changes/{id}/submit', { params }))
        case 'approve': return dataOrThrow(await api.POST('/api/v1/admin/changes/{id}/approve', { params, body: { note } }))
        case 'reject': return dataOrThrow(await api.POST('/api/v1/admin/changes/{id}/reject', { params, body: { note } }))
      }
    },
    onSuccess: (change, action) => {
      if (change) select(change)
      setMessage(action === 'validate' ? 'Saved draft passed validation.' : 'Change updated.')
      void client.invalidateQueries({ queryKey: ['changes', org] })
      void client.invalidateQueries({ queryKey: ['live', org] })
      void client.invalidateQueries({ queryKey: ['audit', org] })
    },
    onMutate: () => setMessage(''),
  })
  const simulate = useMutation({
    mutationFn: async (changeId: string | undefined) => dataOrThrow(await api.POST('/api/v1/admin/simulate', { body: {
      changeId, request: { organizationCode: org, requestId: crypto.randomUUID(), accountNo: sample,
        ...(org === 'JBPLC' ? { aggregate_emi_of_other_bank: '30000', aggregate_card_limit_of_other_bank: '500000' } : {}) },
    } })),
  })
  const editable = designer && selected?.state === 'DRAFT' && selected.maker === session.subject
  const dirty = !!selected && draftJson !== JSON.stringify(selected.scorecard, null, 2)
  const reviewable = approver && selected?.state === 'PENDING_APPROVAL' && selected.maker !== session.subject
  return <>
    <div className="page-heading"><div><h1>Configuration changes</h1><p>Draft, test, and review updates before publishing a scorecard.</p></div>
      {designer && <button className="button primary" disabled={command.isPending || changes.data?.some(change => change.state === 'DRAFT' || change.state === 'PENDING_APPROVAL')} onClick={() => command.mutate('create')}>Create draft</button>}</div>
    <section className="panel stack"><h2>Change requests</h2><ErrorNotice error={changes.error} />
      {changes.data?.length === 0 && <p className="muted">No change requests.</p>}
      {changes.data?.map(change => <button className={selected?.id === change.id ? 'list-row selected' : 'list-row'} key={change.id} onClick={() => { select(change); command.reset(); simulate.reset() }}>
        <FileCheck2 size={17} /><span>{label(change.state ?? '')} · base v{change.baseVersion}</span><small>{change.maker}</small><ArrowRight size={16} /></button>)}
    </section>
    <ErrorNotice error={command.error} />
    {message && <div className="notice"><Check size={16} />{message}</div>}
    {selected && <section className="panel stack"><h2>{label(selected.state ?? '')}</h2>
      <label>Scorecard JSON<textarea className="code" value={draftJson} rows={17} readOnly={!editable} onChange={event => setDraftJson(event.target.value)} /></label>
      {editable && <div className="form-actions">
        <button className="button secondary" disabled={command.isPending || !dirty} onClick={() => command.mutate('save')}>Save draft</button>
        <button className="button secondary" disabled={command.isPending || dirty} onClick={() => command.mutate('validate')}>Validate</button>
        <button className="button primary" disabled={command.isPending || dirty} onClick={() => command.mutate('submit')}>Submit for approval</button>
      </div>}
      {reviewable && <><label>Review note<input value={note} maxLength={1000} onChange={event => setNote(event.target.value)} /></label><div className="form-actions">
        <button className="button primary" disabled={command.isPending} onClick={() => command.mutate('approve')}>Approve and publish</button>
        <button className="button secondary" disabled={command.isPending || !note.trim()} onClick={() => command.mutate('reject')}>Reject</button></div></>}
      {selected.note && <p>{selected.note}</p>}
    </section>}
    {designer && <section className="panel stack"><h2>Simulate eligibility</h2><div className="inline-form">
      <label>Sample account<input value={sample} inputMode="numeric" onChange={event => setSample(event.target.value)} /></label>
      <button className="button secondary" disabled={simulate.isPending || !/^\d{1,32}$/.test(sample)} onClick={() => simulate.mutate(undefined)}>Simulate live</button>
      {editable && <button className="button secondary" disabled={simulate.isPending || dirty || !/^\d{1,32}$/.test(sample)} onClick={() => simulate.mutate(selected?.id)}>Simulate draft</button>}
    </div><ErrorNotice error={simulate.error} />{simulate.data && <Result result={simulate.data} />}</section>}
    {auditor && <section className="panel stack"><h2>Audit trail</h2><ErrorNotice error={audit.error} />
      {audit.data?.length === 0 && <p className="muted">No audit entries.</p>}
      {audit.data?.map((entry, index) => <div className="detail-item" key={index}><strong>{entry.action} · {entry.actor}</strong>
        <span>{entry.at && new Date(entry.at).toLocaleString()}</span><small>{entry.changeId}{entry.version && ` · Version ${entry.version}`}{entry.note && ` · ${entry.note}`}</small></div>)}
    </section>}
  </>
}

const root = createRoot(document.getElementById('root')!)
function render(session: Session) {
  root.render(<QueryClientProvider client={queryClient}><App initial={session} /></QueryClientProvider>)
}
const strings = (value: unknown): string[] => Array.isArray(value) ? value.filter((item): item is string => typeof item === 'string')
  : typeof value === 'string' ? [value] : []
async function start() {
  if (demoEnabled) { render(fixtures['Jamuna operator']); return }
  if (!oidc) { root.render(<main className="login"><h1>Credit Decisioning</h1><p>Sign-in configuration is required.</p></main>); return }
  if (new URLSearchParams(window.location.search).has('state')) {
    await oidc.signinRedirectCallback()
    window.history.replaceState(null, '', '/')
  }
  const user = await oidc.getUser()
  if (!user || user.expired) {
    root.render(<main className="login"><Landmark /><h1>Credit Decisioning</h1><button className="button primary" onClick={() => void oidc.signinRedirect()}>Sign in</button></main>)
    return
  }
  const token = user.access_token
  const encoded = token.split('.')[1]?.replaceAll('-', '+').replaceAll('_', '/')
  const claims = encoded ? JSON.parse(new TextDecoder().decode(Uint8Array.from(atob(encoded), char => char.charCodeAt(0)))) : {}
  render({ token, name: user.profile.name ?? user.profile.sub, subject: user.profile.sub,
    roles: strings(claims.role), organizations: strings(claims.organization) })
}
void start().catch(() => root.render(<main className="login"><h1>Credit Decisioning</h1><p>Unable to start your session.</p>
  {oidc && <button className="button primary" onClick={() => void oidc.signinRedirect()}>Sign in again</button>}</main>))
