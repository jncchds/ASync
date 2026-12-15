import { useEffect, useRef, useState, type ReactNode } from 'react'
import { createPortal } from 'react-dom'
import type { ConfirmOptions, PromptOptions } from '../../hooks/useDialogs'

interface DialogProps {
  title: string
  /** A line under the title (what a form edits and cannot change). */
  sub?: ReactNode
  /** The large forms: folder, folder device, storage, alert channel, add device. */
  wide?: boolean
  /** A picker over a form (a folder on a device, albums, what to ignore): wide and of a fixed height, so only its list scrolls. */
  picker?: boolean
  children?: ReactNode
  /** The confirming button(s), after Cancel. Without them the dialog only shows something, and Cancel reads Close. */
  actions?: ReactNode
  /** A button at the left of the footer (a connection test). */
  extra?: ReactNode
  /** Cancel's label when there are actions; null leaves it out (a dialog whose only way out is its action, such as Done). */
  cancelLabel?: string | null
  onSubmit?: () => void
  onClose: () => void
}

/**
 * The one place forms open: a modal dialog (the native <dialog>: focus stays inside, Escape cancels) with Cancel at the
 * right of the footer, next to the primary button. Rendered into <body>, so a picker can open over a form's dialog: its
 * submit and Escape stop at its own dialog (React events would otherwise bubble on into the form under it).
 */
export function Dialog({ title, sub, wide, picker, children, actions, extra, cancelLabel = 'Cancel', onSubmit, onClose }: DialogProps) {
  const ref = useRef<HTMLDialogElement>(null)
  useEffect(() => {
    const dialog = ref.current
    dialog?.showModal()
    return () => dialog?.close()
  }, [])

  const large = wide || picker
  return createPortal(
    <dialog ref={ref} className={`dialog${large ? ' wide' : ''}${picker ? ' picker' : ''}`} aria-label={title}
      onCancel={e => { e.preventDefault(); e.stopPropagation(); onClose() }}
      // A click beside a large form would lose what was typed: only small dialogs close that way.
      onClick={e => { e.stopPropagation(); if (!large && e.target === ref.current) onClose() }}>
      <form onSubmit={e => { e.preventDefault(); e.stopPropagation(); onSubmit?.() }}>
        <h2>{title}</h2>
        {sub && <p className="dialog-sub">{sub}</p>}
        {children}
        <div className="dialog-actions">
          {extra && <span className="left">{extra}</span>}
          {cancelLabel !== null && <button type="button" className="secondary" onClick={onClose}>{actions ? cancelLabel : 'Close'}</button>}
          {actions}
        </div>
      </form>
    </dialog>,
    document.body,
  )
}

/** Asks before an action. */
export function ConfirmDialog({ title, message, confirmLabel, danger, onDone }: ConfirmOptions & { onDone: (ok: boolean) => void }) {
  return (
    <Dialog title={title} onSubmit={() => onDone(true)} onClose={() => onDone(false)}
      actions={<button type="submit" className={danger ? 'danger' : undefined} autoFocus>{confirmLabel}</button>}>
      {message && <div className="dialog-message">{message}</div>}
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
