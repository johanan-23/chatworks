import { USAGE_URL, dataDestination, providerInfo, providers, usesApiKey } from "../lib/providers";
import { useEffect, useRef, useState } from "react";
import { send } from "../lib/bridge";
import type { State } from "../lib/store";
import { Chevron, Gear, Spark } from "./Icons";

const BLURB: Record<string, string> = {
  chatgpt: "Use the plan you already pay for",
  "claude-code": "Use Claude Code on this PC",
};

/** First screen without an account: pick how to connect, then straight into the chat. */
export function SignIn({ s, expand, onSettings }: { s: State; expand: boolean; onSettings: () => void }) {
  const [open, setOpen] = useState<string | null>(expand || s.auth.busy || s.auth.error || s.auth.remembered ? s.auth.provider ?? null : null);
  const pick = (id: string) => {
    if (s.auth.busy) return;
    if (open === id) { setOpen(null); return; }
    if (id !== s.auth.provider) send({ type: "auth.select", provider: id });
    setOpen(id);
  };
  const row = (p: (typeof providers)[number]) => {
    const active = open === p.id;
    return (
      <li key={p.id} className={active ? "bg-sunk" : ""}>
        <button className="flex w-full items-center gap-3 px-3.5 py-3 text-left hover:bg-ink/[0.04] disabled:opacity-50" aria-expanded={active} disabled={!!s.auth.busy && !active} onClick={() => pick(p.id)}>
          <span className="min-w-0 flex-1">
            <span className="block text-sm font-medium">{p.label}</span>
            {BLURB[p.id] && <span className="block text-xs text-muted">{BLURB[p.id]}</span>}
          </span>
          <Chevron size={15} className={`shrink-0 text-faint transition-transform ${active ? "rotate-90" : ""}`} />
        </button>
        {active && s.auth.provider === p.id && (
          <div className="px-3.5 pb-3.5">
            {usesApiKey(p.id) ? <ApiKeyForm key={p.id} s={s} /> : <AccountForm s={s} />}
            <p className="mt-3 text-xs text-muted">Messages, model context and attachments go to {dataDestination(p.id)}.</p>
          </div>
        )}
      </li>
    );
  };
  const list = "divide-y divide-line overflow-hidden rounded-2xl border border-line";
  return (
    <main className="flex h-full flex-col">
      <div className="flex h-12 shrink-0 items-center justify-end px-2">
        <button className="icon-btn" title="Settings" aria-label="Settings" onClick={onSettings}><Gear size={18} /></button>
      </div>
      <div className="flex-1 overflow-y-auto px-4 pb-8">
        <div className="mx-auto flex min-h-full max-w-[400px] flex-col justify-center">
          <Spark size={36} />
          <h1 className="mt-4 font-display text-xl font-semibold">Chat with your SOLIDWORKS model</h1>
          <p className="mt-1.5 text-muted">Describe a part, ask about a design or request a change. Connect an AI account to start.</p>
          <ul className={`mt-6 ${list}`}>{providers.filter((p) => !usesApiKey(p.id)).map(row)}</ul>
          <h2 className="mb-2 mt-5 text-sm text-muted">Or use an API key</h2>
          <ul className={list}>{providers.filter((p) => usesApiKey(p.id)).map(row)}</ul>
        </div>
      </div>
    </main>
  );
}

/** Sign-in for providers that use an account instead of an API key. */
export function AccountForm({ s }: { s: State }) {
  const chatgpt = s.auth.provider === "chatgpt";
  const busy = !!s.auth.busy;
  const signIn = (key = "") => send({ type: "auth.signIn", key, provider: s.auth.provider });
  return (
    <div className="space-y-2.5">
      <p className="text-sm text-muted">
        {chatgpt
          ? "Use your ChatGPT plan in ChatWorks. Sign in with your browser; eligible requests count toward your plan or credits. ChatWorks itself is free."
          : "ChatWorks runs the Claude Code program installed on this PC with the account it is signed in to. If needed, Claude Code opens its own sign-in page. ChatWorks never sees your Claude sign-in."}
      </p>
      {s.auth.error && <p className="text-sm text-bad" role="alert">{s.auth.error}</p>}
      {busy ? (
        <div className="flex items-center justify-between gap-2 text-sm text-muted" role="status">
          <span>Waiting for sign-in. Finish in your browser if a page opened.</span>
          <button className="btn btn-ghost" onClick={() => send({ type: "auth.cancel" })}>Cancel</button>
        </div>
      ) : chatgpt ? <>
        <button className="btn w-full border border-white/15 bg-black py-2.5 text-white hover:opacity-90" data-oai-siwc-button="" onClick={() => signIn()}>Continue with ChatGPT</button>
        {s.auth.remembered && <div className="flex items-center justify-between gap-2 text-xs text-muted">
          <span className="min-w-0 truncate">Last used: {s.auth.remembered}</span>
          <button className="shrink-0 text-accent underline underline-offset-2" onClick={() => signIn("new")}>Use a different account</button>
        </div>}
      </> : <>
        <button className="btn btn-primary w-full py-2" onClick={() => signIn()}>Connect Claude Code</button>
        <div className="flex justify-between gap-2 text-xs">
          <button className="text-accent underline underline-offset-2" onClick={() => send({ type: "link.open", url: providerInfo("claude-code").url })}>Get Claude Code</button>
          <button className="text-accent underline underline-offset-2" title="Only used when Claude Code is not signed in yet" onClick={() => signIn("console")}>Sign in with Anthropic Console</button>
        </div>
      </>}
    </div>
  );
}

