/** A save answered 409: the folder changed meanwhile, so the form starts again from the latest version. */
export default function ConflictNotice({ onReload }: { onReload: () => void }) {
  return (
    <p className="error-msg" role="alert">
      The folder was changed meanwhile. <button type="button" className="secondary small" onClick={onReload}>Reload</button> and
      apply your change again.
    </p>
  )
}
