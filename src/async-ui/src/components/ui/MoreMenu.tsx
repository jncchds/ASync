import { useEffect, useLayoutEffect, useRef, useState } from 'react'

interface MenuItem {
  label: string
  onClick: () => void
  /** Destructive: red, after a divider, always last. */
  danger?: boolean
  disabled?: boolean
  title?: string
}

/**
 * A card's or row's "⋯": the actions that are not used every day. The menu is fixed to the viewport beside its button,
 * so no scrolling frame (a table on a phone) clips it; scrolling, resizing, Escape or a click elsewhere closes it.
 */
export function MoreMenu({ items, label = 'More' }: { items: (MenuItem | false | null | undefined)[]; label?: string }) {
  const shown = items.filter((i): i is MenuItem => !!i)
  const [open, setOpen] = useState(false)
  const [place, setPlace] = useState<{ top?: number; bottom?: number; right: number } | null>(null)
  const button = useRef<HTMLButtonElement>(null)
  const menu = useRef<HTMLDivElement>(null)

  useLayoutEffect(() => {
    if (!open || !button.current) return
    const r = button.current.getBoundingClientRect()
    const right = Math.max(8, window.innerWidth - r.right)
    // Open upwards when the lower half of the screen has no room.
    setPlace(r.bottom > window.innerHeight * 0.6 ? { bottom: window.innerHeight - r.top + 4, right } : { top: r.bottom + 4, right })
  }, [open])

  useEffect(() => {
    if (!open) return
    const close = () => setOpen(false)
    const outside = (e: MouseEvent) => {
      if (!menu.current?.contains(e.target as Node) && !button.current?.contains(e.target as Node)) close()
    }
    const key = (e: KeyboardEvent) => { if (e.key === 'Escape') { e.stopPropagation(); close(); button.current?.focus() } }
    document.addEventListener('mousedown', outside)
    document.addEventListener('keydown', key, true)
    window.addEventListener('scroll', close, true)
    window.addEventListener('resize', close)
    return () => {
      document.removeEventListener('mousedown', outside)
      document.removeEventListener('keydown', key, true)
      window.removeEventListener('scroll', close, true)
      window.removeEventListener('resize', close)
    }
  }, [open])

  useEffect(() => { if (open && place) menu.current?.querySelector('button')?.focus() }, [open, place])

  if (shown.length === 0) return null
  const firstDanger = shown.findIndex(i => i.danger)
  return (
    <>
      <button ref={button} type="button" className={`secondary small${open ? ' active' : ''}`} title={label} aria-label={label}
        aria-haspopup="menu" aria-expanded={open} onClick={() => { setPlace(null); setOpen(o => !o) }}>⋯</button>
      {open && (
        <div ref={menu} className="menu" role="menu" style={place ?? { visibility: 'hidden' }}>
          {shown.map((item, i) => (
            <span key={item.label} className="menu-entry">
              {i === firstDanger && i > 0 && <hr />}
              <button type="button" role="menuitem" className={item.danger ? 'danger-item' : undefined} disabled={item.disabled} title={item.title}
                onClick={() => { setOpen(false); item.onClick() }}>{item.label}</button>
            </span>
          ))}
        </div>
      )}
    </>
  )
}