export function ChatGptWelcome({ onClose }: { onClose: () => void }) {
  const ok = useRef<HTMLButtonElement>(null);
  useEffect(() => ok.current?.focus(), []);
  return (
    <div className="absolute inset-0 z-50 flex items-center justify-center bg-black/30 p-4" role="dialog" aria-modal="true" aria-labelledby="welcome-title"
      onKeyDown={(e) => { if (e.key === "Escape") { e.stopPropagation(); onClose(); } }}>
      <div className="w-full max-w-[340px] space-y-3 rounded-2xl bg-surface p-5 shadow-2xl">
        <h2 id="welcome-title" className="font-semibold">You're using your ChatGPT plan</h2>
        <p className="text-sm text-muted">Eligible requests in ChatWorks use your ChatGPT plan. You can manage usage in ChatGPT settings.</p>
        <div className="flex justify-end gap-1.5">
          <button className="btn btn-ghost" onClick={() => send({ type: "link.open", url: USAGE_URL })}>Manage usage</button>
          <button ref={ok} className="btn btn-primary" onClick={onClose}>Got it</button>
        </div>
      </div>
    </div>
  );
}

export function ApiKeyForm({ s }: { s: State }) {
  const [key, setKey] = useState("");
  const busy = !!s.auth.busy;
  const provider = providerInfo(s.auth.provider);
  return (
        <form
          className="space-y-2.5"
          onSubmit={(e) => { e.preventDefault(); if (key.trim()) send({ type: "auth.signIn", key, provider: provider.id }); }}
        >
          <label htmlFor="key" className="block text-sm font-medium">{provider.label} API key</label>
          <input
            id="key" type="password" autoComplete="off" spellCheck={false} placeholder={provider.hint} className="field font-mono text-sm"
            value={key} onChange={(e) => setKey(e.target.value)} disabled={busy}
            aria-invalid={!!s.auth.error} aria-describedby="key-help"
          />
          {s.auth.error && <p className="text-sm text-bad" role="alert">{s.auth.error}</p>}
          <button className="btn btn-primary w-full py-2" disabled={busy || !key.trim()}>
            {busy ? "Checking key…" : "Save API key"}
          </button>
          <p id="key-help" className="pt-1 text-sm text-muted">
            Create a key in the{" "}
            <a className="text-accent underline underline-offset-2" href={provider.url}
               onClick={(e) => { e.preventDefault(); send({ type: "link.open", url: provider.url }); }}>
              {provider.label} dashboard
            </a>. Usage is billed to that account.
          </p>
        </form>
  );
}

const SUGGESTIONS: Record<string, { label: string; prompt: string }[]> = {
  none: [
    { label: "Mounting plate", prompt: "Make a 100 x 60 x 20 mm plate with a 10 mm centre hole and 3 mm corner fillets." },
    { label: "Flanged bushing", prompt: "Model a flanged bushing: 20 mm bore, 30 mm OD, 25 mm long, with a 50 mm x 5 mm flange." },
    { label: "L-bracket", prompt: "Create an L-bracket from 4 mm plate, 60 x 40 x 30 mm, with two 6.6 mm holes in each leg." },
    { label: "Explain a workflow", prompt: "What's the cleanest way to model a part with a repeating pattern of slots around a circle?" },
  ],
  part: [
    { label: "Describe this part", prompt: "Describe this part: its main features, overall size and mass." },
    { label: "Make a drawing", prompt: "Create a 3-view drawing of this part with model dimensions." },
    { label: "Edit the selection", prompt: "Add a 2 mm fillet to the selected edges." },
    { label: "Check for problems", prompt: "Check the feature tree for rebuild errors and suggest fixes." },
  ],
  assembly: [
    { label: "List components", prompt: "List the components in this assembly with their files." },
    { label: "Check interference", prompt: "Run an interference check and tell me which parts collide." },
    { label: "Mate selection", prompt: "Make the two selected faces coincident." },
    { label: "Assembly drawing", prompt: "Create a drawing of this assembly with a BOM table." },
  ],
  drawing: [
    { label: "Add dimensions", prompt: "Insert the model dimensions into all views." },
    { label: "Section view", prompt: "Add a horizontal section view through the front view." },
    { label: "Title note", prompt: "Add a note with the material and general tolerances in the bottom-left corner." },
    { label: "Export PDF", prompt: "Export this drawing as a PDF next to the drawing file." },
  ],
};

export function EmptyState({ s }: { s: State }) {
  const kind = s.context.docType && SUGGESTIONS[s.context.docType] ? s.context.docType : "none";
  return (
    <div className="flex-1 overflow-y-auto px-4">
      <div className="mx-auto flex min-h-full max-w-[520px] flex-col items-center justify-center py-6 text-center">
        <Spark size={36} />
        <h1 className="mt-4 text-balance font-display text-xl font-semibold">{s.context.doc ? "What should we change?" : "What are we designing?"}</h1>
        <div className="mt-5 flex flex-wrap justify-center gap-2">
          {SUGGESTIONS[kind].map((x) => (
            <button key={x.label} title={x.prompt} className="rounded-full border border-line px-3.5 py-1.5 text-sm text-muted transition-colors hover:bg-ink/[0.05] hover:text-ink"
              onClick={() => window.dispatchEvent(new CustomEvent("composer-fill", { detail: x.prompt }))}>
              {x.label}
            </button>
          ))}
        </div>
      </div>
    </div>
  );
}
