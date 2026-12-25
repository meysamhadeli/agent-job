interface Props {
  note?: string | null;
  pending?: boolean;
  onResume: () => void;
  title?: string;
}

/**
 * Shown when an application run paused for the user (CAPTCHA, sign-in, or another manual
 * step). Explains what to do in the open Chrome window and offers a single Resume action.
 */
export default function AttentionBanner({ note, pending = false, onResume, title }: Props) {
  const message = (note ?? '').trim() || 'Complete the required step in the automation browser window, then resume.';
  return (
    <div className="attention-banner" role="alert">
      <div className="attention-body">
        <strong>{title ?? 'Action needed in the automation browser window'}</strong>
        <p>{message}</p>
      </div>
      <button type="button" className="btn primary small" disabled={pending} onClick={onResume}>
        {pending ? 'Resuming…' : 'I finished — Resume'}
      </button>
    </div>
  );
}
