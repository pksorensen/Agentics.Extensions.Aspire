import { Fragment, useCallback, useEffect, useId, useRef, useState, type KeyboardEvent, type ReactNode } from 'react';

// The assistant: a chat in the bottom-right corner, through the portal's own registration (role
// chat). The browser talks to /assistant on the portal's own server, which adds the key; see
// vite.config.ts. Answers stream in as they come. The conversation lives in this tab only.

type Message = { role: 'user' | 'assistant'; content: string };
type Info = { role: string; geography: string[] };

const SUGGESTIONS = ['What can I build on this platform?', 'Which models can my project use?', 'How is my token usage counted?'];

// Country codes the platform names in ai-platform-geography, summed up the way people say it.
const EU = new Set('AT BE BG CY CZ DE DK EE ES FI FR GR HR HU IE IT LT LU LV MT NL PL PT RO SE SI SK'.split(' '));
export function boundaryOf(geography: string[]): string | null {
  if (geography.length === 0) return null;
  if (geography.every((g) => EU.has(g.toUpperCase()) || g.toUpperCase() === 'EU')) return 'EU';
  return geography.join(', ');
}

export function Assistant({ name, platform }: { name: string; platform: string }) {
  const [open, setOpen] = useState(false);
  const [messages, setMessages] = useState<Message[]>([]);
  const [draft, setDraft] = useState('');
  const [busy, setBusy] = useState(false);
  const [waiting, setWaiting] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [info, setInfo] = useState<Info | null>(null);
  const panel = useRef<HTMLDivElement>(null);
  const opener = useRef<HTMLButtonElement>(null);
  const input = useRef<HTMLTextAreaElement>(null);
  const log = useRef<HTMLDivElement>(null);
  const abort = useRef<AbortController | null>(null);
  const titleId = useId();
  const panelId = useId();

  useEffect(() => {
    if (!open || info) return;
    fetch('/assistant')
      .then((r) => (r.ok ? r.json() : null))
      .then((b: Info | null) => b && setInfo({ role: b.role || 'chat', geography: Array.isArray(b.geography) ? b.geography : [] }))
      .catch(() => undefined);
  }, [open, info]);

  // Opening puts focus in the box; closing gives it back to the button, once the button is shown.
  const wasOpen = useRef(false);
  useEffect(() => {
    if (open) input.current?.focus();
    else if (wasOpen.current) opener.current?.focus();
    wasOpen.current = open;
  }, [open]);

  useEffect(() => {
    if (!busy && open) input.current?.focus();
  }, [busy, open]);

  useEffect(() => {
    log.current?.scrollTo({ top: log.current.scrollHeight });
  }, [messages, waiting, error]);

  useEffect(() => () => abort.current?.abort(), []);

  const close = useCallback(() => setOpen(false), []);

  const ask = useCallback(
    async (history: Message[]) => {
      setBusy(true);
      setWaiting(true);
      setError(null);
      setMessages(history);
      const controller = new AbortController();
      abort.current = controller;
      let answer = '';
      const show = (text: string) => setMessages([...history, { role: 'assistant', content: text }]);
      try {
        const res = await fetch('/assistant', {
          method: 'POST',
          headers: { 'content-type': 'application/json' },
          body: JSON.stringify({ messages: history }),
          signal: controller.signal,
        });
        const type = res.headers.get('content-type') ?? '';
        if (!res.ok || !res.body) {
          const body = type.includes('json') ? await res.json().catch(() => null) : null;
          throw new Error(body?.error?.message ?? `The assistant answered HTTP ${res.status}.`);
        }
        if (type.includes('text/event-stream')) {
          const reader = res.body.pipeThrough(new TextDecoderStream()).getReader();
          let buffer = '';
          for (;;) {
            const { value, done } = await reader.read();
            if (done) break;
            buffer += value;
            const events = buffer.split('\n\n');
            buffer = events.pop() ?? '';
            for (const event of events) {
              for (const line of event.split('\n')) {
                if (!line.startsWith('data:')) continue;
                const data = line.slice(5).trim();
                if (data === '[DONE]') continue;
                const chunk = JSON.parse(data);
                if (chunk.error) throw new Error(chunk.error.message ?? 'The platform stopped answering.');
                const delta = chunk.choices?.[0]?.delta?.content;
                if (typeof delta === 'string' && delta) {
                  answer += delta;
                  setWaiting(false);
                  show(answer);
                }
              }
            }
          }
        } else {
          const body = await res.json();
          answer = body.choices?.[0]?.message?.content ?? '';
          show(answer);
        }
        if (!answer.trim()) throw new Error('The assistant sent an empty answer.');
      } catch (e) {
        if (controller.signal.aborted) return;
        setMessages(history);
        setError(e instanceof Error ? e.message : String(e));
      } finally {
        if (abort.current === controller) abort.current = null;
        setBusy(false);
        setWaiting(false);
      }
    },
    [],
  );

  const send = (text: string) => {
    const q = text.trim();
    if (!q || busy) return;
    setDraft('');
    void ask([...messages, { role: 'user', content: q }]);
  };

  const onKey = (e: KeyboardEvent<HTMLTextAreaElement>) => {
    if (e.key === 'Enter' && !e.shiftKey && !e.nativeEvent.isComposing) {
      e.preventDefault();
      send(draft);
    }
  };

  // Focus stays in the panel while it is open: Tab from the last control goes to the first.
  const onPanelKey = (e: KeyboardEvent<HTMLDivElement>) => {
    if (e.key === 'Escape') {
      e.stopPropagation();
      close();
      return;
    }
    if (e.key !== 'Tab' || !panel.current) return;
    const items = Array.from(
      panel.current.querySelectorAll<HTMLElement>('button:not([disabled]), textarea:not([disabled]), a[href], [tabindex]:not([tabindex="-1"])'),
    );
    if (items.length === 0) return;
    const first = items[0];
    const last = items[items.length - 1];
    if (e.shiftKey && document.activeElement === first) {
      e.preventDefault();
      last.focus();
    } else if (!e.shiftKey && document.activeElement === last) {
      e.preventDefault();
      first.focus();
    }
  };

  const boundary = info ? boundaryOf(info.geography) : null;
  const footnote = ['Via role ' + (info?.role ?? 'chat'), boundary, 'the key stays on the server'].filter(Boolean).join(' · ');
  const lastUser = [...messages].reverse().find((m) => m.role === 'user');

  return (
    <>
      <button
        ref={opener}
        type="button"
        className="assistant-fab"
        aria-label={open ? `Close the ${name}` : `Open the ${name}`}
        aria-expanded={open}
        aria-controls={panelId}
        hidden={open}
        onClick={() => setOpen(true)}
        data-assistant="open"
      >
        <ChatIcon />
      </button>
      {open && (
        <div
          ref={panel}
          id={panelId}
          className="assistant-panel"
          role="dialog"
          aria-modal="true"
          aria-labelledby={titleId}
          onKeyDown={onPanelKey}
          data-assistant="panel"
        >
          <header className="assistant-head">
            <span className="assistant-avatar" aria-hidden="true">
              <ChatIcon />
            </span>
            <h2 id={titleId}>{name}</h2>
            {messages.length > 0 && (
              <button
                type="button"
                className="assistant-text-button"
                onClick={() => {
                  abort.current?.abort();
                  setMessages([]);
                  setError(null);
                  input.current?.focus();
                }}
              >
                New chat
              </button>
            )}
            <button type="button" className="assistant-icon-button" aria-label={`Close the ${name}`} onClick={close} data-assistant="close">
              <CloseIcon />
            </button>
          </header>

          <div className="assistant-log" ref={log} role="log" aria-live="polite" aria-relevant="additions text" aria-busy={busy}>
            {messages.length === 0 && !error ? (
              <div className="assistant-empty">
                <div className="assistant-intro">
                  <span className="assistant-intro-mark" aria-hidden="true">
                    <ChatIcon />
                  </span>
                  <p className="assistant-intro-title">Hi, I'm the {name}</p>
                  <p className="assistant-hello">I answer questions about {platform}: what you can build, its models and your token usage.</p>
                </div>
                <p className="assistant-try">Try one of these</p>
                <ul className="assistant-suggestions">
                  {SUGGESTIONS.map((s) => (
                    <li key={s}>
                      <button type="button" onClick={() => send(s)} data-assistant="suggestion">
                        {s}
                      </button>
                    </li>
                  ))}
                </ul>
              </div>
            ) : (
              messages.map((m, i) => (
                <div key={i} className={`assistant-msg ${m.role}`} data-role={m.role}>
                  <span className="visually-hidden">{m.role === 'user' ? 'You:' : `${name}:`}</span>
                  {m.role === 'assistant' ? <Markdown text={m.content} /> : <p>{m.content}</p>}
                </div>
              ))
            )}
            {waiting && (
              <div className="assistant-msg assistant typing" aria-label={`${name} is writing`}>
                <span />
                <span />
                <span />
              </div>
            )}
            {error && (
              <div className="assistant-error" role="alert" data-assistant="error">
                <p>The assistant did not answer. {error}</p>
                {lastUser && (
                  <button type="button" className="assistant-text-button" onClick={() => void ask(messages)}>
                    Try again
                  </button>
                )}
              </div>
            )}
          </div>

          <form
            className="assistant-compose"
            onSubmit={(e) => {
              e.preventDefault();
              send(draft);
            }}
          >
            <textarea
              ref={input}
              rows={1}
              value={draft}
              disabled={busy}
              onChange={(e) => setDraft(e.target.value)}
              onKeyDown={onKey}
              placeholder={busy ? 'Answering…' : 'Ask a question'}
              aria-label={`Message the ${name}`}
              data-assistant="input"
            />
            <button type="submit" className="assistant-send" disabled={busy || !draft.trim()} aria-label="Send" data-assistant="send">
              <SendIcon />
            </button>
          </form>
          <p className="assistant-foot" data-assistant="footnote">
            {footnote}
          </p>
        </div>
      )}
    </>
  );
}

