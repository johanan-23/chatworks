import { useEffect, useRef, useState } from "react";
import { providerInfo, providers, usesApiKey } from "../lib/providers";
import { Check, Chevron } from "./Icons";

const groups = [
  { title: "Your subscription", items: providers.filter((p) => !usesApiKey(p.id)) },
  { title: "API key", items: providers.filter((p) => usesApiKey(p.id)) },
];

/** Account picker in Settings. Same popup as the model menu, opening downwards at full width. */
export function ProviderMenu({ value, disabled, onChange }: { value: string; disabled: boolean; onChange: (id: string) => void }) {
  const [open, setOpen] = useState(false);
  const root = useRef<HTMLDivElement>(null);
  const trigger = useRef<HTMLButtonElement>(null);
  const menu = useRef<HTMLDivElement>(null);
  const close = (refocus = true) => { setOpen(false); if (refocus) trigger.current?.focus(); };

  useEffect(() => { if (disabled) setOpen(false); }, [disabled]);
  useEffect(() => {
    if (!open) return;
    const items = Array.from(menu.current?.querySelectorAll<HTMLElement>("[role=option]") ?? []);
    (items.find((i) => i.getAttribute("aria-selected") === "true") ?? items[0])?.focus();
    const down = (e: PointerEvent) => { if (!root.current?.contains(e.target as Node)) close(false); };
    const key = (e: KeyboardEvent) => {
      // Capture phase, so Escape closes this menu and not Settings behind it.
      if (e.key === "Escape") { e.stopPropagation(); close(); return; }
      if (e.key === "Tab") { close(false); return; }
      const i = items.indexOf(document.activeElement as HTMLElement);
      const next = e.key === "ArrowDown" ? (i + 1) % items.length
        : e.key === "ArrowUp" ? (i <= 0 ? items.length : i) - 1
        : e.key === "Home" ? 0 : e.key === "End" ? items.length - 1 : -1;
      if (next < 0) return;
      e.preventDefault();
      items[next].focus();
    };
    window.addEventListener("pointerdown", down); window.addEventListener("keydown", key, true);
    return () => { window.removeEventListener("pointerdown", down); window.removeEventListener("keydown", key, true); };
  }, [open]);

  return (
    <div ref={root} className="relative">
      <button ref={trigger} type="button" className="field flex items-center gap-2 text-left text-sm disabled:opacity-50" disabled={disabled}
        aria-haspopup="listbox" aria-expanded={open} aria-label={`AI provider: ${providerInfo(value).label}`} onClick={() => (open ? close() : setOpen(true))}>
        <span className="min-w-0 flex-1 truncate">{providerInfo(value).label}</span>
        <Chevron size={14} className={`shrink-0 text-muted transition-transform ${open ? "-rotate-90" : "rotate-90"}`} />
      </button>
      {open && (
        <div ref={menu} role="listbox" aria-label="AI provider" className="pop-in absolute inset-x-0 top-[calc(100%+6px)] z-20 max-h-[min(400px,60vh)] overflow-y-auto rounded-2xl border border-line bg-surface p-1.5 shadow-xl">
          {groups.map((g, n) => (
            <div key={g.title} role="group" aria-label={g.title} className={n ? "mt-1 border-t border-line pt-1" : ""}>
              <p aria-hidden className="px-2.5 pb-1 pt-1.5 text-xs text-muted">{g.title}</p>
              {g.items.map((p) => (
                <button key={p.id} type="button" role="option" aria-selected={p.id === value} tabIndex={-1}
                  className="flex w-full items-center gap-2 rounded-lg px-2.5 py-2 text-left text-sm hover:bg-ink/[0.05] focus:bg-ink/[0.05] focus:outline-none"
                  onClick={() => { close(); if (p.id !== value) onChange(p.id); }}>
                  <span className="min-w-0 flex-1 truncate">{p.label}</span>
                  {p.id === value && <Check size={15} className="shrink-0 text-accent" />}
                </button>
              ))}
            </div>
          ))}
        </div>
      )}
    </div>
  );
}
