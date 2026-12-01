import { useEffect, useRef, useState, type FormEvent } from "react";
import { createRoot } from "react-dom/client";
import { displayChatTitle, starterQuestions, taskProgressLabel, translations, translateStatus, type Language } from "./language";
import { Markdown } from "./Markdown";
import "./style.css";

type Connection = { status: string; detail: string; detailCode?: string };
type Chat = { id: string; title: string; updated: string; trashedAt?: string };
type Project = { id: string; name: string; path: string; chats: Chat[]; trashedChats?: Chat[]; connection: Connection };
type Trace = { name: string; request?: string; response: string; durationMs: number; failed: boolean;
  usage?: { inputTokens: number; cachedInputTokens: number | null } | null };
type Turn = { id: string; question: string; answer: string; steps: Trace[]; compacted: boolean; waitingForConnection?: boolean };
type PendingTurn = { chatId: string; question: string; status: string; startedAt: number; finishedAt?: number;
  answer?: string; resumedTurnId?: string };
type Settings = {
  apiUrl: string; model: string; tokenEnvironmentVariable: string; contextTokens: number;
  apiMode?: "auto" | "responses" | "chat-completions"; reasoningEffort?: string; toolRoundLimit?: number;
};
type SettingsView = { settings: Settings; tokenConfigured: boolean; error: string };
type Capability = { name: string; description: string; source: string; tools: string[] };
type Tool = { name: string; description: string; inputSchema: unknown };
type View = "projects" | "settings";
type Section = "llm" | "storage" | "capabilities" | "tools" | "about";

const sections: Section[] = ["llm", "storage", "capabilities", "tools", "about"];

async function request(path: string, method = "GET", data?: object, signal?: AbortSignal) {
  const response = await fetch("/api" + path, {
    method, signal, cache: "no-store",
    headers: method === "GET" ? {} : { "X-Tia-Assist": "1", ...(data ? { "Content-Type": "application/json" } : {}) },
    body: data ? JSON.stringify(data) : undefined
  });
  if (!response.ok) {
    const body = await response.json().catch(() => ({}));
    throw new Error(body.code || body.error || "requestFailed");
  }
  return response;
}

async function api<T>(path: string, data?: object): Promise<T> {
  const response = await request(path, data ? "POST" : "GET", data);
  const text = await response.text();
  return text ? JSON.parse(text) as T : undefined as T;
}

function message(error: unknown) {
  return error instanceof Error ? error.message : String(error);
}

function usesResponses(settings: Settings) {
  if (settings.apiMode === "responses") return true;
  if (settings.apiMode === "chat-completions") return false;
  try { return new URL(settings.apiUrl).hostname === "api.openai.com"; }
  catch { return false; }
}

