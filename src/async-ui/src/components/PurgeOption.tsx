import type { ReactNode } from 'react'

/** "Also delete the stored data": the box in the delete panels, with what that deletes once ticked. */
export default function PurgeOption({ checked, onChange, label, children }: {
  checked: boolean
  onChange: (checked: boolean) => void
  label: ReactNode
  /** What is deleted (shown when ticked). */
  children: ReactNode
}) {
  return (
    <div className="purge-option">
      <label className="checkbox">
        <input type="checkbox" checked={checked} onChange={e => onChange(e.target.checked)} />
        {label}
      </label>
      {checked && <p className="small-text">{children} <strong>This cannot be undone.</strong></p>}
    </div>
  )
}
