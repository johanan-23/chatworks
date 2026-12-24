import { useEffect, useRef, useState } from "react";
import { send } from "../lib/bridge";
import { USAGE_URL } from "../lib/providers";
import type { State } from "../lib/store";
import type { Attachment } from "../lib/types";
import { ArrowUp, Cursor, Doc, Plus, Stop, X } from "./Icons";
import { ModelMenu } from "./ModelMenu";

const MAX_IMAGE = 5 * 1024 * 1024;
const MAX_PDF = 24 * 1024 * 1024;
const MAX_TEXT = 512 * 1024;
const TEXT_EXT = /\.(txt|md|csv|json|xml|log|ini|cfg|yaml|yml|vba|swp|bas|cs|py|js|ts)$/i;

function readFile(f: File): Promise<Attachment> {
  return new Promise((resolve, reject) => {
    const r = new FileReader();
    r.onload = () => resolve({ name: f.name || "pasted.png", mediaType: f.type || "text/plain", base64: String(r.result).split(",")[1] ?? "", size: f.size });
    r.onerror = () => reject(r.error);
    r.readAsDataURL(f);
  });
}

export function Composer({ s, toast, onSettings }: { s: State; toast: (m: string) => void; onSettings: () => void }) {
  const [text, setText] = useState("");
  const [files, setFiles] = useState<Attachment[]>([]);
  // Holds the selection the user removed (or, with document sharing off, the one they added).
  const [picked, setPicked] = useState<string | null>(null);
  const [drag, setDrag] = useState(false);
  const ta = useRef<HTMLTextAreaElement>(null);
  const picker = useRef<HTMLInputElement>(null);
  const ctx = s.context;

  // What is selected in SOLIDWORKS comes along by default. With document sharing off it has to be added.
  const auto = s.settings.autoContext, selKey = ctx.selection > 0 ? ctx.selectionKey ?? "" : null;
  const useSel = selKey !== null && (auto ? picked !== selKey : picked === selKey);
  useEffect(() => setPicked(null), [selKey, auto]);
  useEffect(() => {
    const el = ta.current; if (!el) return;
    el.style.height = "auto";
    el.style.height = Math.min(el.scrollHeight, 200) + "px";
  }, [text]);
  useEffect(() => {
    const f = (e: Event) => { setText((e as CustomEvent).detail ?? ""); ta.current?.focus(); };
    window.addEventListener("composer-fill", f);
    return () => window.removeEventListener("composer-fill", f);
  }, []);
  // Ready to type when a chat opens or a reply ends, without pulling focus out of something else.
  useEffect(() => {
    if (!s.busy && (!document.activeElement || document.activeElement === document.body)) ta.current?.focus();
  }, [s.busy, s.conversation.id]);
  // Files can be dropped anywhere on the pane.
  const addRef = useRef(add); addRef.current = add;
  useEffect(() => {
    const files = (e: DragEvent) => !!e.dataTransfer?.types.includes("Files");
    const over = (e: DragEvent) => { if (files(e)) { e.preventDefault(); setDrag(true); } };
    const leave = (e: DragEvent) => { if (!e.relatedTarget) setDrag(false); };
    const drop = (e: DragEvent) => { if (files(e)) { e.preventDefault(); setDrag(false); addRef.current(e.dataTransfer!.files); } };
    window.addEventListener("dragover", over); window.addEventListener("dragleave", leave); window.addEventListener("drop", drop);
    return () => { window.removeEventListener("dragover", over); window.removeEventListener("dragleave", leave); window.removeEventListener("drop", drop); };
  }, []);

  async function add(list: FileList | File[]) {
    for (const f of Array.from(list)) {
      const isImg = /^image\/(png|jpe?g|gif|webp)$/.test(f.type);
      const isPdf = f.type === "application/pdf";
      const isText = f.type.startsWith("text/") || TEXT_EXT.test(f.name);
      if (!isImg && !isPdf && !isText) { toast(`${f.name}: only images, PDFs and text files can be attached.`); continue; }
      const limit = isImg ? MAX_IMAGE : isPdf ? MAX_PDF : MAX_TEXT;
      if (f.size > limit) { toast(`${f.name} is too large (max ${Math.round(limit / 1048576)} MB).`); continue; }
      try {
        const a = await readFile(f);
        if (isText && !a.mediaType.startsWith("text/")) a.mediaType = "text/plain";
        setFiles((prev) => [...prev, a]);
      } catch { toast(`Couldn't read ${f.name}.`); }
    }
  }

  function submit() {
    if (s.busy) return;
    if (!text.trim() && files.length === 0) return;
    send({ type: "chat.send", text, attachments: files, useSelection: useSel });
    setText(""); setFiles([]);
  }

  const lastHuman = () => {
    const msgs = s.conversation.messages;
    for (let i = msgs.length - 1; i >= 0; i--) if (msgs[i]?.role === "user" && !msgs[i].content.every((b) => b.type === "tool_result")) return i;
    return -1;
  };

  const chip = "inline-flex h-7 min-w-0 max-w-full items-center gap-1.5 rounded-lg border px-2 text-xs transition-colors";
  const canSend = !!text.trim() || files.length > 0;
  return (
    <div className="shrink-0 px-3 pb-3">
      {drag && <div className="pointer-events-none fixed inset-2 z-50 flex items-center justify-center rounded-2xl border-2 border-dashed border-accent bg-paper/90 font-medium">Drop files to attach</div>}
      <div className="relative mx-auto max-w-[720px] rounded-[22px] border border-line bg-surface shadow-[0_2px_12px_rgb(0_0_0/0.06)] transition-colors focus-within:border-faint/70"
        onMouseDown={(e) => { if (e.target === e.currentTarget) { e.preventDefault(); ta.current?.focus(); } }}>
        {files.length > 0 && (
          <div className="flex flex-wrap gap-2 px-3 pt-3">
            {files.map((f, i) => (
              <div key={i} className="group relative" title={f.name}>
                {f.mediaType.startsWith("image/")
                  ? <img src={`data:${f.mediaType};base64,${f.base64}`} className="h-14 w-14 rounded-xl border border-line object-cover" alt={f.name} />
                  : <div className="flex h-14 w-36 items-center gap-2 rounded-xl border border-line px-2.5 text-xs"><Doc size={16} className="shrink-0 text-muted" /><span className="line-clamp-2 break-all">{f.name}</span></div>}
                <button className="absolute -right-1.5 -top-1.5 flex h-5 w-5 items-center justify-center rounded-full bg-ink text-paper" aria-label={`Remove ${f.name}`} onClick={() => setFiles(files.filter((_, j) => j !== i))}><X size={12} /></button>
              </div>
            ))}
          </div>
        )}
        <textarea
          ref={ta} rows={1} value={text}
          placeholder={s.conversation.messages.length ? "Reply to ChatWorks" : ctx.doc ? "Ask or change anything" : "Describe a part to build"}
          aria-label="Message ChatWorks"
          className="block max-h-[200px] min-h-[46px] w-full resize-none bg-transparent px-4 pb-1.5 pt-3 text-base text-ink outline-none placeholder:text-faint"
          onChange={(e) => setText(e.target.value)}
          onPaste={(e) => { const pasted = Array.from(e.clipboardData.files); if (pasted.length) { e.preventDefault(); add(pasted); } }}
          onKeyDown={(e) => {
            if (e.key === "Enter" && !e.shiftKey && !e.nativeEvent.isComposing) { e.preventDefault(); submit(); }
            else if (e.key === "Escape" && s.busy) { e.preventDefault(); send({ type: "chat.stop" }); }
            else if (e.key === "ArrowUp" && !text && !s.busy) { const i = lastHuman(); if (i >= 0) { e.preventDefault(); window.dispatchEvent(new CustomEvent("edit-message", { detail: i })); } }
          }}
        />
        {(ctx.doc || ctx.selection > 0) && (
          <div className="flex flex-wrap gap-1.5 px-3 pb-1.5 pt-1">
            {ctx.doc && (
              <button className={`${chip} ${s.settings.autoContext ? "border-line text-ink" : "border-dashed border-line text-faint line-through"} hover:bg-ink/[0.05]`} aria-pressed={s.settings.autoContext}
                title={s.settings.autoContext ? `${ctx.doc} is shared with each message. Click to stop sharing.` : `${ctx.doc} is not shared. Click to share it with each message.`}
                onClick={() => send({ type: "settings.set", settings: { autoContext: !s.settings.autoContext } })}>
                <Doc size={13} className="shrink-0" /><span className="truncate">{ctx.doc}</span>
              </button>
            )}
            {useSel ? (
              <span className={`${chip} border-accent/50 bg-accent/10 pr-0.5 text-accent`} title="ChatWorks will know what you selected in SOLIDWORKS">
                <Cursor size={13} className="shrink-0" /><span className="truncate">{ctx.selectionLabel}</span>
                <button className="flex h-6 w-6 shrink-0 items-center justify-center rounded-md hover:bg-accent/15" title="Remove selection" aria-label={`Remove ${ctx.selectionLabel}`}
                  onClick={() => { setPicked(auto ? selKey : null); ta.current?.focus(); }}><X size={13} /></button>
              </span>
            ) : selKey !== null && !auto && (
              <button className={`${chip} border-line text-muted hover:bg-ink/[0.05] hover:text-ink`} title="Attach what you selected in SOLIDWORKS" aria-label={`Attach ${ctx.selectionLabel}`}
                onClick={() => { setPicked(selKey); ta.current?.focus(); }}>
                <Plus size={13} className="shrink-0" /><span className="truncate">{ctx.selectionLabel}</span>
              </button>
            )}
          </div>
        )}
        <div className="flex items-center gap-1 px-2 pb-2">
          <button className="icon-btn rounded-full" title="Attach images, PDFs or text files" aria-label="Attach files" onClick={() => picker.current?.click()}><Plus size={18} /></button>
          <input ref={picker} type="file" multiple hidden accept="image/png,image/jpeg,image/gif,image/webp,application/pdf,text/*,.md,.csv,.json" onChange={(e) => { if (e.target.files) add(e.target.files); e.target.value = ""; }} />
          <div className="flex min-w-0 flex-1 justify-end"><ModelMenu s={s} onSettings={onSettings} /></div>
          {s.busy
            ? <button className="flex h-8 w-8 shrink-0 items-center justify-center rounded-full bg-ink text-paper" title="Stop (Esc)" aria-label="Stop" onClick={() => send({ type: "chat.stop" })}><Stop size={15} /></button>
            : <button className="flex h-8 w-8 shrink-0 items-center justify-center rounded-full bg-accent text-on-accent transition-colors disabled:bg-ink/10 disabled:text-faint" disabled={!canSend} title="Send (Enter)" aria-label="Send" onClick={submit}><ArrowUp size={17} /></button>}
        </div>
      </div>
      {s.auth.provider === "chatgpt" && (
        <p className="mt-2 text-center text-xs text-muted">
          Using ChatGPT plan. <button className="underline underline-offset-2 hover:text-ink" onClick={() => send({ type: "link.open", url: USAGE_URL })}>Manage usage</button>
        </p>
      )}
    </div>
  );
}
