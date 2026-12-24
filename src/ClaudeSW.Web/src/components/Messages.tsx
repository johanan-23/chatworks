import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import { send } from "../lib/bridge";
import { USAGE_URL, usesApiKey } from "../lib/providers";
import type { State } from "../lib/store";
import type { Block, ConfirmRequest, Message, ToolStatus } from "../lib/types";
import { Alert, ArrowDown, Check, Chevron, Copy, Doc, Pencil, Retry, Undo, X } from "./Icons";
import { Markdown, copyText } from "./Markdown";

type Group =
  | { kind: "human"; index: number; msg: Message }
  | { kind: "assistant"; items: { index: number; msg: Message }[] };

const isToolResults = (m: Message) => m.role === "user" && m.content.length > 0 && m.content.every((b) => b.type === "tool_result");

function groupMessages(messages: Message[]): Group[] {
  const groups: Group[] = [];
  messages.forEach((msg, index) => {
    if (!msg) return;
    if (msg.role === "user" && !isToolResults(msg)) { groups.push({ kind: "human", index, msg }); return; }
    const last = groups[groups.length - 1];
    if (last && last.kind === "assistant") last.items.push({ index, msg });
    else groups.push({ kind: "assistant", items: [{ index, msg }] });
  });
  return groups;
}

const TOOL_NAMES: Record<string, string> = {
  begin_sketch: "Start sketch", end_sketch: "Close sketch", capture_view: "Capture view", find_faces: "Find faces",
  find_edges: "Find edges", get_model_info: "Read mass properties", list_features: "Read feature tree",
};
const pretty = (name?: string) => TOOL_NAMES[name ?? ""] ?? (name ?? "tool").replace(/_/g, " ").replace(/^./, (c) => c.toUpperCase());

export function ImageViewer({ src, onClose }: { src: string; onClose: () => void }) {
  useEffect(() => {
    const k = (e: KeyboardEvent) => e.key === "Escape" && onClose();
    window.addEventListener("keydown", k);
    return () => window.removeEventListener("keydown", k);
  }, [onClose]);
  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/70 p-3" onClick={onClose} role="dialog" aria-label="Image">
      <img src={src} className="max-h-full max-w-full rounded-md shadow-2xl" alt="" />
      <button className="icon-btn absolute right-2 top-2 bg-black/40 text-white hover:bg-black/60" aria-label="Close"><X /></button>
    </div>
  );
}

function Thumb({ block, onOpen }: { block: Block; onOpen: (src: string) => void }) {
  const src = `data:${block.media_type ?? "image/png"};base64,${block.base64}`;
  return (
    <button className="block max-w-full overflow-hidden rounded-xl border border-line transition-opacity hover:opacity-90" onClick={() => onOpen(src)} aria-label="Open image">
      <img src={src} alt={block.file_name ?? "Model view"} className="block max-h-72 max-w-full bg-white object-contain" />
    </button>
  );
}

type StepState = ToolStatus["status"] | "pending";
interface Step { use: Block; result?: Block; state: StepState; label: string }

function toStep(use: Block, results: Map<string, Block>, tools: Record<string, ToolStatus>): Step {
  const result = results.get(use.id!), status = tools[use.id!];
  const state: StepState = status?.status ?? (result ? (result.is_error ? "error" : "ok") : "pending");
  const done = state === "ok" || state === "error";
  return { use, result, state, label: (done ? result?.ui_summary ?? status?.summary : null) ?? status?.description ?? pretty(use.name) };
}

const stepImages = (st: Step) => st.result?.content?.filter((b) => b.type === "image" && b.base64) ?? [];

