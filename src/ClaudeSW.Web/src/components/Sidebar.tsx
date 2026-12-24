import { useEffect, useRef, useState } from "react";
import { send } from "../lib/bridge";
import { providerInfo } from "../lib/providers";
import type { State } from "../lib/store";
import type { ConversationSummary } from "../lib/types";
import { Compose, Gear, Pencil, Search, Sidebar, Trash } from "./Icons";

export function Header({ s, onChats }: { s: State; onChats: () => void }) {
  const [editing, setEditing] = useState(false);
  const [title, setTitle] = useState(s.conversation.title);
  useEffect(() => { setTitle(s.conversation.title); setEditing(false); }, [s.conversation.title, s.conversation.id]);
  const started = s.conversation.messages.length > 0;
  const commit = () => {
    setEditing(false);
    if (title.trim() && title !== s.conversation.title) send({ type: "conv.rename", id: s.conversation.id, title: title.trim() });
    else setTitle(s.conversation.title);
  };
  return (
    <header className="flex h-12 shrink-0 items-center gap-1 px-2">
      <button className="icon-btn" title="Chats (Ctrl+K)" aria-label="Open chats" onClick={onChats}><Sidebar size={18} /></button>
      <div className="flex min-w-0 flex-1 justify-center">
        {editing ? (
          <input
            className="field py-1 text-center text-sm" value={title} autoFocus aria-label="Chat title"
            onChange={(e) => setTitle(e.target.value)} onBlur={commit} onFocus={(e) => e.target.select()}
            onKeyDown={(e) => { if (e.key === "Enter") commit(); if (e.key === "Escape") { setTitle(s.conversation.title); setEditing(false); } }}
          />
        ) : started && (
          <button className="max-w-full truncate rounded-lg px-2 py-1 text-sm font-medium hover:bg-ink/[0.05]" title="Rename chat" onClick={() => setEditing(true)}>
            {s.conversation.title}
          </button>
        )}
      </div>
      <button className="icon-btn" title="New chat (Ctrl+N)" aria-label="New chat" disabled={s.busy || !started} onClick={() => send({ type: "conv.new" })}><Compose size={18} /></button>
    </header>
  );
}

function groupByDate(items: ConversationSummary[]) {
  const midnight = new Date(); midnight.setHours(0, 0, 0, 0);
  const day = 86400e3, t0 = midnight.getTime();
  const label = (iso: string) => {
    const t = new Date(iso).getTime();
    return t >= t0 ? "Today" : t >= t0 - day ? "Yesterday" : t >= t0 - 7 * day ? "Previous 7 days" : t >= t0 - 30 * day ? "Previous 30 days" : "Older";
  };
  const groups: { label: string; items: ConversationSummary[] }[] = [];
  for (const c of items) {
    const l = label(c.updated);
    const g = groups.find((x) => x.label === l);
    if (g) g.items.push(c); else groups.push({ label: l, items: [c] });
  }
  return groups;
}

function ChatRow({ c, s, onClose }: { c: ConversationSummary; s: State; onClose: () => void }) {
  const [mode, setMode] = useState<"view" | "rename" | "delete">("view");
  const [name, setName] = useState(c.title);
  if (mode === "rename") {
    const save = () => { if (name.trim() && name !== c.title) send({ type: "conv.rename", id: c.id, title: name.trim() }); setMode("view"); };
    return (
      <li className="px-1 py-0.5">
        <input className="field py-1.5 text-sm" value={name} autoFocus aria-label="New name" onFocus={(e) => e.target.select()}
          onChange={(e) => setName(e.target.value)} onBlur={save}
          onKeyDown={(e) => {
            if (e.key === "Enter") save();
            if (e.key === "Escape") { e.nativeEvent.stopPropagation(); setMode("view"); }
          }} />
      </li>
    );
  }
  if (mode === "delete")
    return (
      <li className="flex items-center gap-1.5 rounded-lg bg-bad/10 py-1 pl-2.5 pr-1 text-sm">
        <span className="min-w-0 flex-1 truncate">Delete this chat?</span>
        <button autoFocus className="btn px-2 py-1 hover:bg-ink/[0.07]" onClick={() => setMode("view")}>Keep</button>
        <button className="btn bg-bad px-2 py-1 text-paper" onClick={() => send({ type: "conv.delete", id: c.id })}>Delete</button>
      </li>
    );
  const current = c.id === s.conversation.id;
  return (
    <li className={`group flex items-center rounded-lg ${current ? "bg-ink/[0.08]" : "hover:bg-ink/[0.05]"}`}>
      <button className="min-w-0 flex-1 truncate px-2.5 py-2 text-left text-sm disabled:opacity-50" disabled={s.busy && !current} title={c.title} aria-current={current || undefined}
        onClick={() => { if (!current) send({ type: "conv.open", id: c.id }); onClose(); }}>
        {c.title}
      </button>
      <div className="hidden shrink-0 pr-0.5 group-focus-within:flex group-hover:flex">
        <button className="icon-btn h-7 w-7" title="Rename" aria-label={`Rename ${c.title}`} onClick={() => { setName(c.title); setMode("rename"); }}><Pencil size={14} /></button>
        <button className="icon-btn h-7 w-7" title="Delete" aria-label={`Delete ${c.title}`} onClick={() => setMode("delete")}><Trash size={14} /></button>
      </div>
    </li>
  );
}