function App() {
  const [language, setLanguage] = useState<Language>("de");
  const [languageBusy, setLanguageBusy] = useState(false);
  const [languageError, setLanguageError] = useState(false);
  const t = translations[language];
  const [view, setView] = useState<View>("projects");
  const [section, setSection] = useState<Section>("llm");
  const [projects, setProjects] = useState<Project[]>([]);
  const [projectId, setProjectId] = useState("");
  const [chatId, setChatId] = useState("");
  const [collapsed, setCollapsed] = useState<string[]>([]);
  const [menu, setMenu] = useState("");
  const [chatMenu, setChatMenu] = useState("");
  const [showTrash, setShowTrash] = useState(false);
  const [turns, setTurns] = useState<Turn[]>([]);
  const [loadedChatId, setLoadedChatId] = useState("");
  const [draft, setDraft] = useState("");
  const [notice, setNotice] = useState("");
  const [pending, setPending] = useState<PendingTurn>();
  const [connecting, setConnecting] = useState<string[]>([]);
  const [acting, setActing] = useState("");
  const [approving, setApproving] = useState<{ turn: Turn; mode: "apply" | "save" }>();
  const cancel = useRef<AbortController | null>(null);
  const approvalDialog = useRef<HTMLDialogElement>(null);
  const composerInput = useRef<HTMLTextAreaElement>(null);
  const chatBody = useRef<HTMLDivElement>(null);
  const followChat = useRef(true);
  const project = projects.find(item => item.id === projectId);
  const trashCount = projects.reduce((total, item) => total + (item.trashedChats?.length ?? 0), 0);
  const chat = project?.chats.find(item => item.id === chatId);
  const waitingTurn = chat && loadedChatId === chat.id && turns.at(-1)?.waitingForConnection ? turns.at(-1) : undefined;
  const isConnecting = connecting.includes(projectId);
  const state = isConnecting && project?.connection.status !== "authorization"
    ? "connecting" : project?.connection.status ?? "disconnected";

  useEffect(() => {
    let active = true;
    api<{ language: Language }>("/settings/language").then(value => {
      if (active && (value.language === "en" || value.language === "de")) setLanguage(value.language);
    }).catch(() => {});
    return () => { active = false; };
  }, []);

  useEffect(() => { document.documentElement.lang = language; }, [language]);

  async function changeLanguage(next: Language) {
    if (language === next || languageBusy) return;
    setLanguageBusy(true);
    setLanguageError(false);
    try { setLanguage((await api<{ language: Language }>("/settings/language", { language: next })).language); }
    catch { setLanguageError(true); }
    finally { setLanguageBusy(false); }
  }

  const languageSwitch = <div className="language-control">
    <div className="language-switch" role="group" aria-label={t.language}>
      <button type="button" lang="de" aria-label="Deutsch" title="Deutsch" aria-pressed={language === "de"}
        disabled={languageBusy} onClick={() => void changeLanguage("de")}>DE</button>
      <button type="button" lang="en" aria-label="English" title="English" aria-pressed={language === "en"}
        disabled={languageBusy} onClick={() => void changeLanguage("en")}>EN</button>
    </div>
    {languageError && <small role="alert">{t.languageSaveFailed}</small>}
  </div>;
  useEffect(() => {
    if (approving && !approvalDialog.current?.open) approvalDialog.current?.showModal();
  }, [approving]);

  async function refresh() {
    const { projects } = await api<{ projects: Project[] }>("/workspace");
    setProjects(projects);
    return projects;
  }

  useEffect(() => {
    let active = true;
    api<{ projects: Project[] }>("/workspace").then(({ projects }) => {
      if (!active) return;
      setProjects(projects);
      setProjectId(projects[0]?.id ?? "");
      setChatId(projects[0]?.chats[0]?.id ?? "");
    }).catch(error => active && setNotice(message(error)));
    return () => { active = false; };
  }, []);

  useEffect(() => {
    let active = true;
    followChat.current = true;
    setTurns([]);
    setLoadedChatId("");
    if (chatId) api<Turn[]>("/chats/" + chatId)
      .then(items => {
        if (!active) return;
        setTurns(items);
        setLoadedChatId(chatId);
      }).catch(error => active && setNotice(message(error)));
    return () => { active = false; };
  }, [chatId]);

  useEffect(() => {
    const body = chatBody.current;
    if (body && followChat.current) body.scrollTop = body.scrollHeight;
  }, [turns, pending]);

  useEffect(() => {
    if (!projectId || view !== "projects") return;
    const timer = window.setInterval(() => {
      api<Connection>("/projects/" + projectId + "/connection").then(connection => {
        setProjects(items => items.map(item => item.id === projectId ? { ...item, connection } : item));
      }).catch(() => {});
    }, 3500);
    return () => window.clearInterval(timer);
  }, [projectId, view]);

  async function guarded(action: () => Promise<void>) {
    setNotice("");
    try { await action(); } catch (error) { setNotice(message(error)); }
  }

  async function pick(existing?: Project) {
    setMenu("");
    setActing("picker");
    try {
      await guarded(async () => {
        const selected = await api<{ id?: string }>("/projects/pick", existing ? { projectId: existing.id } : {});
        if (!selected.id) return;
        const list = await refresh();
        if (existing?.id !== projectId || !existing) {
          setProjectId(selected.id);
          setChatId(list.find(item => item.id === selected.id)?.chats[0]?.id ?? "");
          setShowTrash(false);
        }
        setCollapsed(items => items.filter(id => id !== selected.id));
      });
    } finally { setActing(""); }
  }

  function select(item: Project, nextChat = item.chats[0]?.id ?? "") {
    setProjectId(item.id);
    if (nextChat !== chatId) setDraft("");
    setChatId(nextChat);
    setShowTrash(false);
    setChatMenu("");
    setNotice("");
  }

  function openTrash() {
    setShowTrash(true);
    setChatMenu("");
    setNotice("");
  }

  async function changeTrash(item: Project, entry: Chat, trash: boolean) {
    setChatMenu("");
    setActing("trash");
    try {
      await guarded(async () => {
        const updated = await api<Chat>(`/chats/${entry.id}/${trash ? "trash" : "restore"}`, {});
        setProjects(items => items.map(project => {
          if (project.id !== item.id) return project;
          const chats = project.chats.filter(chat => chat.id !== entry.id);
          const trashedChats = (project.trashedChats ?? []).filter(chat => chat.id !== entry.id);
          if (trash) trashedChats.unshift(updated);
          else {
            chats.push(updated);
            chats.sort((left, right) => Date.parse(right.updated) - Date.parse(left.updated));
          }
          return { ...project, chats, trashedChats };
        }));
        if (trash && currentChat.current === entry.id) {
          setChatId(item.chats.find(chat => chat.id !== entry.id)?.id ?? "");
          setDraft("");
        }
        setNotice(trash ? "chatMovedToTrash" : "chatRestored");
      });
    } finally { setActing(""); }
  }

  async function newChat(item: Project) {
    setActing("chat");
    try {
      await guarded(async () => {
        const created = await createChat(item);
        select(item, created.id);
        composerInput.current?.focus();
      });
    } finally { setActing(""); }
  }

  async function createChat(item: Project) {
    const created = await api<Chat>(`/projects/${item.id}/chats`, {});
    setProjects(items => items.map(project => project.id === item.id
      ? { ...project, chats: [created, ...project.chats.filter(chat => chat.id !== created.id)] }
      : project));
    setCollapsed(items => items.filter(id => id !== item.id));
    return created;
  }

  async function connection() {
    if (!project) return;
    const id = project.id;
    const action = state === "connected" ? "disconnect" : "connect";
    setConnecting(items => [...items, id]);
    try {
      await guarded(async () => {
        const result = await api<Connection>(`/projects/${id}/${action}`, {});
        setProjects(items => items.map(item => item.id === id ? { ...item, connection: result } : item));
        if (action === "connect" && result.status === "connected" && chat && waitingTurn)
          void sendQuestion(project, waitingTurn.question, chat.id, waitingTurn.id);
      });
    } finally { setConnecting(items => items.filter(item => item !== id)); }
  }

  async function send(event: FormEvent) {
    event.preventDefault();
    if (!project || !draft.trim() || acting || (isConnecting && waitingTurn)) return;
    await sendQuestion(project, draft.trim(), chat?.id ?? "");
  }

  async function sendQuestion(project: Project, question: string, id: string, resumedTurnId?: string) {
    if (cancel.current) return;
    const controller = new AbortController();
    cancel.current = controller;
    setNotice("");
    try {
      if (!id) {
        setActing("chat");
        try {
          const created = await createChat(project);
          id = created.id;
          setProjectId(project.id);
          setChatId(id);
        } finally { setActing(""); }
      }
      if (!resumedTurnId) setDraft("");
      followChat.current = true;
      const requestState = { chatId: id, question, resumedTurnId };
      setPending({ ...requestState, status: "working", startedAt: performance.now() });
      const response = await request(`/chats/${id}/send`, "POST", resumedTurnId ? { resumeTurnId: resumedTurnId } : { question }, controller.signal);
      const reader = response.body?.pipeThrough(new TextDecoderStream()).getReader();
      if (!reader) throw new Error("responseStreamMissing");
      let buffer = "";
      let finished = false;
      while (true) {
        const part = await reader.read();
        if (part.done) break;
        buffer += part.value;
        const lines = buffer.split("\n");
        buffer = lines.pop() ?? "";
        for (const line of lines.filter(Boolean)) {
          const item = JSON.parse(line) as { type: "status" | "delta" | "done"; text?: string; turn?: Turn };
          const now = performance.now();
          if (item.type === "status") setPending({ ...requestState, status: item.text ?? "", startedAt: now });
          if (item.type === "delta") setPending(current => ({ ...requestState, status: "answering", answer: item.text,
            startedAt: current?.status === "answering" ? current.startedAt : now }));
          if (item.type === "done") {
            finished = true;
            setPending(current => current && { ...current, finishedAt: now });
          }
        }
      }
      if (!finished) throw new Error("responseStreamEnded");
    } catch (error) {
      if (!controller.signal.aborted) setNotice(message(error));
    } finally {
      if (id && currentChat.current === id) await api<Turn[]>("/chats/" + id)
        .then(items => currentChat.current === id && setTurns(items)).catch(error => setNotice(message(error)));
      cancel.current = null;
      setPending(undefined);
      refresh().catch(error => setNotice(message(error)));
    }
  }
  const currentChat = useRef(chatId);
  currentChat.current = chatId;

  async function apply() {
    if (!chat || !approving) return;
    const id = chat.id;
    const { turn, mode } = approving;
    setApproving(undefined);
    setActing("apply");
    try {
      await guarded(async () => {
        const result = await api<{ status: string }>(`/chats/${id}/${mode}/${turn.id}`, {});
        setNotice(result.status === "saved" ? "savedProject" :
          result.status === "applied" ? "appliedChange" : "reviewChangeStatus");
      });
      if (currentChat.current === id) setTurns(await api<Turn[]>("/chats/" + id));
    } catch (error) { setNotice(message(error)); }
    finally { setActing(""); }
  }

  return <div className="shell">
    <nav className="rail" aria-label={t.navigation}>
      <div className="brand"><img src="/logo" alt="PIA Automation" /><strong>TIA Assist</strong></div>
      <button aria-current={view === "projects" ? "page" : undefined} onClick={() => setView("projects")}>▱ <span>{t.projects}</span></button>
      <button aria-current={view === "settings" ? "page" : undefined} onClick={() => { setView("settings"); setMenu(""); }}>⚙ <span>{t.settings}</span></button>
    </nav>
    {view === "projects" ? <aside aria-label={t.projectList}>
      <div className="split side-title"><strong>{t.projectList}</strong>
        <button className="icon" title={t.addProject} aria-label={t.addProject} disabled={!!acting} onClick={() => void pick()}>＋</button>
      </div>
      {projects.map(item => {
        const open = !collapsed.includes(item.id);
        return <div className="project" key={item.id}>
          <div className="split project-row">
            <button className="project-label" title={item.path} aria-expanded={open}
              onClick={() => {
                if (item.id !== projectId) { select(item); setCollapsed(ids => ids.filter(id => id !== item.id)); }
                else setCollapsed(ids => open ? [...ids, item.id] : ids.filter(id => id !== item.id));
              }}><span aria-hidden>{open ? "⌄" : "›"}</span><span>{item.name}</span></button>
            <div className="menu">
              <button className="icon" aria-label={`${t.projectMenu} · ${item.name}`} aria-expanded={menu === item.id}
                onClick={() => setMenu(menu === item.id ? "" : item.id)}>•••</button>
              {menu === item.id && <div className="popover"><button disabled={!!acting} onClick={() => void pick(item)}>{t.edit}</button></div>}
            </div>
          </div>
          {open && <div className="chat-list">
            <button disabled={!!acting} onClick={() => void newChat(item)}>＋ {t.newChat}</button>
            {item.chats.map(entry => <div className="chat-row" key={entry.id}>
              <button className="chat-title" title={displayChatTitle(language, entry.title)}
                aria-current={!showTrash && entry.id === chatId ? "true" : undefined}
                onClick={() => select(item, entry.id)}>{displayChatTitle(language, entry.title)}</button>
              <div className="menu">
                <button className="icon" aria-label={`${t.chatMenu} · ${displayChatTitle(language, entry.title)}`}
                  aria-expanded={chatMenu === entry.id}
                  onClick={() => { setMenu(""); setChatMenu(chatMenu === entry.id ? "" : entry.id); }}>•••</button>
                {chatMenu === entry.id && <div className="popover">
                  <button disabled={!!acting || pending?.chatId === entry.id} onClick={() => void changeTrash(item, entry, true)}>
                    {t.moveToTrash}
                  </button>
                </div>}
              </div>
            </div>)}
          </div>}
        </div>;
      })}
      <button className="global-trash" aria-current={showTrash ? "page" : undefined} onClick={openTrash}>{t.trash}
        {trashCount > 0 && <span className="trash-count">{trashCount}</span>}
      </button>
    </aside> : <aside aria-label={t.settings}>
      <div className="side-title"><strong>{t.settings}</strong></div>
      {sections.map(key => <button key={key} className="setting-item"
        aria-current={key === section ? "page" : undefined} onClick={() => setSection(key)}>{t[key]}</button>)}
    </aside>}
    <main>
      {view === "settings" ? <>
        <header className="split header"><div><small>{t.settings}</small><h1>{t[section]}</h1></div>{languageSwitch}</header>
        <SettingsPanel key={section} section={section} language={language} />
      </> : <>
        <header className="split header">
          <div><small>{showTrash ? "" : project?.name}</small><h1>{showTrash ? t.trash : chat ? displayChatTitle(language, chat.title) : project ? t.projectOverview : t.projects}</h1></div>
          <div className="header-controls">
            {!showTrash && project && <div className="split connection">
              <div role="status" className="state"><span className={`dot ${state}`} />{
                state === "connected" ? t.connected : state === "connecting" || state === "authorization" ? t.connecting : t.disconnected}</div>
              <button className="bordered" disabled={isConnecting || state === "connecting" || state === "authorization" || acting === "apply"}
                onClick={() => void connection()}>{state === "connected" ? t.disconnect : t.connect}</button>
            </div>}
            {languageSwitch}
          </div>
        </header>
        {!showTrash && state === "action" && <div className="action" role="status"><strong>{t.actionRequired}</strong>
          <p>{translateStatus(language, project?.connection.detailCode || project?.connection.detail || "")}</p></div>}
        {!showTrash && state === "authorization" && <div className="action" role="status"><strong>{t.actionRequired}</strong><p>{t.opennessApproval}</p></div>}
        {showTrash ? <div className="settings-body">
          {notice && <p className="notice" role="status">{translateStatus(language, notice)}</p>}
          {trashCount === 0 && <p className="quiet">{t.trashEmpty}</p>}
          {projects.filter(item => item.trashedChats?.length).map(item => <section key={item.id} className="trash-project">
            <h2>{item.name}</h2>
            {item.trashedChats?.map(entry => <div className="split trash-row" key={entry.id}>
              <div>
                <strong>{displayChatTitle(language, entry.title)}</strong>
                {entry.trashedAt && <small>{t.trashedOn.replace("{date}", new Date(entry.trashedAt).toLocaleDateString(language === "de" ? "de-DE" : "en-US"))}</small>}
              </div>
              <button className="bordered" disabled={!!acting} onClick={() => void changeTrash(item, entry, false)}>{t.restoreChat}</button>
            </div>)}
          </section>)}
        </div> : <>
        <div className="chat-body" ref={chatBody} onScroll={event => {
          const body = event.currentTarget;
          followChat.current = body.scrollHeight - body.scrollTop - body.clientHeight < 80;
        }}>
          {notice && <p className="notice" role="status">{translateStatus(language, notice)}</p>}
          {!turns.length && !pending && <div className="empty-chat">
            <h2>{project ? t.howCanIHelp : t.selectProject}</h2>
            <p className="quiet">{project ? t.describeTask : t.addProjectHint}</p>
            {project && (!chatId || loadedChatId === chatId) && <div className="starter-questions" role="group" aria-label={t.starterQuestions}>
              {starterQuestions[language].map(({ title, prompt }) => <button key={title} type="button" className="bordered"
                onClick={() => {
                  setDraft(prompt);
                  composerInput.current?.focus();
                }}>{title}</button>)}
            </div>}
          </div>}
          {chat && turns.filter(turn => turn.id !== pending?.resumedTurnId).map(turn => <Message key={turn.id} turn={turn} chatId={chat.id} language={language}
            allowApply={state === "connected" && !acting && !pending}
            onApply={() => setApproving({ turn, mode: "apply" })}
            onSave={() => setApproving({ turn, mode: "save" })} />)}
          {pending?.chatId === chatId && <article className="turn">
            <div className="question"><Markdown source={pending.question} /></div>
            {pending.answer && <div className="answer"><Markdown source={pending.answer} /></div>}
            <TaskProgress pending={pending} language={language} />
          </article>}
        </div>
        <div className="composer">
          <form onSubmit={send}>
            <textarea ref={composerInput} aria-label={t.message}
              placeholder={project ? t.askProject : t.selectToChat}
              maxLength={24000} value={draft} disabled={!project}
              onChange={event => setDraft(event.currentTarget.value)}
              onKeyDown={event => {
                if (event.key === "Enter" && !event.shiftKey && !event.nativeEvent.isComposing) {
                  event.preventDefault();
                  event.currentTarget.form?.requestSubmit();
                }
              }} />
            <div className="split composer-actions">
              <small>{pending && pending.chatId !== chatId ? t.otherChatWorking : project?.name}</small>
              <div className="composer-tools">
                <ChatModelPicker language={language} />
                {pending?.chatId === chatId ? <button className="bordered" type="button" onClick={() => cancel.current?.abort()}>{t.cancel}</button>
                  : <button type="submit" className="primary" aria-label={t.send} disabled={!project || !draft.trim() || !!pending || !!acting}>↑</button>}
              </div>
            </div>
          </form>
        </div>
        </>}
      </>}
    </main>
    {approving && <dialog ref={approvalDialog} className="confirm" onCancel={() => setApproving(undefined)}>
      <h2>{approving.mode === "apply" ? t.approveGraph : t.saveProject}</h2>
      {approving.mode === "apply" ? <>
        <p>{t.reviewGraph}</p>
        <pre>{format(preview(approving.turn)?.response ?? "")}</pre>
      </> : <p>{t.confirmSave.replace("{project}", project?.name ?? "")}</p>}
      <div className="split"><button onClick={() => setApproving(undefined)}>{t.cancel}</button>
        <button className="primary" onClick={() => void apply()}>{approving.mode === "apply" ? t.confirmChange : t.saveProject}</button></div>
    </dialog>}
  </div>;
}