function StepRow({ step, live }: { step: Step; live: boolean }) {
  const [open, setOpen] = useState(false);
  const { use, result, state, label } = step;
  const text = result?.content?.filter((b) => b.type === "text").map((b) => b.text).join("\n");
  let input = use.input ?? "{}";
  try { input = JSON.stringify(JSON.parse(input), null, 1); } catch { /* still streaming */ }
  return (
    <li>
      <button className="flex w-full items-start gap-2 rounded-lg px-2 py-1 text-left text-sm text-muted hover:bg-ink/[0.04] hover:text-ink" onClick={() => setOpen(!open)} aria-expanded={open}>
        <span className="mt-[3px] shrink-0">
          {state === "error" ? <X size={13} className="text-bad" aria-label="Failed" />
            : state === "ok" || !live ? <Check size={13} className="text-ok" aria-label="Done" />
            : <Spinner />}
        </span>
        <span className="min-w-0 flex-1 break-words">{label}</span>
      </button>
      {open && (
        <div className="mx-2 mb-1.5 max-h-64 space-y-1.5 overflow-y-auto rounded-lg bg-sunk px-2.5 py-2 font-mono text-[11px] leading-4 text-muted">
          <pre className="whitespace-pre-wrap break-all">{use.name} {input}</pre>
          {text && <pre className={`whitespace-pre-wrap break-all border-t border-line pt-1.5 ${result?.is_error ? "text-bad" : ""}`}>{text.length > 1500 ? text.slice(0, 1500) + "…" : text}</pre>}
        </div>
      )}
    </li>
  );
}

const Spinner = () => <span className="spin block h-[13px] w-[13px] rounded-full border-[1.5px] border-line border-t-accent" role="img" aria-label="Running" />;

/** Reasoning and tool calls between two pieces of prose, folded into one quiet line. */
function Work({ blocks, results, tools, live, waiting, onOpen }: {
  blocks: Block[]; results: Map<string, Block>; tools: Record<string, ToolStatus>; live: boolean; waiting: boolean; onOpen: (s: string) => void;
}) {
  const [open, setOpen] = useState(false);
  const steps = blocks.filter((b) => b.type === "tool_use").map((b) => toStep(b, results, tools));
  const failed = steps.filter((x) => x.state === "error").length;
  const active = steps.find((x) => x.state === "running") ?? steps.find((x) => x.state === "pending");
  const label = live
    ? waiting ? "Waiting for your approval" : active ? active.label : "Thinking"
    : steps.length === 0 ? "Thought process"
    : steps.length === 1 ? steps[0].label
    : `${steps.length} steps${failed ? `, ${failed} failed` : ""}`;
  const image = steps.flatMap(stepImages).pop();
  let step = 0;
  return (
    <div>
      <button className="-ml-1.5 flex max-w-full items-center gap-1.5 rounded-lg px-1.5 py-0.5 text-left text-sm text-muted hover:text-ink" onClick={() => setOpen(!open)} aria-expanded={open}>
        <span className={`truncate ${live && !waiting ? "shimmer" : ""}`}>{label}</span>
        <Chevron size={13} className={`shrink-0 transition-transform ${open ? "rotate-90" : ""}`} />
      </button>
      {open && (
        <ul className="mb-1 mt-1 border-l border-line pl-1.5">
          {blocks.map((b, i) => b.type === "tool_use"
            ? <StepRow key={i} step={steps[step++]} live={live} />
            : b.thinking && <li key={i} className="whitespace-pre-wrap break-words px-2 py-1 text-sm text-muted">{b.thinking}</li>)}
        </ul>
      )}
      {image && <div className="mt-2"><Thumb block={image} onOpen={onOpen} /></div>}
    </div>
  );
}

function ConfirmCard({ c }: { c: ConfirmRequest }) {
  // Never takes focus: Enter meant for the message box must not approve a destructive action.
  return (
    <div className="rounded-2xl border border-line bg-surface p-3.5 shadow-sm" role="group" aria-label="Approve this action">
      <div className="whitespace-pre-wrap break-words text-sm font-medium">{c.question}</div>
      <div className="mt-3 flex gap-2">
        <button className="btn btn-primary" onClick={() => send({ type: "confirm.answer", id: c.id, approved: true })}>Allow</button>
        <button className="btn btn-ghost" onClick={() => send({ type: "confirm.answer", id: c.id, approved: false })}>Don't allow</button>
      </div>
    </div>
  );
}

