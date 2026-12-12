import { useMemo, useState, type ReactNode } from 'react'
import { DialogContext, type ConfirmOptions, type Dialogs, type PromptOptions } from '../../hooks/useDialogs'
import { ConfirmDialog, PromptDialog } from './Dialog'

type Open =
  | { kind: 'confirm'; options: ConfirmOptions; resolve: (ok: boolean) => void }
  | { kind: 'prompt'; options: PromptOptions; resolve: (value: string | null) => void }

/** Shows one confirm or prompt dialog at a time for `useDialogs()` anywhere below it. */
export default function DialogProvider({ children }: { children: ReactNode }) {
  const [open, setOpen] = useState<Open | null>(null)

  const dialogs = useMemo<Dialogs>(() => ({
    confirm: options => new Promise(resolve => setOpen({ kind: 'confirm', options, resolve })),
    prompt: options => new Promise(resolve => setOpen({ kind: 'prompt', options, resolve })),
  }), [])

  return (
    <DialogContext.Provider value={dialogs}>
      {children}
      {open?.kind === 'confirm' && <ConfirmDialog {...open.options} onDone={ok => { setOpen(null); open.resolve(ok) }} />}
      {open?.kind === 'prompt' && <PromptDialog {...open.options} onDone={value => { setOpen(null); open.resolve(value) }} />}
    </DialogContext.Provider>
  )
}
