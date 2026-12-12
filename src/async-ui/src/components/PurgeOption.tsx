import type { ReactNode } from 'react'

/**
 * "Also delete the stored data" in the delete dialogs: once ticked it says what goes and asks for the name to be typed;
 * `ready` tells the dialog whether its button may work.
 */
export default function PurgeOption({ checked, onChange, label, name, typed, onTyped, children }: {
  checked: boolean
  onChange: (checked: boolean) => void
  label: ReactNode
  /** What has to be typed (the folder's or user's name). */
  name: string
  typed: string
  onTyped: (typed: string) => void
  /** What is deleted (shown when ticked). */
  children: ReactNode
}) {
  return (
    <div className="purge-option">
      <label className="checkbox">
        <input type="checkbox" checked={checked} onChange={e => onChange(e.target.checked)} />
        {label}
      </label>
      {checked && (
        <>
          <p className="small-text">{children} <strong>This cannot be undone.</strong></p>
          <label>Type <strong>{name}</strong> to confirm
            <input value={typed} onChange={e => onTyped(e.target.value)} autoFocus autoComplete="off" spellCheck={false} />
          </label>
        </>
      )}
    </div>
  )
}

