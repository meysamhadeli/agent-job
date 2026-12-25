import { useEffect, useRef, useState, type FormEvent } from 'react';
import { api } from '../api';
import { errorMessage } from '../format';
import { CloseIcon } from '../icons';
import type { AssistantMessage } from '../types';

interface Props {
  workspaceId?: string | null;
  listingId?: string | null;
  onClose: () => void;
}

export default function AssistantDialog({ workspaceId, listingId, onClose }: Props) {
  const [messages, setMessages] = useState<AssistantMessage[]>([]);
  const [input, setInput] = useState('');
  const [sending, setSending] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const listRef = useRef<HTMLDivElement | null>(null);

  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if (event.key === 'Escape') onClose();
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [onClose]);

  useEffect(() => {
    listRef.current?.scrollTo({ top: listRef.current.scrollHeight });
  }, [messages]);

  async function send(event?: FormEvent, preset?: string) {
    event?.preventDefault();
    const text = (preset ?? input).trim();
    if (!text || sending) return;
    setSending(true);
    setError(null);
    const history = [...messages];
    setMessages([...history, { role: 'user', content: text }]);
    setInput('');
    try {
      const result = await api.assistantChat({
        message: text,
        history,
        workspaceId: workspaceId ?? undefined,
        listingId: listingId ?? undefined,
      });
      setMessages((current) => [...current, { role: 'assistant', content: result.reply }]);
    } catch (caught) {
      setError(errorMessage(caught));
    } finally {
      setSending(false);
    }
  }

  return (
    <div
      className="dialog-backdrop"
      onMouseDown={(event) => {
        if (event.target === event.currentTarget) onClose();
      }}
    >
      <div className="dialog dialog-wide" role="dialog" aria-modal="true" aria-labelledby="assistant-dialog-title">
        <header className="dialog-head">
          <div>
            <h2 id="assistant-dialog-title">AI assistant</h2>
            <p>
              {listingId
                ? 'Uses your candidate facts, CV, workspace brief, and this listing.'
                : 'Uses your candidate facts, CV, and workspace brief.'}
            </p>
          </div>
          <button type="button" className="icon-btn" onClick={onClose} aria-label="Close">
            <CloseIcon />
          </button>
        </header>

        <div className="dialog-body assistant-body">
          <div className="assistant-quick">
            {[
              'How well does this role fit me?',
              'Draft a short application message for this role.',
              'What should I highlight in my CV for this role?',
              'What questions should I ask the recruiter?',
            ].map((prompt) => (
              <button
                key={prompt}
                type="button"
                className="btn subtle small"
                disabled={sending}
                onClick={() => void send(undefined, prompt)}
              >
                {prompt}
              </button>
            ))}
          </div>

          <div className="assistant-messages" ref={listRef}>
            {messages.length === 0 && (
              <p className="section-note">Ask about fit, application strategy, messages, or interview preparation.</p>
            )}
            {messages.map((message, index) => (
              <div key={index} className={`assistant-message role-${message.role}`}>
                <span className="assistant-role">{message.role === 'user' ? 'You' : 'Assistant'}</span>
                <div className="assistant-content">{message.content}</div>
              </div>
            ))}
            {sending && <p className="section-note">Thinking…</p>}
          </div>

          {error && <p className="form-error" role="alert">{error}</p>}

          <form className="assistant-input-row" onSubmit={(event) => void send(event)}>
            <input
              value={input}
              onChange={(event) => setInput(event.target.value)}
              placeholder="Ask the assistant…"
              disabled={sending}
            />
            <button type="submit" className="btn primary small" disabled={sending || !input.trim()}>
              {sending ? 'Sending…' : 'Send'}
            </button>
          </form>
        </div>
      </div>
    </div>
  );
}