function ChatModelPicker({ language }: { language: Language }) {
  const t = translations[language];
  const [settings, setSettings] = useState<Settings>();
  const [open, setOpen] = useState(false);
  const [models, setModels] = useState<string[]>([]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const button = useRef<HTMLButtonElement>(null);

  useEffect(() => {
    let active = true;
    api<SettingsView>("/settings").then(result => { if (active) setSettings(result.settings); })
      .catch(error => { if (active) setError(message(error)); });
    return () => { active = false; };
  }, []);

  async function toggle() {
    setOpen(!open);
    if (open || busy) return;
    setError("");
    setBusy(true);
    try {
      const current = await api<SettingsView>("/settings");
      setSettings(current.settings);
      setModels(await api<string[]>("/settings/models", {}));
    }
    catch (error) { setError(message(error)); }
    finally { setBusy(false); }
  }

  async function update(model: string, reasoningEffort: string) {
    if (!model || busy) return;
    setBusy(true);
    setError("");
    try { setSettings(await api<Settings>("/settings/model", { model, reasoningEffort })); }
    catch (error) { setError(message(error)); }
    finally { setBusy(false); }
  }

  const model = settings?.model ?? "";
  const directEffort = settings?.reasoningEffort ?? "";
  const responses = !!settings && usesResponses(settings);
  const defaultMedium = model.startsWith("gpt-6.");
  const effortLabels: Record<string, string> = {
    low: t.effortLow, medium: t.effortMedium, high: t.effortHigh, xhigh: t.effortExtraHigh, max: t.effortMaximum
  };
  const effectiveEffort = responses ? directEffort || (defaultMedium ? "medium" : "") : "";
  const modelName = model.replace(/^gpt-(\d+(?:\.\d+)*)(?:-(sol|astra|terra|luna|mini|nano))?/i, (_match, version, variant) =>
    `GPT-${version}${variant ? " " + variant[0].toUpperCase() + variant.slice(1) : ""}`);
  const label = modelName ? [modelName, effortLabels[effectiveEffort]].filter(Boolean).join(" ") : t.selectModel;

  return <div className="chat-model" onKeyDown={event => {
    if (event.key === "Escape" && open) { setOpen(false); button.current?.focus(); }
  }}>
    <button ref={button} className="bordered model-button" type="button" aria-expanded={open}
      aria-label={`${t.changeModel} · ${label}`} onClick={() => void toggle()}>{label} ⌄</button>
    {open && <div className="model-popover">
      <label>{t.model}<select value={model} disabled={busy || models.length === 0}
        onChange={event => void update(event.currentTarget.value, "")}>
        {!model && <option value="">{t.selectModel}</option>}
        {model && !models.includes(model) && <option value={model}>{model} ({t.savedModel})</option>}
        {models.map(id => <option value={id} key={id}>{id}</option>)}
      </select></label>
      {responses && <label>{t.reasoningEffort}
        <select value={directEffort} disabled={!model || busy} onChange={event => void update(model, event.currentTarget.value)}>
          <option value="">{defaultMedium ? t.defaultMedium : t.modelDefault}</option>
          {Object.entries(effortLabels).map(([effort, label]) => <option key={effort} value={effort}>{label}</option>)}
        </select>
      </label>}
      {error && <small role="alert">{translateStatus(language, error)}</small>}
      {!error && busy && <small role="status">{t.wait}</small>}
      {!error && !busy && models.length === 0 && <small role="status">{t.noModels}</small>}
    </div>}
  </div>;
}

function preview(turn: Turn) {
  if (turn.steps.some(step => step.name === "ApplyPlcGraphStepFlagActions")) return;
  const plans = turn.steps.filter(step => step.name === "PlanPlcGraphStepFlagActions" && !step.failed);
  if (plans.length !== 1) return;
  try { if (JSON.parse(plans[0].response).status === "preview") return plans[0]; } catch { return; }
}

function format(text: string) {
  try { return JSON.stringify(JSON.parse(text), null, 2); } catch { return text; }
}

function TaskProgress({ pending, language }: { pending: PendingTurn; language: Language }) {
  const [now, setNow] = useState(() => performance.now());
  const { status, startedAt, finishedAt } = pending;
  useEffect(() => {
    if (finishedAt != null) return;
    const timer = window.setInterval(() => setNow(performance.now()), 250);
    return () => window.clearInterval(timer);
  }, [startedAt, finishedAt]);

  const seconds = Math.max(0, Math.floor(((finishedAt ?? now) - startedAt) / 1000));
  return <p className="quiet">
    <span role="status">{taskProgressLabel(language, status)}</span>{" "}<span role="timer">({seconds}s)</span>
  </p>;
}

function LazyTrace({ step, path, language }: { step: Trace; path: string; language: Language }) {
  const t = translations[language];
  const [open, setOpen] = useState(false);
  const [detail, setDetail] = useState<Trace>();
  const [error, setError] = useState("");
  const isRules = step.name === "Rules";
  const isModel = step.name === "LLM" || step.name === "Context summary" || step.name === "Working context summary";

  async function toggle(next: boolean) {
    setOpen(next);
    if (!next || detail) return;
    try { setDetail(await api<Trace>(path)); }
    catch (error) { setError(message(error)); }
  }
  return <details onToggle={event => void toggle(event.currentTarget.open)}>
    <summary>{step.name}<small>{step.failed ? `${t.error} · ` : ""}{step.durationMs} ms</small></summary>
    {open && (detail ? <>
      {isModel && <p className="quiet">{detail.usage ? <>
        {t.inputTokens.replace("{count}", detail.usage.inputTokens.toLocaleString(language))}{" · "}
        {detail.usage.cachedInputTokens == null ? t.cachedInputUnavailable :
          t.cachedInputTokens.replace("{count}", detail.usage.cachedInputTokens.toLocaleString(language))}
      </> : t.tokenUsageUnavailable}</p>}
      <h3>{isRules ? t.loadedKnowledge : t.sent}</h3><pre>{format(detail.request || (isRules ? t.noKnowledgeDocuments : ""))}</pre>
      <h3>{t.received}</h3><pre>{format(detail.response)}</pre>
    </>
      : <small role="status">{error ? translateStatus(language, error) : t.loadingDetails}</small>)}
  </details>;
}

function canSave(turn: Turn) {
  const last = turn.steps.at(-1);
  if (!last || last.name !== "CompilePlcSoftware" || last.failed ||
      !turn.steps.some(step => step.name === "ApplyPlcGraphStepFlagActions" && !step.failed)) return false;
  try { const diagnostics = JSON.parse(last.response); return diagnostics.complete && diagnostics.errorCount === 0; }
  catch { return false; }
}

function Message({ turn, chatId, language, allowApply, onApply, onSave }: {
  turn: Turn; chatId: string; language: Language; allowApply: boolean; onApply: () => void; onSave: () => void;
}) {
  const t = translations[language];
  return <article className="turn">
    <div className="question"><Markdown source={turn.question} /></div>
    {turn.compacted && <small>{t.compacted}</small>}
    <div className="answer"><Markdown source={turn.answer} /></div>
    {preview(turn) && <button className="bordered preview" disabled={!allowApply} onClick={onApply}>{t.reviewPreview}</button>}
    {canSave(turn) && <button className="bordered preview" disabled={!allowApply} onClick={onSave}>{t.saveProjectEllipsis}</button>}
    {!!turn.steps.length && <details className="trace"><summary>{t.executionLog} · {
      turn.steps.length === 1 ? t.oneStep : t.stepCount.replace("{count}", String(turn.steps.length))}</summary>
      {turn.steps.map((step, index) => <LazyTrace key={index} step={step} language={language}
        path={`/chats/${chatId}/turns/${turn.id}/steps/${index}`} />)}
    </details>}
  </article>;
}

function SettingsPanel({ section, language }: { section: Section; language: Language }) {
  const t = translations[language];
  const [config, setConfig] = useState<SettingsView>();
  const [token, setToken] = useState("");
  const [models, setModels] = useState<string[]>([]);
  const [modelsBusy, setModelsBusy] = useState(false);
  const [modelsNotice, setModelsNotice] = useState("");
  const [folder, setFolder] = useState("");
  const [capabilities, setCapabilities] = useState<Capability[]>([]);
  const [tools, setTools] = useState<Tool[]>([]);
  const [about, setAbout] = useState<Record<string, string>>({});
  const [notice, setNotice] = useState("");
  const [busy, setBusy] = useState(true);

  useEffect(() => {
    let active = true;
    async function load() {
      try {
        if (section === "llm") {
          const value = await api<SettingsView>("/settings");
          if (active) {
            setConfig(value);
            if (value.tokenConfigured && !value.error) void loadModels();
          }
        }
        if (section === "storage") { const value = await api<{ folder: string }>("/settings/location"); if (active) setFolder(value.folder); }
        if (section === "about") { const value = await api<Record<string, string>>("/about"); if (active) setAbout(value); }
        if (section === "capabilities") {
          const value = await api<Capability[]>("/capabilities");
          if (active) setCapabilities(value);
        }
        if (section === "tools" || section === "capabilities") {
          const value = await api<Tool[]>("/tools/" + (section === "tools" ? "standard" : "custom"));
          if (active) setTools(value);
        }
      } catch (error) { if (active) setNotice(message(error)); }
      finally { if (active) setBusy(false); }
    }
    void load();
    return () => { active = false; };
  }, [section]);

  async function run(action: () => Promise<void>) {
    setBusy(true);
    setNotice("");
    try { await action(); } catch (error) { setNotice(message(error)); }
    finally { setBusy(false); }
  }

  function update(key: keyof Settings, value: string | number) {
    if (config) setConfig({ ...config, settings: { ...config.settings, [key]: value } });
  }

  async function loadModels() {
    setModelsBusy(true);
    setModelsNotice("");
    try {
      const available = await api<string[]>("/settings/models", {});
      setModels(available);
      setModelsNotice(available.length ? "" : "noModels");
    } catch (error) {
      setModels([]);
      setModelsNotice(message(error));
    } finally { setModelsBusy(false); }
  }

  async function save(removeToken = false) {
    if (!config) return;
    await run(async () => {
      const saved = await api<SettingsView>("/settings", { settings: config.settings, token: removeToken ? null : token, removeToken });
      setConfig(saved);
      setToken("");
      setNotice("settingsSaved");
      if (!removeToken) void loadModels();
      else { setModels([]); setModelsNotice(""); }
    });
  }

  function toolDetails(tool: Tool) {
    return <details className="tool" key={tool.name}><summary><code>{tool.name}</code></summary>
      <p>{tool.description}</p><h3>{t.inputSchema}</h3><pre>{JSON.stringify(tool.inputSchema, null, 2)}</pre></details>;
  }

  return <div className="settings-body">
      {notice && <p role="status" className="notice">{translateStatus(language, notice)}</p>}
      {busy && <p className="quiet" role="status">{t.wait}</p>}
      {section === "llm" && config && <form onSubmit={event => { event.preventDefault(); void save(); }}>
        {config.error && <p role="alert" className="notice">{config.error}</p>}
        <label>{t.apiUrl}<input value={config.settings.apiUrl} onChange={event => update("apiUrl", event.target.value)} required /></label>
        <label>{t.model}<select value={config.settings.model} onChange={event => update("model", event.target.value)}>
          <option value="">{t.selectModel}</option>
          {config.settings.model && !models.includes(config.settings.model) &&
            <option value={config.settings.model}>{config.settings.model} ({t.savedModel})</option>}
          {models.map(model => <option value={model} key={model}>{model}</option>)}
        </select></label>
        <div className="actions">
          <button type="button" className="bordered" disabled={busy || modelsBusy} onClick={() => void loadModels()}>
            {modelsBusy ? t.loadingModels : t.refreshModels}
          </button>
          {modelsNotice && <small role="status">{translateStatus(language, modelsNotice)}</small>}
        </div>
        <label>{t.apiMode}<select value={config.settings.apiMode ?? "auto"} onChange={event => update("apiMode", event.target.value)}>
          <option value="auto">{t.automaticApiMode}</option>
          <option value="responses">Responses API</option>
          <option value="chat-completions">Chat Completions</option>
        </select></label>
        <small>{usesResponses(config.settings) ? t.usingResponses : t.usingChatCompletions}</small>
        {usesResponses(config.settings) && <label>{t.reasoningEffort}<select value={config.settings.reasoningEffort ?? ""}
          onChange={event => update("reasoningEffort", event.target.value)}>
          <option value="">{config.settings.model?.startsWith("gpt-6.") ? t.defaultMedium : t.modelDefault}</option>
          <option value="low">{t.effortLow}</option><option value="medium">{t.effortMedium}</option>
          <option value="high">{t.effortHigh}</option><option value="xhigh">{t.effortExtraHigh}</option>
          <option value="max">{t.effortMaximum}</option>
        </select></label>}
        {!usesResponses(config.settings) && (config.settings.model?.startsWith("gpt-6.2-") || config.settings.model?.startsWith("gpt-6.1-terra")) &&
          <small>{t.responsesToolRequirement}</small>}
        <label>{t.token}<input autoComplete="new-password" type="password" value={token} placeholder={config.tokenConfigured ? t.tokenSaved : t.enterToken} onChange={event => setToken(event.target.value)} /></label>
        <label>{t.tokenEnvironment}<input value={config.settings.tokenEnvironmentVariable} onChange={event => update("tokenEnvironmentVariable", event.target.value)} /></label>
        <label>{t.contextWindow}<input type="number" min={4096} max={1000000} value={config.settings.contextTokens} onChange={event => update("contextTokens", Number(event.target.value))} required /></label>
        <label>{t.toolRoundLimit}<input type="number" min={0} step={1} value={config.settings.toolRoundLimit ?? 0}
          aria-describedby="tool-round-limit-help" onChange={event => update("toolRoundLimit", Number(event.target.value))} required />
          <small id="tool-round-limit-help">{t.toolRoundLimitHelp}</small></label>
        <div className="actions">
          <button className="primary" disabled={busy}>{t.save}</button>
          <button type="button" className="bordered" disabled={busy} onClick={() => void run(async () => {
            await api("/settings/test", {}); setNotice("modelReplied");
          })}>{t.testConnection}</button>
          <button type="button" disabled={busy} onClick={() => void save(true)}>{t.removeToken}</button>
          <button type="button" disabled={busy} onClick={() => void run(async () => { await api("/settings/file/open", {}); })}>{t.openSettingsFile}</button>
        </div>
      </form>}
      {section === "storage" && <div className="stack">
        <label>{t.localStorage}<input value={folder} readOnly /></label>
        <div className="actions">
          <button className="primary" disabled={busy} onClick={() => void run(async () => {
            const result = await api<{ folder: string }>("/settings/storage/pick", {}); setFolder(result.folder);
          })}>{t.changeStorage}</button>
          <button className="bordered" disabled={busy} onClick={() => void run(async () => { await api("/settings/storage/open", {}); })}>{t.openFolder}</button>
        </div>
      </div>}
      {section === "capabilities" && capabilities.map(item => <details className="capability" key={item.name}>
        <summary>{item.name}</summary><p className="answer">{item.description}</p><small>{item.source}</small>
        {item.tools.map(name => { const tool = tools.find(tool => tool.name === name); return tool
          ? toolDetails(tool) : <p key={name}><code>{name}</code> <small>{t.noInputSchema}</small></p>; })}
      </details>)}
      {section === "tools" && tools.map(toolDetails)}
      {section === "about" && <dl>
        <dt>{t.application}</dt><dd>{about.name}</dd>
        <dt>{t.version}</dt><dd>{about.version}</dd>
        <dt>{t.build}</dt><dd>{about.build}</dd>
        <dt>{t.buildDate}</dt><dd>{about.buildDate && new Date(about.buildDate).toLocaleDateString(language === "de" ? "de-DE" : "en-US")}</dd>
        <dt>{t.runtime}</dt><dd>{about.runtime}</dd>
        <dt>{t.platform}</dt><dd>{about.platform}</dd>
      </dl>}
  </div>;
}

createRoot(document.getElementById("root")!).render(<App />);