export function ChatSidebar({ s, onClose, onSettings }: { s: State; onClose: () => void; onSettings: () => void }) {
  const [q, setQ] = useState("");
  const search = useRef<HTMLInputElement>(null);
  useEffect(() => {
    search.current?.focus();
    const k = (e: KeyboardEvent) => { if (e.key === "Escape") onClose(); };
    window.addEventListener("keydown", k);
    return () => window.removeEventListener("keydown", k);
  }, [onClose]);
  useEffect(() => {
    const t = setTimeout(() => send({ type: "conv.list", search: q }), q ? 180 : 0);
    return () => clearTimeout(t);
  }, [q]);
  return (
    <div className="absolute inset-0 z-30 flex" role="dialog" aria-modal="true" aria-label="Chats">
      <div className="slide-in flex h-full w-[min(300px,86%)] flex-col bg-sunk shadow-2xl">
        <div className="flex h-12 shrink-0 items-center px-2">
          <button className="icon-btn" title="Close (Esc)" aria-label="Close chats" onClick={onClose}><Sidebar size={18} /></button>
          <span className="px-1.5 font-semibold">ChatWorks</span>
        </div>
        <div className="space-y-2 px-2 pb-1">
          <button className="btn w-full justify-start gap-2.5 px-2.5 py-2 hover:bg-ink/[0.05]" disabled={s.busy} onClick={() => { send({ type: "conv.new" }); onClose(); }}>
            <Compose size={16} />New chat
          </button>
          <div className="relative">
            <Search size={15} className="absolute left-2.5 top-1/2 -translate-y-1/2 text-faint" />
            <input ref={search} className="field py-1.5 pl-8 text-sm" placeholder="Search chats" value={q} onChange={(e) => setQ(e.target.value)} aria-label="Search chats" />
          </div>
          {s.busy && <p className="px-2.5 text-xs text-muted">Stop the current reply to switch chats.</p>}
        </div>
        <div className="flex-1 overflow-y-auto px-2 pb-2">
          {s.conversations.length === 0 && <p className="px-3 py-8 text-center text-sm text-muted">{q ? "No chats match your search." : "Your chats will appear here."}</p>}
          {groupByDate(s.conversations).map((g) => (
            <section key={g.label} className="pt-3">
              <h3 className="px-2.5 pb-1 text-xs font-medium text-faint">{g.label}</h3>
              <ul className="space-y-px">{g.items.map((c) => <ChatRow key={c.id} c={c} s={s} onClose={onClose} />)}</ul>
            </section>
          ))}
        </div>
        <button className="m-2 flex items-center gap-2.5 rounded-lg px-2.5 py-2 text-left hover:bg-ink/[0.05]" onClick={onSettings}>
          <Gear size={17} className="shrink-0 text-muted" />
          <span className="min-w-0">
            <span className="block text-sm font-medium">Settings</span>
            <span className="block truncate text-xs text-muted">{s.demo ? "Offline demo" : providerInfo(s.auth.provider).label}{!s.demo && s.auth.hint ? ` (${s.auth.hint})` : ""}</span>
          </span>
        </button>
      </div>
      <div className="flex-1 bg-black/35" onClick={onClose} />
    </div>
  );
}
