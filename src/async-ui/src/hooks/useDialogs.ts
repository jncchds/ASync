import { createContext, useContext, type ReactNode } from 'react'

export interface ConfirmOptions {
  title: string
  message?: ReactNode
  /** The confirming button's label ("Remove", "Reclaim"). */
  confirmLabel: string
  /** A red confirming button, for what cannot be undone. */
  danger?: boolean
  /** The text to type before the button works (a folder's or user's name), for destructive actions. */
  typeToConfirm?: string
}

export interface PromptOptions {
  title: string
  message?: ReactNode
  label: string
  initial?: string
  placeholder?: string
  type?: 'text' | 'number' | 'password'
  /** An error for the typed value (shown under the field; the button waits), or null when it is fine. */
  validate?: (value: string) => string | null
  confirmLabel?: string
}

export interface Dialogs {
  /** Resolves true when confirmed, false when cancelled. */
  confirm: (options: ConfirmOptions) => Promise<boolean>
  /** Resolves with the typed value (not trimmed), or null when cancelled. */
  prompt: (options: PromptOptions) => Promise<string | null>
}

export const DialogContext = createContext<Dialogs | null>(null)

/** The page's in-page confirm and prompt dialogs (see DialogProvider). */
export function useDialogs(): Dialogs {
  const dialogs = useContext(DialogContext)
  if (!dialogs) throw new Error('useDialogs needs a DialogProvider.')
  return dialogs
}