/** A reply: prose, with the work between paragraphs folded away. */
function Reply({ blocks, results, tools, live, waiting, onOpen }: {
  blocks: Block[]; results: Map<string, Block>; tools: Record<string, ToolStatus>; live: boolean; waiting: boolean; onOpen: (s: string) => void;
}) {
  const parts: { key: number; work?: Block[]; block?: Block }[] = [];
  blocks.forEach((b, i) => {
    const isWork = b.type === "tool_use" || (b.type === "thinking" && (!!b.thinking || (live && i === blocks.length - 1)));
    if (isWork) {
      const last = parts[parts.length - 1];
      if (last?.work) last.work.push(b); else parts.push({ key: i, work: [b] });
    } else if ((b.type === "text" && b.text) || b.type === "fallback") parts.push({ key: i, block: b });
  });
  return (
    <div className="space-y-3">
      {parts.map((p, i) => {
        const tail = live && i === parts.length - 1;
        if (p.work) return <Work key={p.key} blocks={p.work} results={results} tools={tools} live={tail} waiting={waiting} onOpen={onOpen} />;
        if (p.block!.type === "fallback") return <div key={p.key} className="text-xs text-faint">Continued with {p.block!.to_model ?? "another model"}.</div>;
        return <div key={p.key} className={tail ? "caret-host" : ""}><Markdown text={p.block!.text!} /></div>;
      })}
      {live && parts.length === 0 && <div className="py-0.5 text-sm"><span className="shimmer">Thinking</span></div>}
    </div>
  );
}

function HumanBubble({ msg, index, busy }: { msg: Message; index: number; busy: boolean }) {
  const visible = msg.content.filter((b) => !b.ui_hidden);
  const text = visible.filter((b) => b.type === "text" && !b.file_name).map((b) => b.text).join("\n\n");
  const [editing, setEditing] = useState(false);
  const [draft, setDraft] = useState(text);
  const [open, setOpen] = useState<string | null>(null);
  useEffect(() => {
    const h = (e: Event) => { if ((e as CustomEvent).detail === index && !busy) { setDraft(text); setEditing(true); } };
    window.addEventListener("edit-message", h);
    return () => window.removeEventListener("edit-message", h);
  }, [index, text, busy]);
  if (editing)
    return (
      <div className="rounded-2xl border border-line bg-surface p-3 focus-within:border-faint">
        <textarea
          className="w-full resize-none bg-transparent text-base outline-none" rows={Math.min(8, draft.split("\n").length + 1)} value={draft} autoFocus
          onChange={(e) => setDraft(e.target.value)}
          onKeyDown={(e) => {
            if (e.key === "Escape") setEditing(false);
            if (e.key === "Enter" && !e.shiftKey && !e.nativeEvent.isComposing) { e.preventDefault(); if (draft.trim()) { send({ type: "chat.edit", messageIndex: index, text: draft }); setEditing(false); } }
          }}
        />
        <p className="mt-1 text-xs text-muted">Sending replaces everything after this message. Your model keeps its changes.</p>
        <div className="mt-2 flex justify-end gap-1.5">
          <button className="btn btn-ghost" onClick={() => setEditing(false)}>Cancel</button>
          <button className="btn btn-primary" disabled={!draft.trim()} onClick={() => { send({ type: "chat.edit", messageIndex: index, text: draft }); setEditing(false); }}>Send</button>
        </div>
      </div>
    );
  return (
    <div className="group flex flex-col items-end">
      <div className="max-w-[88%] rounded-[18px] bg-bubble px-3.5 py-2">
        {visible.filter((b) => b.type === "image").map((b, i) => (
          <button key={i} onClick={() => setOpen(`data:${b.media_type};base64,${b.base64}`)} className="mb-1 block">
            <img src={`data:${b.media_type};base64,${b.base64}`} alt={b.file_name ?? "image"} className="max-h-40 rounded-lg" />
          </button>
        ))}
        {visible.filter((b) => b.type === "document" || (b.type === "text" && b.file_name)).map((b, i) => (
          <div key={i} className="mb-1 flex items-center gap-1 text-sm text-muted"><Doc size={13} />{b.file_name}</div>
        ))}
        {text && <div className="whitespace-pre-wrap break-words">{text}</div>}
      </div>
      <div className="-mb-5 mt-1 flex gap-0.5 opacity-0 transition-opacity group-hover:opacity-100 group-focus-within:opacity-100">
        <button className="icon-btn h-7 w-7" title="Copy" aria-label="Copy message" onClick={() => copyText(text)}><Copy size={13} /></button>
        {!busy && <button className="icon-btn h-7 w-7" title="Edit and resend" aria-label="Edit message" onClick={() => { setDraft(text); setEditing(true); }}><Pencil size={13} /></button>}
      </div>
      {open && <ImageViewer src={open} onClose={() => setOpen(null)} />}
    </div>
  );
}

