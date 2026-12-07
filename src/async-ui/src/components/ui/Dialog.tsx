import { useEffect, useRef, useState, type ReactNode } from 'react'
import type { ConfirmOptions, PromptOptions } from '../../hooks/useDialogs'

interface DialogProps {
  title: string
  children?: ReactNode
  /** The confirming button(s), after Cancel. */
  actions: ReactNode
  onSubmit: () => void
  onClose: () => void
}

/** A modal dialog (the native <dialog>: focus stays inside, Escape and a click beside it cancel). */
export function Dialog({ title, children, actions, onSubmit, onClose }: DialogProps) {
  const ref = useRef<HTMLDialogElement>(null)
  useEffect(() => {
    const dialog = ref.current
    dialog?.showModal()
    return () => dialog?.close()
  }, [])

  return (
    <dialog ref={ref} className="dialog" aria-label={title}
      onCancel={e => { e.preventDefault(); onClose() }}
      onClick={e => { if (e.target === ref.current) onClose() }}>
      <form onSubmit={e => { e.preventDefault(); onSubmit() }}>
        <h2>{title}</h2>
        {children}
        <div className="dialog-actions">
          <button type="button" className="secondary" onClick={onClose}>Cancel</button>
          {actions}
        </div>
      </form>
    </dialog>
  )
}

/** Asks before an action; with `typeToConfirm` the button waits until that text is typed. */
export function ConfirmDialog({ title, message, confirmLabel, danger, typeToConfirm, onDone }: ConfirmOptions & { onDone: (ok: boolean) => void }) {
  const [typed, setTyped] = useState('')
  const ready = typeToConfirm === undefined || typed.trim() === typeToConfirm
  return (
    <Dialog title={title} onSubmit={() => ready && onDone(true)} onClose={() => onDone(false)}
      actions={<button type="submit" className={danger ? 'danger' : undefined} disabled={!ready} autoFocus={typeToConfirm === undefined}>{confirmLabel}</button>}>
      {message && <div className="dialog-message">{message}</div>}
      {typeToConfirm !== undefined && (
        <label>Type <strong>{typeToConfirm}</strong> to confirm
          <input value={typed} onChange={e => setTyped(e.target.value)} autoFocus autoComplete="off" spellCheck={false} />
        </label>
      )}
    </Dialog>
  )
}

/** Asks for one value; `validate` keeps the button waiting with a message under the field. Passwords are never shown. */
export function PromptDialog({ title, message, label, initial = '', placeholder, type = 'text', validate, confirmLabel = 'Save', onDone }:
  PromptOptions & { onDone: (value: string | null) => void }) {
  const [value, setValue] = useState(initial)
  const [touched, setTouched] = useState(false)
  const problem = validate?.(value) ?? null
  return (
    <Dialog title={title} onSubmit={() => { setTouched(true); if (!problem) onDone(value) }} onClose={() => onDone(null)}
      actions={<button type="submit">{confirmLabel}</button>}>
      {message && <div className="dialog-message">{message}</div>}
      <label>{label}
        <input type={type} value={value} placeholder={placeholder} autoFocus spellCheck={false}
          autoComplete={type === 'password' ? 'new-password' : 'off'} inputMode={type === 'number' ? 'decimal' : undefined}
          onChange={e => { setValue(e.target.value); setTouched(true) }} />
        {touched && problem && <span className="error-msg">{problem}</span>}
      </label>
    </Dialog>
  )
}