// ---- light Markdown, rendered as elements (never as HTML) -----------------------------------------
// Paragraphs, "- " bullets, **bold** and `code`. Anything else is shown as typed.

function inline(text: string): ReactNode[] {
  const out: ReactNode[] = [];
  const re = /(\*\*[^*]+\*\*|`[^`]+`)/g;
  let at = 0;
  for (const m of text.matchAll(re)) {
    if (m.index! > at) out.push(text.slice(at, m.index));
    const t = m[0];
    out.push(t.startsWith('**') ? <strong key={m.index}>{t.slice(2, -2)}</strong> : <code key={m.index}>{t.slice(1, -1)}</code>);
    at = m.index! + t.length;
  }
  if (at < text.length) out.push(text.slice(at));
  return out;
}

export function Markdown({ text }: { text: string }) {
  const blocks = text.replace(/\r\n/g, '\n').split(/\n{2,}/);
  return (
    <>
      {blocks.map((block, i) => {
        const lines = block.split('\n').filter((l) => l.trim());
        if (lines.length > 0 && lines.every((l) => /^\s*[-*] /.test(l))) {
          return (
            <ul key={i}>
              {lines.map((l, j) => (
                <li key={j}>{inline(l.replace(/^\s*[-*] /, ''))}</li>
              ))}
            </ul>
          );
        }
        return (
          <p key={i}>
            {lines.map((l, j) => (
              <Fragment key={j}>
                {j > 0 && <br />}
                {inline(l)}
              </Fragment>
            ))}
          </p>
        );
      })}
    </>
  );
}

// ---- icons, drawn here -----------------------------------------------------------------------------

function ChatIcon() {
  return (
    <svg viewBox="0 0 24 24" width="24" height="24" aria-hidden="true" focusable="false">
      <path
        d="M4.5 5.5h15a1.5 1.5 0 0 1 1.5 1.5v8.5a1.5 1.5 0 0 1-1.5 1.5H10l-4.2 3.3a.5.5 0 0 1-.8-.4V17h-.5A1.5 1.5 0 0 1 3 15.5V7a1.5 1.5 0 0 1 1.5-1.5Z"
        fill="none"
        stroke="currentColor"
        strokeWidth="1.6"
        strokeLinejoin="round"
      />
      <path d="M8 10h8M8 13h5" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" />
    </svg>
  );
}

function CloseIcon() {
  return (
    <svg viewBox="0 0 24 24" width="20" height="20" aria-hidden="true" focusable="false">
      <path d="M6 6l12 12M18 6 6 18" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" />
    </svg>
  );
}

function SendIcon() {
  return (
    <svg viewBox="0 0 24 24" width="20" height="20" aria-hidden="true" focusable="false">
      <path d="M12 19V5M6 11l6-6 6 6" fill="none" stroke="currentColor" strokeWidth="1.9" strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  );
}
