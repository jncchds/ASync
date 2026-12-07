import { useState, type ReactNode } from 'react'
import { useAction } from '../hooks/useAction'
import { ErrorMessage } from './ui/Feedback'

export type FieldValue = string | number | boolean

export interface SettingsField {
  key: string
  label: string
  kind?: 'text' | 'password' | 'number' | 'checkbox' | 'textarea' | 'email' | 'url'
  required?: boolean
  placeholder?: string
  hint?: string
  /** Write-only on the server: empty while editing = keep the stored value. */
  secret?: boolean
}

export interface SettingsType<T extends string> { type: T; label: string; blurb: string }

/** What a connection test found: shown under the fields; `fill` sets fields that are still empty (an SFTP server's key). */
export interface TestOutcome { ok: boolean; message: ReactNode; fill?: Record<string, string> }

interface Props<T extends string> {
  title: string
  /** The types to choose from (only when adding). */
  types: SettingsType<T>[]
  fields: Record<T, SettingsField[]>
  defaults: Record<T, Record<string, FieldValue>>
  /** Editing: its type, name, stored settings (secrets as null) and which secrets are stored. */
  existing?: { type: T; name: string; settings: Record<string, unknown>; secretsSet: string[] }
  namePlaceholder: string
  /** Under the type picker (what is not offered, and why). */
  note?: (type: T) => ReactNode
  /** More fields after the type's own (a "Shared" or "Send alerts here" box). */
  children?: ReactNode
  testLabel: string
  onTest: (settings: { type: T } & Record<string, FieldValue | null>) => Promise<TestOutcome>
  onSave: (name: string, settings: { type: T } & Record<string, FieldValue | null>) => Promise<unknown>
  onCancel: () => void
}

/**
 * Adds or edits something configured by type (a storage back-end, an alert channel): the type cards, its fields, a "stored"
 * placeholder for secrets kept on the server, a test before saving, and save.
 */
export default function SettingsForm<T extends string>(props: Props<T>) {
  const { title, types, fields, defaults, existing, namePlaceholder, note, children, testLabel, onTest, onSave, onCancel } = props
  const [type, setType] = useState<T>(existing?.type ?? types[0].type)
  const [name, setName] = useState(existing?.name ?? '')
  const [values, setValues] = useState<Record<string, FieldValue>>(() => existing
    ? Object.fromEntries(Object.entries({ ...defaults[existing.type], ...existing.settings })
      .filter(([k]) => k !== 'type').map(([k, v]) => [k, (v ?? '') as FieldValue]))
    : defaults[type])
  const [test, setTest] = useState<TestOutcome | null>(null)
  const action = useAction()

  const chooseType = (t: T) => {
    setType(t)
    setValues(defaults[t])
    setTest(null)
  }

  const set = (key: string, value: FieldValue) => {
    setValues(v => ({ ...v, [key]: value }))
    setTest(null)
  }

  /** Empty strings become null, so the server keeps stored secrets and optional fields stay unset. */
  const settings = () => ({
    type,
    ...Object.fromEntries(Object.entries(values).map(([k, v]) => [k, typeof v === 'string' && v.trim() === '' ? null : v])),
  })

  const runTest = () => action.run(async () => {
    const outcome = await onTest(settings())
    setTest(outcome)
    const fill = Object.entries(outcome.fill ?? {}).filter(([k]) => !values[k])
    if (fill.length > 0) setValues(v => ({ ...v, ...Object.fromEntries(fill) }))
  }, { fallback: 'The test could not run.' })

  const save = (e: React.FormEvent) => {
    e.preventDefault()
    void action.run(() => onSave(name.trim(), settings()), { fallback: 'Could not save.' })
  }

  return (
    <form className="card section" onSubmit={save}>
      <div className="header">
        <h2>{title}</h2>
        <button type="button" className="secondary small" onClick={onCancel}>Cancel</button>
      </div>

      {!existing && (
        <div className="type-picker">
          {types.map(t => (
            <button type="button" key={t.type} className={`choice${t.type === type ? ' selected' : ''}`} onClick={() => chooseType(t.type)}>
              <strong>{t.label}</strong>
              <span className="muted">{t.blurb}</span>
            </button>
          ))}
        </div>
      )}
      {note?.(type)}

      <label>
        Name
        <input value={name} onChange={e => setName(e.target.value)} required maxLength={100} placeholder={namePlaceholder} />
      </label>

      <div className="form-row">
        {fields[type].map(f => {
          const stored = f.secret && existing?.secretsSet.some(s => s.toLowerCase() === f.key.toLowerCase())
          const placeholder = stored ? '•••••• stored — leave empty to keep' : f.placeholder
          const value = values[f.key] ?? ''
          if (f.kind === 'checkbox')
            return (
              <label key={f.key} className="checkbox full">
                <input type="checkbox" checked={Boolean(value)} onChange={e => set(f.key, e.target.checked)} /> {f.label}
              </label>
            )
          return (
            <label key={f.key} className={f.kind === 'textarea' ? 'full' : undefined}>
              {f.label}
              {f.kind === 'textarea'
                ? <textarea rows={4} value={String(value)} placeholder={placeholder} onChange={e => set(f.key, e.target.value)} />
                : <input
                    type={f.kind ?? 'text'}
                    value={String(value)}
                    placeholder={placeholder}
                    required={f.required && !stored}
                    autoComplete={f.kind === 'password' ? 'new-password' : 'off'}
                    onChange={e => set(f.key, f.kind === 'number' ? Number(e.target.value) : e.target.value)} />}
              {f.hint && <span className="hint">{f.hint}</span>}
            </label>
          )
        })}
      </div>

      {children}

      {test && <p className={test.ok ? 'success-msg' : 'error-msg'}>{test.message}</p>}
      <ErrorMessage error={action.error} />

      <div className="actions">
        <button type="button" className="secondary" disabled={action.busy} onClick={() => void runTest()}>{testLabel}</button>
        <button type="submit" disabled={action.busy}>{existing ? 'Save' : 'Add'}</button>
      </div>
    </form>
  )
}
