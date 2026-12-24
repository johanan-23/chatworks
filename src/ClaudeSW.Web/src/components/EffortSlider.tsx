import { useState } from "react";
import { send } from "../lib/bridge";

const RANK = ["low", "medium", "high", "xhigh", "max"];
export const EFFORT_NAMES: Record<string, string> = { low: "Low", medium: "Medium", high: "High", xhigh: "Extra high", max: "Max" };

/** The level a model will really use for the saved one. Same rule as EffortLevels.For in the host. */
export function fitEffort(levels: string[], saved: string | null) {
  if (!saved) return null;
  return [...levels].reverse().find((l) => RANK.indexOf(l) <= RANK.indexOf(saved)) ?? levels[0];
}

/** Effort for the chosen model. Until it is moved, the model's own default applies. */
export function EffortSlider({ levels, saved }: { levels: string[]; saved: string | null }) {
  const [level, setLevel] = useState(() => fitEffort(levels, saved));
  const set = (v: string | null) => { setLevel(v); send({ type: "settings.set", settings: { effort: v } }); };
  const at = Math.max(0, levels.indexOf(level ?? "medium")), last = levels.length - 1;
  const pick = (e: { currentTarget: HTMLInputElement }) => { const v = levels[Number(e.currentTarget.value)]; if (v !== level) set(v); };
  return (
    <div className="pb-1 pt-2.5">
      <div className="flex items-baseline gap-2 text-sm">
        <label htmlFor="effort" className="font-medium">Effort</label>
        <span className="text-muted">{level ? EFFORT_NAMES[level] : "Default"}</span>
        {level && <button className="ml-auto text-xs text-muted underline underline-offset-2 hover:text-ink" onClick={() => set(null)}>Use default</button>}
      </div>
      <div className="relative mt-1.5 h-6">
        <div aria-hidden className="absolute inset-x-0 top-1/2 h-1.5 -translate-y-1/2 rounded-full bg-ink/10" />
        {level && <div aria-hidden className="absolute left-0 top-1/2 h-1.5 -translate-y-1/2 rounded-full bg-accent" style={{ width: `calc(9px + (100% - 18px) * ${last ? at / last : 1})` }} />}
        {levels.map((l, i) => <span key={l} aria-hidden className={`absolute top-1/2 h-1 w-1 -translate-x-1/2 -translate-y-1/2 rounded-full ${level && i < at ? "bg-on-accent/70" : "bg-ink/30"}`} style={{ left: `calc(9px + (100% - 18px) * ${last ? i / last : 1})` }} />)}
        <input id="effort" type="range" min={0} max={last} step={1} value={at} className={`effort absolute inset-0 h-full w-full ${level ? "" : "effort-default"}`}
          aria-valuetext={level ? EFFORT_NAMES[level] : "Model default"} onChange={pick} onClick={pick} onKeyDown={(e) => { if (e.key === "Enter") pick(e); }} />
      </div>
      <div aria-hidden className="flex justify-between text-xs text-faint"><span>Faster</span><span>Thinks longer</span></div>
    </div>
  );
}
