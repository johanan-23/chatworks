import { useEffect, useRef, useState } from "react";
import { send } from "../lib/bridge";
import { providerInfo } from "../lib/providers";
import { fmtTokens, type State } from "../lib/store";
import { Check, Chevron } from "./Icons";
import { EFFORT_NAMES, EffortSlider, fitEffort } from "./EffortSlider";

/** Model picker in the composer. Opens upwards and spans the composer, so it fits a narrow pane. */
export function ModelMenu({ s, onSettings }: { s: State; onSettings: () => void }) {
  const [open, setOpen] = useState(false);
  const [q, setQ] = useState("");
  const trigger = useRef<HTMLButtonElement>(null);
  const menu = useRef<HTMLDivElement>(null);
  const models = s.models.length ? s.models : [{ id: s.settings.model }];
  const name = (m: (typeof models)[number]) => m.display_name ?? m.displayName ?? m.id;
  const current = models.find((m) => m.id === s.settings.model);
  const shown = models.filter((m) => `${name(m)} ${m.id}`.toLowerCase().includes(q.trim().toLowerCase()));
  const effort = current?.efforts?.length ? fitEffort(current.efforts, s.settings.effort) : null;
  const u = s.usage.last;
  const tokens = (u?.input_tokens ?? 0) + (u?.cache_read_input_tokens ?? 0) + (u?.cache_creation_input_tokens ?? 0);

  const close = (refocus = true) => { setOpen(false); setQ(""); if (refocus) trigger.current?.focus(); };
  useEffect(() => { if (s.busy) setOpen(false); }, [s.busy]);
  useEffect(() => {
    if (!open) return;
    const first = menu.current?.querySelector<HTMLElement>("input[type=search]") ?? menu.current?.querySelector<HTMLElement>("[aria-checked=true]");
    first?.focus();
    const down = (e: PointerEvent) => { const t = e.target as Node; if (!menu.current?.contains(t) && !trigger.current?.contains(t)) close(false); };
    const key = (e: KeyboardEvent) => {
      if (e.key === "Escape") { e.stopPropagation(); close(); return; }
      if ((e.key !== "ArrowDown" && e.key !== "ArrowUp") || (e.target as HTMLElement).matches("input[type=range]")) return;
      const items = Array.from(menu.current?.querySelectorAll<HTMLElement>("[role=radio]") ?? []);
      if (!items.length) return;
      e.preventDefault();
      const i = items.indexOf(document.activeElement as HTMLElement);
      items[(i + (e.key === "ArrowDown" ? 1 : i < 0 ? 0 : -1) + items.length) % items.length].focus();
    };
    window.addEventListener("pointerdown", down); window.addEventListener("keydown", key, true);
    return () => { window.removeEventListener("pointerdown", down); window.removeEventListener("keydown", key, true); };
  }, [open]);

  return <>
    <button ref={trigger} className="flex h-8 min-w-0 items-center gap-1 rounded-lg px-2 text-sm text-muted hover:bg-ink/[0.05] hover:text-ink disabled:opacity-50"
      disabled={s.busy} aria-haspopup="dialog" aria-expanded={open} aria-label={`Model: ${current ? name(current) : s.settings.model}`} onClick={() => (open ? close() : setOpen(true))}>
      <span className="truncate">{current ? name(current) : s.settings.model}</span>
      {effort && <span className="shrink-0 text-faint">{EFFORT_NAMES[effort]}</span>}
      <Chevron size={13} className="shrink-0 rotate-90" />
    </button>
    {open && (
      <div ref={menu} role="dialog" aria-label="Choose a model" className="pop-in absolute bottom-[calc(100%-44px)] right-0 z-20 flex max-h-[min(400px,60vh)] w-[min(300px,100%)] flex-col rounded-2xl border border-line bg-surface p-1.5 shadow-xl">
        {models.length > 8 && <input type="search" className="field mb-1 shrink-0 py-1.5 text-sm" placeholder="Search models" aria-label="Search models" value={q} onChange={(e) => setQ(e.target.value)} />}
        <div className="min-h-0 flex-1 overflow-y-auto" role="radiogroup" aria-label="Model">
          {shown.map((m) => (
            <button key={m.id} role="radio" aria-checked={m.id === s.settings.model} className="flex w-full items-center gap-2 rounded-lg px-2.5 py-2 text-left text-sm hover:bg-ink/[0.05]"
              onClick={() => { send({ type: "settings.set", settings: { model: m.id } }); close(); }}>
              <span className="min-w-0 flex-1 break-words">{name(m)}</span>
              {m.id === s.settings.model && <Check size={15} className="shrink-0 text-accent" />}
            </button>
          ))}
          {shown.length === 0 && <p className="px-2.5 py-3 text-sm text-muted">No models match.</p>}
        </div>
        <div className="mt-1 shrink-0 border-t border-line px-2.5 pt-0.5">
          {!!current?.efforts?.length && <EffortSlider key={current.id} levels={current.efforts} saved={s.settings.effort} />}
          {!s.demo && (
            <div className="flex items-center justify-between gap-2 py-2 text-xs text-muted">
              <span className="truncate">{providerInfo(s.auth.provider).label}{tokens > 0 ? `, ${fmtTokens(tokens)} tokens in chat` : ""}</span>
              <button className="shrink-0 font-medium text-accent hover:underline" onClick={() => { close(false); onSettings(); }}>Change</button>
            </div>
          )}
        </div>
      </div>
    )}
  </>;
}
