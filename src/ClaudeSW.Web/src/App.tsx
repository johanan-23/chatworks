import { useCallback, useEffect, useRef, useState } from "react";
import { send } from "./lib/bridge";
import { useAppState } from "./lib/store";
import { Composer } from "./components/Composer";
import { Messages } from "./components/Messages";
import { ChatSidebar, Header } from "./components/Sidebar";
import { SettingsPanel } from "./components/Settings";
import { ChatGptWelcome, EmptyState, SignIn } from "./components/Screens";
import { X } from "./components/Icons";

export default function App() {
  const [s, dispatch] = useAppState();
  const [panel, setPanel] = useState<"none" | "chats" | "settings">("none");
  const main = useRef<HTMLDivElement>(null);
  const signedIn = s.auth.signedIn;
  const wasSignedIn = useRef(false);

  // Switching to a provider without a sign-in, or signing out, lands on the sign-in screen.
  useEffect(() => {
    if (signedIn) { wasSignedIn.current = true; send({ type: "models.refresh" }); }
    else if (wasSignedIn.current) setPanel("none");
  }, [signedIn]);

  // Theme: follow SOLIDWORKS (or the OS) unless the user picked one.
  useEffect(() => {
    const mode = s.settings.theme === "system"
      ? (s.swTheme.mode ?? (matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light"))
      : s.settings.theme;
    document.documentElement.classList.toggle("dark", mode === "dark");
  }, [s.settings.theme, s.swTheme.mode]);

  const toast = useCallback((message: string) => dispatch({ type: "toast", message }), [dispatch]);
  const close = useCallback(() => setPanel("none"), []);

  useEffect(() => {
    if (!s.toasts.length) return;
    const t = setTimeout(() => dispatch({ type: "toast.dismiss", id: s.toasts[0].id }), 4500);
    return () => clearTimeout(t);
  }, [s.toasts, dispatch]);

  useEffect(() => {
    const k = (e: KeyboardEvent) => {
      if (!e.ctrlKey || e.altKey) return;
      const key = e.key.toLowerCase();
      if (signedIn && key === "n" && !s.busy) { e.preventDefault(); send({ type: "conv.new" }); setPanel("none"); }
      else if (signedIn && key === "k") { e.preventDefault(); setPanel((p) => (p === "chats" ? "none" : "chats")); }
      else if (key === ",") { e.preventDefault(); setPanel("settings"); }
    };
    window.addEventListener("keydown", k);
    return () => window.removeEventListener("keydown", k);
  }, [s.busy, signedIn]);

  // Keep keyboard focus inside an open panel.
  useEffect(() => { if (main.current) main.current.inert = panel !== "none"; }, [panel, s.ready]);

  if (!s.ready) return <div className="flex h-full items-center justify-center text-sm text-muted"><span className="shimmer">Starting ChatWorks</span></div>;

  const empty = s.conversation.messages.filter(Boolean).length === 0 && !s.busy;
  const settings = () => setPanel("settings");
  return (
    <div className="relative h-full min-w-[280px] overflow-hidden">
      <div ref={main} className="flex h-full flex-col">
        {signedIn ? <>
          <Header s={s} onChats={() => setPanel("chats")} />
          {empty ? <EmptyState s={s} /> : <Messages key={s.conversation.id} s={s} onSettings={settings} />}
          <Composer key={s.auth.provider} s={s} toast={toast} onSettings={settings} />
        </> : <SignIn s={s} expand={wasSignedIn.current} onSettings={settings} />}
      </div>
      {signedIn && panel === "chats" && <ChatSidebar s={s} onClose={close} onSettings={settings} />}
      {panel === "settings" && <SettingsPanel s={s} onClose={close} />}
      {s.welcome && <ChatGptWelcome onClose={() => dispatch({ type: "auth.welcome.dismiss" })} />}
      <div className="pointer-events-none absolute inset-x-0 top-12 z-40 flex flex-col items-center gap-1.5 px-3" role="status">
        {s.toasts.map((t) => (
          <div key={t.id}
            className={`pop-in pointer-events-auto flex max-w-full items-start gap-2 rounded-xl px-3 py-2 text-sm shadow-lg ${t.kind === "error" ? "bg-bad text-paper" : "bg-ink text-paper"}`}>
            <span className="min-w-0 break-words">{t.message}</span>
            <button className="mt-0.5 opacity-70 hover:opacity-100" aria-label="Dismiss" onClick={() => dispatch({ type: "toast.dismiss", id: t.id })}><X size={14} /></button>
          </div>
        ))}
      </div>
    </div>
  );
}