function Outcome({ s, onSettings }: { s: State; onSettings: () => void }) {
  const o = s.outcome;
  if (!o || o.outcome === "completed") return null;
  if (o.outcome === "cancelled") return <div className="text-sm text-muted">You stopped this reply.</div>;
  const hint =
    o.errorKind === "ratelimit" || o.errorKind === "overloaded" ? "Wait a few seconds, then retry." : null;
  return (
    <div className={`rounded-2xl px-3.5 py-3 text-sm ${o.outcome === "failed" ? "bg-bad/10 text-bad" : "bg-sunk text-muted"}`} role="status">
      <div className="flex items-start gap-1.5"><Alert size={14} className="mt-0.5 shrink-0" /><span>{o.message}{hint ? " " + hint : ""}</span></div>
      <div className="mt-2.5 flex flex-wrap gap-2 empty:hidden">
        {(o.outcome === "failed" || o.outcome === "maxtokens") && (
          <button className="btn btn-ghost text-ink" onClick={() => send({ type: "chat.regenerate" })}><Retry size={13} />Retry</button>
        )}
        {o.errorKind === "auth" && <button className="btn btn-ghost text-ink" onClick={onSettings}>{usesApiKey(s.auth.provider) ? "Update API key" : "Check account"}</button>}
        {o.errorKind === "billing" && s.auth.provider === "chatgpt" && (
          <button className="btn btn-primary" onClick={() => send({ type: "link.open", url: USAGE_URL })}>Manage usage</button>
        )}
        {o.errorKind === "billing" && s.auth.provider === "openai" && (
          <button className="btn btn-ghost text-ink" onClick={() => send({ type: "link.open", url: "https://platform.openai.com/settings/organization/billing/overview" })}>Open billing</button>
        )}
      </div>
    </div>
  );
}

function ReplyActions({ text, last, canUndo }: { text: string; last: boolean; canUndo: boolean }) {
  const [copied, setCopied] = useState(false);
  return (
    <div className={`-ml-1.5 mt-1.5 flex items-center gap-0.5 transition-opacity ${last ? "" : "opacity-0 focus-within:opacity-100 group-hover/turn:opacity-100"}`}>
      {text && (
        <button className="icon-btn h-7 w-7" title="Copy" aria-label="Copy reply" onClick={() => { copyText(text); setCopied(true); setTimeout(() => setCopied(false), 1400); }}>
          {copied ? <Check size={15} /> : <Copy size={15} />}
        </button>
      )}
      {last && <button className="icon-btn h-7 w-7" title="Try again" aria-label="Try again" onClick={() => send({ type: "chat.regenerate" })}><Retry size={15} /></button>}
      {last && canUndo && (
        <button className="btn h-7 px-2 py-0 text-muted hover:bg-ink/[0.07] hover:text-ink" title="Undo everything ChatWorks changed in this reply" onClick={() => send({ type: "undo.last" })}>
          <Undo size={15} />Undo changes
        </button>
      )}
    </div>
  );
}

