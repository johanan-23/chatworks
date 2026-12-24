import { useEffect, useRef, useState, type ReactNode } from "react";
import { send } from "../lib/bridge";
import { dataDestination, providerInfo, providers, usesApiKey } from "../lib/providers";
import type { State } from "../lib/store";
import type { Settings } from "../lib/types";
import { ArrowLeft } from "./Icons";

export function Toggle({ label, help, checked, onChange }: { label: string; help?: string; checked: boolean; onChange: (v: boolean) => void }) {
  return (
    <label className="relative flex items-start gap-3 py-2.5">
      <span className="min-w-0 flex-1">
        <span className="block text-sm font-medium">{label}</span>
        {help && <span className="mt-0.5 block text-xs text-muted">{help}</span>}
      </span>
      <input type="checkbox" role="switch" className="peer sr-only" checked={checked} onChange={(e) => onChange(e.target.checked)} />
      <span aria-hidden className={`relative mt-0.5 h-5 w-9 shrink-0 rounded-full transition-colors peer-focus-visible:outline peer-focus-visible:outline-2 peer-focus-visible:outline-offset-2 peer-focus-visible:outline-accent ${checked ? "bg-accent" : "bg-faint/50"}`}>
        <span className={`absolute left-0 top-[2px] h-4 w-4 rounded-full bg-white shadow transition-transform ${checked ? "translate-x-[18px]" : "translate-x-[2px]"}`} />
      </span>
    </label>
  );
}

function Section({ title, children }: { title: string; children: ReactNode }) {
  return (
    <section>
      <h3 className="mb-1.5 text-sm font-semibold">{title}</h3>
      {children}
    </section>
  );
}

export function SettingsPanel({ s, onClose }: { s: State; onClose: () => void }) {
  const set = (p: Partial<Settings>) => send({ type: "settings.set", settings: p });
  const provider = providerInfo(s.auth.provider);
  const key = usesApiKey(provider.id);
  const [instr, setInstr] = useState(s.settings.customInstructions);
  const back = useRef<HTMLButtonElement>(null);
  const saveInstr = () => { if (instr !== s.settings.customInstructions) set({ customInstructions: instr }); };
  const done = () => { saveInstr(); onClose(); };
  const doneRef = useRef(done); doneRef.current = done;
  useEffect(() => {
    back.current?.focus();
    const k = (e: KeyboardEvent) => { if (e.key === "Escape") doneRef.current(); };
    window.addEventListener("keydown", k);
    return () => window.removeEventListener("keydown", k);
  }, []);
  return (
    <div className="absolute inset-0 z-30 flex flex-col bg-paper" role="dialog" aria-modal="true" aria-label="Settings">
      <div className="flex h-12 shrink-0 items-center gap-1 px-2">
        <button ref={back} className="icon-btn" title="Back (Esc)" aria-label="Back to chat" onClick={done}><ArrowLeft size={18} /></button>
        <h2 className="font-semibold">Settings</h2>
      </div>
      <div className="flex-1 overflow-y-auto px-4 pb-6 pt-2">
        <div className="mx-auto max-w-[560px] space-y-7">
          {s.auth.signedIn && (
            <Section title="Account">
              {s.demo ? <p className="text-sm text-muted">Offline demo</p> : (
                <div className="space-y-2">
                  <select aria-label="AI provider" className="field text-sm" value={provider.id} disabled={s.busy || s.auth.busy}
                    onChange={(e) => send({ type: "auth.select", provider: e.target.value })}>
                    {providers.map((p) => <option key={p.id} value={p.id}>{p.label}</option>)}
                  </select>
                  <div className="flex items-center justify-between gap-2">
                    <span className="min-w-0 truncate text-sm text-muted">{s.auth.hint}</span>
                    <button className="btn btn-ghost shrink-0" disabled={s.busy || s.auth.busy} onClick={() => send({ type: "auth.signOut", provider: provider.id })}>
                      {key ? "Remove API key" : provider.id === "chatgpt" ? "Sign out" : "Disconnect"}
                    </button>
                  </div>
                  {s.auth.error && <p role="alert" className="text-sm text-bad">{s.auth.error}</p>}
                  <p className="text-xs text-muted">Messages, model context and attachments go to {dataDestination(provider.id)}. Switching provider starts a new chat.</p>
                </div>
              )}
            </Section>
          )}
          <Section title="Your instructions">
            <label htmlFor="instr" className="text-xs text-muted">ChatWorks follows these in every chat.</label>
            <textarea id="instr" className="field mt-1.5 min-h-[84px] resize-y text-sm" placeholder="Use ISO metric hole sizes. Give features descriptive names." value={instr}
              onChange={(e) => setInstr(e.target.value)} onBlur={saveInstr} />
          </Section>
          <Section title="Appearance">
            <div className="grid grid-cols-3 gap-1 rounded-xl bg-sunk p-1" role="radiogroup" aria-label="Appearance">
              {(["system", "light", "dark"] as const).map((t) => (
                <button key={t} role="radio" aria-checked={s.settings.theme === t}
                  className={`truncate rounded-lg px-1 py-1.5 text-sm ${s.settings.theme === t ? "bg-surface font-medium shadow-sm" : "text-muted hover:text-ink"}`}
                  onClick={() => set({ theme: t })}>
                  {t === "system" ? "Automatic" : t === "light" ? "Light" : "Dark"}
                </button>
              ))}
            </div>
            {!s.demo && <div className="mt-1">
              <Toggle label="Dark SOLIDWORKS" help="Turns on the dark theme for SOLIDWORKS itself: ribbon, feature tree and menus."
                checked={!!s.swTheme.swDark} onChange={(v) => send({ type: "sw.dark", on: v })} />
            </div>}
          </Section>
          <Section title="Working with your model">
            <div className="divide-y divide-line">
              <Toggle label="Share the open document" help="Send the feature tree and selection with each message."
                checked={s.settings.autoContext} onChange={(v) => set({ autoContext: v })} />
              <Toggle label="Ask before destructive actions" help="Confirm before deleting, overwriting files or closing with unsaved changes."
                checked={s.settings.confirmDestructive} onChange={(v) => set({ confirmDestructive: v })} />
              <Toggle label="Allow direct API calls" help="Advanced. Lets ChatWorks call any SOLIDWORKS API member. It asks before every call."
                checked={s.settings.allowAdvancedApi} onChange={(v) => set({ allowAdvancedApi: v })} />
              <Toggle label="Allow other apps" help="Lets Claude Code and other MCP apps on this PC read and edit open models. You chat in those apps."
                checked={s.settings.allowExternalClients ?? true} onChange={(v) => set({ allowExternalClients: v })} />
            </div>
          </Section>
          <Section title="Keyboard shortcuts">
            <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1 text-xs text-muted">
              {[["Enter", "Send"], ["Shift+Enter", "New line"], ["Esc", "Stop the reply"], ["Up arrow", "Edit your last message"], ["Ctrl+N", "New chat"], ["Ctrl+K", "Chats"]].map(([k, v]) => (
                <div key={k} className="contents"><dt className="text-ink">{k}</dt><dd>{v}</dd></div>
              ))}
            </dl>
          </Section>
          <p className="text-xs text-faint">ChatWorks {s.version}. Chats are stored on this PC.</p>
        </div>
      </div>
    </div>
  );
}
