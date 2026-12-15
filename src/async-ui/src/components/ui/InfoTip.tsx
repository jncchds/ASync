import { useId, useRef, type KeyboardEvent, type MouseEvent, type ReactNode } from 'react'

interface Props {
  /** The explanation shown when the ⓘ is pressed. */
  children: ReactNode
  /** What a screen reader calls the ⓘ. */
  label?: string
}

/**
 * A small ⓘ beside a label, legend, heading or checkbox: pressing it shows the explanation in a popover. Explanations live
 * here instead of under every field, so forms stay short; what needs doing (a problem, a missing setting) stays visible text.
 *
 * The popover is in the top layer (over dialogs, never clipped, never scrolling: the text wraps and shows whole), placed
 * under the ⓘ and kept inside the window. The ⓘ is a span, not a <button>: inside a <label> a button would become the
 * label's control; its click is cancelled so the label does not focus its field either.
 */
export function InfoTip({ children, label = 'More information' }: Props) {
  const id = useId()
  const pop = useRef<HTMLSpanElement>(null)
  const anchor = useRef<HTMLSpanElement>(null)
  // A press on the ⓘ while it is open first closes it by light dismiss: that press must not open it again.
  const closedAt = useRef(0)

  const place = () => {
    const p = pop.current, a = anchor.current
    if (!p || !a) return
    const r = a.getBoundingClientRect()
    const margin = 8
    const width = p.offsetWidth
    const left = Math.min(Math.max(margin, r.left + r.width / 2 - 24), window.innerWidth - width - margin)
    const below = r.bottom + 6
    const top = below + p.offsetHeight > window.innerHeight - margin ? Math.max(margin, r.top - 6 - p.offsetHeight) : below
    p.style.left = `${left}px`
    p.style.top = `${top}px`
  }

  const toggle = (e: MouseEvent | KeyboardEvent) => {
    e.preventDefault()
    e.stopPropagation()
    const p = pop.current
    if (!p) return
    if (p.matches(':popover-open')) { p.hidePopover(); return }
    if (Date.now() - closedAt.current < 250) return
    p.showPopover()
    place()
  }

  return (
    <>
      <span ref={anchor} className="info-tip" role="button" tabIndex={0} aria-label={label} aria-controls={id} title={label}
        onClick={toggle} onKeyDown={e => { if (e.key === 'Enter' || e.key === ' ') toggle(e) }}>
        <svg viewBox="0 0 24 24" width="15" height="15" aria-hidden="true">
          <path fill="currentColor" d="M11,9H13V7H11M12,20C7.59,20 4,16.41 4,12C4,7.59 7.59,4 12,4C16.41,4 20,7.59 20,12C20,16.41 16.41,20 12,20M12,2A10,10 0 0,0 2,12A10,10 0 0,0 12,22A10,10 0 0,0 22,12A10,10 0 0,0 12,2M11,17H13V11H11V17Z" />
        </svg>
      </span>
      <span ref={pop} id={id} popover="auto" className="info-pop" role="tooltip" onClick={e => e.preventDefault()}
        onToggle={e => { if ((e.nativeEvent as ToggleEvent).newState === 'closed') closedAt.current = Date.now() }}>
        {children}
      </span>
    </>
  )
}