export function Messages({ s, onSettings }: { s: State; onSettings: () => void }) {
  const { messages } = s.conversation;
  const results = useMemo(() => {
    const m = new Map<string, Block>();
    messages.forEach((msg) => msg?.content.forEach((b) => { if (b.type === "tool_result" && b.tool_use_id) m.set(b.tool_use_id, b); }));
    return m;
  }, [messages]);
  const groups = useMemo(() => {
    const g = groupMessages(messages);
    // The reply exists as soon as the turn starts, under the key its first message will get.
    if (s.busy && g[g.length - 1]?.kind !== "assistant") g.push({ kind: "assistant", items: [{ index: messages.length, msg: { role: "assistant", content: [] } }] });
    return g;
  }, [messages, s.busy]);
  const [viewer, setViewer] = useState<string | null>(null);
  const [atBottom, setAtBottom] = useState(true);
  const scroller = useRef<HTMLDivElement>(null);
  const content = useRef<HTMLDivElement>(null);
  const stick = useRef(true);
  const toBottom = () => { const el = scroller.current; if (el) el.scrollTop = el.scrollHeight; };

  // Follow new content unless the user scrolled up to read.
  useEffect(() => {
    const ro = new ResizeObserver(() => { if (stick.current) toBottom(); });
    ro.observe(content.current!); ro.observe(scroller.current!);
    return () => ro.disconnect();
  }, []);
  // Starting a turn always jumps to it.
  useLayoutEffect(() => { if (s.busy) { stick.current = true; setAtBottom(true); toBottom(); } }, [s.busy]);

  const draftBlocks = s.draft ? Object.keys(s.draft.blocks).map(Number).sort((a, b) => a - b).map((k) => s.draft!.blocks[k]) : [];
  const confirms = Object.values(s.confirms).filter((c) => !c.answered);

  return (
    <div className="relative min-h-0 flex-1">
      <div
        ref={scroller} className="h-full overflow-y-auto px-4 pb-6 pt-2"
        onScroll={(e) => { const el = e.currentTarget; stick.current = el.scrollHeight - el.scrollTop - el.clientHeight < 48; setAtBottom(stick.current); }}
      >
        <div ref={content} className="mx-auto max-w-[720px] space-y-4" role="log" aria-busy={s.busy}>
          {groups.map((g, gi) => {
            if (g.kind === "human") return <HumanBubble key={g.index} msg={g.msg} index={g.index} busy={s.busy} />;
            const last = gi === groups.length - 1, live = last && s.busy;
            const blocks = g.items.filter((i) => i.msg.role === "assistant").flatMap((i) => i.msg.content);
            const text = blocks.filter((b) => b.type === "text" && b.text).map((b) => b.text).join("\n\n");
            return (
              <div key={"a" + g.items[0].index} className="group/turn">
                <Reply blocks={live ? [...blocks, ...draftBlocks] : blocks} results={results} tools={s.tools} live={live} waiting={confirms.length > 0} onOpen={setViewer} />
                {live && confirms.length > 0 && <div className="mt-3 space-y-2">{confirms.map((c) => <ConfirmCard key={c.id} c={c} />)}</div>}
                {!live && <ReplyActions text={text} last={last} canUndo={!!s.outcome?.canUndo} />}
              </div>
            );
          })}
          {!s.busy && <Outcome s={s} onSettings={onSettings} />}
        </div>
      </div>
      {!atBottom && (
        <button className="pop-in absolute bottom-3 left-1/2 -ml-4 flex h-8 w-8 items-center justify-center rounded-full border border-line bg-surface text-muted shadow-md hover:text-ink"
          title="Jump to latest" aria-label="Jump to latest" onClick={() => { stick.current = true; toBottom(); }}><ArrowDown size={16} /></button>
      )}
      {viewer && <ImageViewer src={viewer} onClose={() => setViewer(null)} />}
    </div>
  );
}
