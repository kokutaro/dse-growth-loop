import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import {
  BookOpen, CircleCheck, ClipboardList, FilePenLine, FlaskConical,
  House, LogOut, Mail, MessagesSquare, RefreshCw, Search, Send, ShieldCheck, Trash2,
  UserRound, UserRoundPlus, UserRoundSearch, X,
} from 'lucide-react';
import { CaseCard, Empty, Go, Head, Home, Invitations, Pill, Privacy, Rooms, Tasks, type Activity, type Draft } from './workspace-pages';
import { initializeAuth, endAuth, type AppConfig } from './auth';
import {apiFetch as fetch,workflowHref,workflowStorageKey} from './workflow-context';
import { IdentityDisclosure } from './identity-disclosure';
import { Profiles } from './profiles';
import { Documents } from './documents';
import { Knowledge } from './knowledge';
import { BusinessAnalysisPanel } from './business-analysis';
import { friendlyError, readPages, workspaceApi, WorkspaceError, type Api, type Challenge, type RoomRow, type InvitationRow, type MessageRow, type WorkspaceCase, type WorkspaceCapabilities } from './workspace-api';
import './workspace.css';

const menus = [
  { to: 'home', icon: House, label: 'ホーム', short: 'ホーム' },
  { to: 'tasks', icon: ClipboardList, label: '自分の課題・相談', short: '課題・相談' },
  { to: 'invitations', icon: Mail, label: '参加依頼', short: '参加依頼' },
  { to: 'rooms', icon: MessagesSquare, label: '活動ルーム', short: 'ルーム' },
  { to: 'knowledge', icon: BookOpen, label: '事例・ナレッジ', short: '事例' },
];
const detailTitles: Record<string, string> = {
  profile: 'マイページ', compose: '課題・相談を投稿する', room: '活動ルーム', invitation: '参加依頼', case: '事例の詳細',
};
type Case = WorkspaceCase;
const blankDraft = (id: string): Draft => ({ id, title: '', detail: '', key: crypto.randomUUID() });
const href = (page: string) => `#${page}`;

function Navigation({ current, invitations }: { current: string; invitations: number }) {
  return <aside>
    <nav id="menu" aria-label="メインメニュー">
      {menus.map(({ to, icon: Icon, label, short }) => {
        const count = to === 'invitations' ? invitations : 0;
        return <a key={to} href={href(to)} aria-current={current === to ? 'page' : undefined}
          aria-label={count ? `${label} ${count}件` : label}>
          <Icon size={21} aria-hidden="true" />
          <span className="menu-label">{label}</span><span className="menu-short">{short}</span>
          {count > 0 && <span className="count">{count > 99 ? '99+' : count}</span>}
        </a>;
      })}
    </nav>
  </aside>;
}

export function WorkspaceApp() {
  const [config, setConfig] = useState<AppConfig>();
  const [error, setError] = useState('');
  const [ended, setEnded] = useState(false);
  useEffect(() => {
    let active = true;
    void fetch('/api/config').then(async response => {
      if (!response.ok) throw new Error();
      const value = await response.json(); await initializeAuth(value);
      if (active) setConfig(value);
    }).catch(() => { if (active) setError('接続設定を読み込めませんでした。ページを再読み込みしてください。'); });
    return () => { active = false; };
  }, []);
  async function logout() { setEnded(true); try { await endAuth(); } catch { setError('Microsoft のログアウトを完了できませんでした。再ログイン時にアカウントを確認してください。'); } }
  return <>
    <a className="skip" href="#stage" onClick={event => {
      event.preventDefault();
      document.getElementById('stage')?.focus({ preventScroll: true });
      window.scrollTo({ top: 0, behavior: 'instant' });
    }}>本文へ移動</a>
    <header className="topbar">
      <a href="#home" className="brand"><img alt="" src="/loop.svg" width="40" height="40" />DSE Growth Loop</a>
      <div className="header-right">
        {config?.mode === 'Demo' && <span className="preview-label">
          <FlaskConical size={15} aria-hidden="true" /><span>ローカル・ダミーデータ</span><span>デモ</span>
        </span>}
        {config?.mode === 'Azure' && !ended && <button className="logout" onClick={() => void logout()} aria-label="ログアウト" title="ログアウト">
          <LogOut size={19} aria-hidden="true" /><span>ログアウト</span>
        </button>}
        {config && !ended && <a className="profile-link" href="#profile" aria-label="マイページを開く" title="マイページを開く">
          <span className="avatar"><UserRound size={20} aria-hidden="true" /></span><span>マイページ</span>
        </a>}
      </div>
    </header>
    {config && !ended ? <Workspace config={config} /> : <main id="stage" tabIndex={-1}>
      <div className="stage">
        {ended && <h1>接続を終了しました</h1>}
        {error && <p role="alert">{error}</p>}
        {ended || error ? <button onClick={() => location.reload()}>
          <RefreshCw size={17} aria-hidden="true" />{ended ? 'ログインし直す' : 'ページを再読み込み'}
        </button> : <p role="status">接続設定を読み込み中…</p>}
      </div>
    </main>}
  </>;
}
function Workspace({ config }: { config: AppConfig }) {
  const [route, setRoute] = useState(location.hash.slice(1) || 'home');
  const [person, setPerson] = useState('demo-person-01');
  const [activities, setActivities] = useState<Activity[]>([]);
  const [drafts, setDrafts] = useState<Record<string, Draft>>({});
  const [cases, setCases] = useState<Case[]>([]);
  const [error, setError] = useState(''), [notice, setNotice] = useState(''), [loading, setLoading] = useState(false);
  const [ready, setReady] = useState(false);
  const requestVersion = useRef(0);
  const { api, controller } = useMemo(() => {
    const controller = new AbortController();
    return { api: workspaceApi(config, person, controller.signal), controller };
  }, [config, person]);
  useEffect(() => () => controller.abort(), [controller]);
  const [page, id] = route.split('/');
  const stage = useRef<HTMLElement>(null);
  // Keep keyboard focus on the chosen filter when switching tabs within a list.
  const screen = page === 'tasks' || page === 'rooms' ? page : route;
  useEffect(() => {
    function change() { setRoute(location.hash.slice(1) || 'home'); setNotice(''); setError(''); }
    addEventListener('hashchange', change); return () => removeEventListener('hashchange', change);
  }, []);
  useEffect(() => {
    stage.current?.focus({ preventScroll: true });
    window.scrollTo({ top: 0, behavior: 'instant' });
    document.title = `DSE Growth Loop｜${menus.find(m => m.to === page)?.label ?? detailTitles[page] ?? '相談'}`;
  }, [screen, page]);
  const load = useCallback(async () => {
    const version = ++requestVersion.current; setLoading(true); setError('');
    try {
      const capability = await api<WorkspaceCapabilities>('/workspace/capabilities');
      if (version !== requestVersion.current) return;
      if (capability.contractVersion !== 'anonymous-workspace-v1' || !capability.available ||
          !capability.structuredIdentifiersRemoved || !capability.roomLocalAliases ||
          !capability.opaqueOperationIds || capability.legacyApiIsolation !== 'operator-or-development') {
        setReady(false); setActivities([]); setCases([]); return;
      }
      const challenges = await readPages<Challenge>(api, '/workspace/challenges');
      const rooms = await readPages<RoomRow>(api, '/workspace/rooms');
      const invitations = await readPages<InvitationRow>(api, '/workspace/invitations');
      const publicCases = await api<{ items: Case[] }>('/workspace/knowledge');
      const next: Activity[] = challenges.map(challenge => ({ challenge, owner: challenge.isOwner, session: rooms.find(r => r.challenge.id === challenge.id), participation: invitations.find(i => i.challengeId === challenge.id) }));
      for (const invitation of invitations) if (!next.some(a => a.challenge.id === invitation.challengeId)) next.push({ challenge: { id: invitation.challengeId, roomId: invitation.roomId, title: invitation.title, summary: invitation.summary, status: invitation.status, isOwner: false, etag: invitation.etag }, owner: false, participation: invitation });
      for (const room of rooms) if (!next.some(a => a.challenge.id === room.challenge.id)) next.push({ challenge: room.challenge, owner: room.isOwner, session: room, participation: room.participation });
      // Show counts and empty states only after the first authorized list load completes.
      if (version === requestVersion.current) { setActivities(next); setCases(publicCases.items); setReady(true); }
    } catch (e) { if (version === requestVersion.current) { setActivities([]); setCases([]); setReady(false); setError(friendlyError(e)); } }
    finally { if (version === requestVersion.current) setLoading(false); }
  }, [api]);
  useEffect(() => { void load(); return () => { requestVersion.current++; }; }, [load]);
  // Consume the draft URL after a confirmed API creation, including Back/Forward revisits.
  const draftKey = id || 'new';
  const draft = drafts[`${person}:${draftKey}`] ?? blankDraft(draftKey);
  useEffect(() => {
    if (page !== 'compose') return;
    if (draft.posted) {
      const destination = `room/${draft.posted}`;
      history.replaceState(null, '', href(destination)); setRoute(destination);
      setNotice('相談を投稿しました。');
    } else if (id && !id.startsWith('new-') && !drafts[`${person}:${id}`]) {
      history.replaceState(null, '', '#tasks'); setRoute('tasks'); setNotice('この下書きは見つかりません。');
    }
  }, [page, id, draft.posted, drafts, person]);
  const mine = activities.filter(a => a.owner);
  const invites = activities.filter(a => !a.owner && a.participation?.status === 'requested');
  const rooms = activities.filter(a => a.session);
  const ongoing = rooms.filter(a => a.session?.status !== 'closed');
  const myDrafts = Object.entries(drafts)
    .filter(([key, d]) => key.startsWith(person + ':') && !d.posted && (d.title.trim() || d.detail.trim()))
    .map(([, draft]) => draft);
  const selected = activities.find(a => a.challenge.id === id);
  const menuPage = ({ compose: 'tasks', invitation: 'invitations', room: 'rooms', case: 'knowledge' } as Record<string, string>)[page] ?? page;
  const go = (to: string) => { location.hash = to; };
  function updateDraft(value: Draft) { setDrafts(old => ({ ...old, [`${person}:${draftKey}`]: value })); }
  function saveDraft() {
    const key = id || crypto.randomUUID();
    setDrafts(old => ({ ...old, [`${person}:${key}`]: { ...draft, id: key, saved: true }, ...(id ? {} : { [`${person}:new`]: blankDraft('new') }) }));
    go('tasks/drafts');
  }
  function changePerson(value: string) {
    controller.abort(); requestVersion.current++; setReady(false);
    setPerson(value); setActivities([]); setCases([]); setError(''); setNotice(''); go('home');
  }
  const refresh = <button className="refresh" onClick={() => void load()} disabled={loading}>
    <RefreshCw size={16} aria-hidden="true" />{loading ? '更新中…' : '最新の状態を読み込む'}
  </button>;
  return <div className="shell">
    <div className="rail">
      <Navigation current={menuPage} invitations={invites.length} />
      <section className="rail-bottom" aria-label="検証用の設定">
        {config.mode === 'Demo' && <label>
          ローカル検証の役割
          <select aria-label="ローカル検証の役割" value={person} onChange={e => changePerson(e.target.value)}>
            <option value="demo-person-01">相談者（架空）</option>
            <option value="demo-person-02">協力者（架空）</option>
            <option value="demo-person-03">別の協力者（架空）</option>
          </select>
        </label>}
        <a href={workflowHref('/validation.html')}><FlaskConical size={17} aria-hidden="true" />既存機能の検証画面</a>
      </section>
    </div>
    <main id="stage" tabIndex={-1} ref={stage}>
      <div className="stage">
        <div role="status" aria-live="polite" id="toast">{notice && <><CircleCheck size={18} aria-hidden="true" />{notice}</>}</div>
        {error && <p role="alert">{error}</p>}
        {!ready && page !== 'profile' ? <>
          <Head title={menus.find(m => m.to === menuPage)?.label ?? '相談'} />
          <div className="panel">
            <h2>匿名で安心して協力できるよう、接続を準備しています</h2>
            <p>匿名での利用と閲覧権限を確認できるまで、相談・依頼・会話は開けません。</p>
            <Go to="profile">マイページへ</Go>
          </div>
        </> : <>
          {page === 'home' && <Home drafts={myDrafts} invites={invites} ongoing={ongoing} cases={cases} refresh={refresh} />}
          {page === 'tasks' && <Tasks route={route} drafts={myDrafts} mine={mine} />}
          {page === 'compose' && !draft.posted && (!id || id.startsWith('new-') || !!drafts[`${person}:${id}`]) &&
            <Composer demo={config.mode === 'Demo'} key={`${person}:${draftKey}`} draft={draft}
              update={updateDraft} saveDraft={saveDraft} api={api} onPosted={async challenge => {
                updateDraft({ ...draft, posted: challenge.id, pending: false });
                await load();
                if (location.hash === href(route)) go(`room/${challenge.id}`);
              }} />}
          {page === 'invitations' && <Invitations invites={invites} />}
          {page === 'invitation' && (selected ? <Invitation activity={selected} api={api} onChanged={async accepted => {
            await load(); go(accepted ? `room/${selected.challenge.id}` : 'invitations');
          }} /> : <Missing loading={loading} />)}
          {page === 'rooms' && <Rooms rooms={id === 'ongoing' ? ongoing : rooms} ongoingOnly={id === 'ongoing'} />}
          {page === 'room' && (selected?.session ?
            <Room key={`${person}:${id}`} activity={selected} api={api} person={person} config={config} onChanged={load} />
            : <Missing loading={loading} />)}
          {page === 'knowledge' && <CaseLibrary api={api} initial={cases} />}
          {page === 'case' && <CaseDetail api={api} id={id} key={`${person}:${id}`} />}
          {page === 'profile' && <>
            <Head title="マイページ" lead="職歴やスキルを登録するには「文書を取り込む」からファイルを選んでください。" />
            <div className="notice">このページは自分用です。実名開示・事例公開の同意は活動ごとに確認します。</div>
            <Profiles key={`profile:${person}`} config={config} person={person} />
            <Documents key={`documents:${person}`} config={config} person={person} />
            <BusinessAnalysisPanel key={`analysis:${person}`} api={api} />
          </>}
          {!menus.some(m => m.to === page) && !Object.hasOwn(detailTitles, page) && <Missing loading={false} />}
        </>}
        {(page !== 'home' || !ready) && <div className="workspace-refresh">{refresh}</div>}
        <footer className="privacy-foot">
          <ShieldCheck size={18} aria-hidden="true" />
          <span>活動中は匿名です。実名開示と事例公開には、それぞれ参加者全員の同意が必要です。</span>
        </footer>
      </div>
    </main>
  </div>;
}
function Missing({ loading }: { loading: boolean }) { return <><Head title={loading ? '読み込み中…' : '対象を開けません'} /><p>{loading ? '最新の参加状態を確認しています。' : '参加状態が変わったか、対象が見つかりません。最新の状態を読み込んでください。'}</p><Go to="home">ホームへ</Go></>; }
function Composer({ demo, draft, update, saveDraft, api, onPosted }: { demo: boolean; draft: Draft; update: (d: Draft) => void; saveDraft: () => void; api: Api; onPosted: (r: Challenge) => void }) {
  const [discard, setDiscard] = useState(false);
  const submitting = useRef(false);
  const locked = draft.pending || draft.uncertain;
  const empty = !draft.title.trim() && !draft.detail.trim();
  function edit(changes: Partial<Draft>) {
    update({ ...draft, ...changes, key: crypto.randomUUID(), error: undefined });
    setDiscard(false);
  }
  async function post() {
    if (submitting.current || draft.pending || draft.posted) return;
    if (!draft.title.trim() || !draft.detail.trim()) {
      update({ ...draft, error: 'タイトルと相談内容を入力してください。空白だけでは投稿できません。' });
      return;
    }
    submitting.current = true;
    setDiscard(false);
    update({ ...draft, pending: true, uncertain: false, error: undefined });
    try {
      const row = await api<Challenge>('/workspace/challenges', 'POST', {
        title: draft.title.trim(), summary: draft.detail.trim(),
      }, draft.key);
      onPosted(row);
    } catch (e) {
      const rejected = e instanceof WorkspaceError && [400, 401, 403, 404, 409, 412, 422, 429].includes(e.status);
      update({ ...draft, pending: false, uncertain: !rejected, error: friendlyError(e) });
      submitting.current = false;
    }
  }
  return <>
    <Head title={draft.saved ? '下書きの編集' : '課題・相談を投稿する'}
      lead="まだ整理できていなくても大丈夫です。相談したい点から書いてみましょう。" />
    <form className="panel composer" onSubmit={e => { e.preventDefault(); void post(); }}>
      <div className="field-heading">
        <label htmlFor="title">課題のタイトル</label>
        <small id="title-count">{draft.title.length} / 150</small>
      </div>
      <input id="title" required maxLength={150} disabled={locked} value={draft.title} aria-describedby="title-count"
        onChange={e => edit({ title: e.target.value })} placeholder="例：調査記録の引き継ぎについて" />
      <div className="field-heading">
        <label htmlFor="detail">困っていること・相談したいこと</label>
        <small id="detail-count">{draft.detail.length} / 2000</small>
      </div>
      <textarea id="detail" required maxLength={2000} disabled={locked} value={draft.detail} aria-describedby="detail-count"
        onChange={e => edit({ detail: e.target.value })} placeholder="今の状況や、すでに試したことを書いてください。" />
      <Privacy />
      {draft.error && <p role="alert">{draft.error}</p>}
      {draft.uncertain && <p role="status">投稿の結果を確認できていません。同じ内容で再確認すると、重複を防げます。</p>}
      <div className="actions">
        <button className="primary" disabled={draft.pending}>
          <Send size={17} aria-hidden="true" />
          {draft.pending ? '保存を確認中…' : draft.uncertain ? '同じ内容で投稿を再確認' : demo ? '匿名名で投稿する（ローカル）' : '匿名名で投稿する'}
        </button>
        <button type="button" disabled={locked || empty} onClick={saveDraft}>
          <FilePenLine size={17} aria-hidden="true" />下書きにする
        </button>
        <button type="button" disabled={locked || (!draft.title && !draft.detail)} className="danger" aria-expanded={discard} onClick={() => setDiscard(true)}>
          <Trash2 size={17} aria-hidden="true" />未保存の入力を破棄
        </button>
      </div>
      {discard && <div className="notice" role="group" aria-label="入力の破棄確認">
        <p>この下書きのタイトルと相談内容を消去しますか？</p>
        <button type="button" onClick={() => setDiscard(false)}>入力を続ける</button>{' '}
        <button type="button" className="danger" onClick={() => { update(blankDraft(draft.id)); setDiscard(false); }}>破棄する</button>
      </div>}
      <small>下書きは画面を移動しても残りますが、ページを再読み込みすると消えます。
        {demo && '投稿はローカルに保存され、外部に通知されません。'}</small>
    </form>
  </>;
}
function Invitation({ activity, api, onChanged }: { activity: Activity; api: Api; onChanged: (accepted: boolean) => Promise<void> }) {
  const [busy, setBusy] = useState(false), [error, setError] = useState('');
  const key = useRef(crypto.randomUUID());
  async function decide(decision: string) {
    setBusy(true); setError('');
    try {
      const { items } = await api<{ items: InvitationRow[] }>('/workspace/invitations');
      const own = items.find(p => p.id === activity.participation?.id);
      if (!own || own.status !== 'requested') { await onChanged(own?.status === 'accepted'); return; }
      await api(`/workspace/invitations/${own.id}`, 'PATCH', { decision }, key.current, own.etag);
      await onChanged(decision === 'accepted');
    } catch (e) { setError(friendlyError(e)); }
    finally { setBusy(false); }
  }
  return <><Go to="invitations" back>参加依頼一覧へ</Go><Head title={activity.challenge.title} /><div className="panel"><Pill>{activity.participation?.status === 'requested' ? '回答待ち' : '回答済み'}</Pill><h2>相談したいこと</h2><p className="preserve-lines">{activity.challenge.summary}</p><Privacy /><p>「参加する」で活動を開始します。依頼者の追加承認は不要です。実名・所属の開示への同意にはなりません。</p>{error && <p role="alert">{error}</p>}<div className="actions"><button className="primary" disabled={busy || activity.participation?.status !== 'requested'} onClick={() => void decide('accepted')}>参加する</button><button disabled={busy || activity.participation?.status !== 'requested'} onClick={() => void decide('declined')}>今回は辞退する</button></div></div></>;
}
function Room({ activity, api, person, config, onChanged }: { activity: Activity; api: Api; person: string; config: AppConfig; onChanged: () => Promise<void> }) {
  const path = `/workspace/rooms/${activity.session!.id}`;
  const [session, setSession] = useState(activity.session!);
  const [accessError, setAccessError] = useState('');
  const [messages, setMessages] = useState<MessageRow[]>();
  const [text, setText] = useState(''), [sendError, setSendError] = useState('');
  const [action, setAction] = useState<'send' | 'find' | 'invite' | 'close' | 'refresh'>();
  const busy = !!action;
  const closed = session.status === 'closed';
  const [confirmClose, setConfirmClose] = useState(false), [closeError, setCloseError] = useState('');
  const messageList = useRef<HTMLUListElement>(null);
  const followLatest = useRef(true);
  const lastMessageId = messages?.at(-1)?.id;
  useLayoutEffect(() => {
    const list = messageList.current;
    if (list && followLatest.current) list.scrollTop = list.scrollHeight;
  }, [lastMessageId]);

  const pending = useRef<{ body: string; key: string; clientMessageId: string } | undefined>(undefined);
  const active = useRef(true), lock = useRef(false);
  const [pendingState, setPendingState] = useState(false);
  const request = useRef(0);
  // A server-authorized room-local self alias is stable across reloads and cannot
  // restore another account's outbox. Never substitute the fixed client Demo ID.
  const selfAlias = activity.session!.participants.find(p => p.isSelf)?.aliasId;
  const storageKey = config.mode === 'Demo' ? workflowStorageKey(`dse-workspace-outbox:${config.tenantId}:${person}:${activity.session!.id}`)
    : selfAlias ? workflowStorageKey(`dse-workspace-outbox:v2:Azure:${config.tenantId}:${activity.session!.id}:${selfAlias}`) : undefined;
  useEffect(() => {
    pending.current = undefined; setText(''); setPendingState(false);
    if (!storageKey) return;
    try { const saved = JSON.parse(sessionStorage.getItem(storageKey) ?? 'null'); if (saved?.body && saved?.key && saved?.clientMessageId) { pending.current = saved; setText(saved.body); setPendingState(true); } } catch { /* Invalid local pending data is not a saved message. */ }
  }, [storageKey]);
  const refresh = useCallback(async () => {
    const generation = ++request.current;
    try {
      const current = await api<RoomRow>(path);
      const all = await readPages<MessageRow>(api, `${path}/messages?afterSequence=0`);
      if (!active.current || generation !== request.current) return;
      // Check the scroll position before the next messages change the height.
      const list = messageList.current;
      followLatest.current = !list || list.scrollHeight - list.scrollTop - list.clientHeight <= 48;
      setSession(current); setMessages(all); setAccessError('');
      if (pending.current && all.some(m => m.clientMessageId === pending.current?.clientMessageId && m.body === pending.current?.body)) {
        followLatest.current = true;
        pending.current = undefined;
        setPendingState(false); setText(''); setSendError('');
        if (storageKey) sessionStorage.removeItem(storageKey);
      }
    } catch (e) {
      if (!active.current || generation !== request.current) return;
      setMessages(undefined);
      setAccessError(friendlyError(e));
    }
  }, [api, path, storageKey]);
  useEffect(() => {
    active.current = true; void refresh();
    const timer = setInterval(() => void refresh(), 10000);
    return () => { active.current = false; request.current++; clearInterval(timer); };
  }, [refresh]);

  async function refreshChat() {
    setAction('refresh');
    setSendError('');
    try { await refresh(); }
    finally { setAction(undefined); }
  }
  async function send() {
    if (lock.current || busy || closed) return;
    if (!storageKey) { setSendError('本人の参加状態を確認できません。最新の状態を読み込んでください。'); return; }
    lock.current = true; setAction('send'); setSendError('');
    const message = pending.current ?? { body: text.trim(), clientMessageId: crypto.randomUUID(), key: crypto.randomUUID() };
    pending.current = message; setPendingState(true);
    try {
      sessionStorage.setItem(storageKey, JSON.stringify(message));
      const current = await api<RoomRow>(path);
      await api(`${path}/messages`, 'POST', { body: message.body, clientMessageId: message.clientMessageId }, message.key, current.etag);
      if (active.current) await refresh();
    } catch (e) {
      if (!active.current) return;
      if (e instanceof WorkspaceError && [400, 422].includes(e.status)) {
        pending.current = undefined; setPendingState(false); sessionStorage.removeItem(storageKey);
      }
      setSendError(friendlyError(e));
    } finally {
      lock.current = false;
      if (active.current) setAction(undefined);
    }
  }

  type Candidate = { token: string; aliasLabel: string; matchingRoutes: string[] };
  const routeNames: Record<string, string> = {
    probability: '分野', terms: 'キーワード', noul: '経験', specificSkills: 'スキル',
  };
  const [candidates, setCandidates] = useState<Candidate[]>([]);
  const [inviteNotice, setInviteNotice] = useState(''), [inviteError, setInviteError] = useState('');
  async function findCandidates() {
    setAction('find'); setInviteError(''); setInviteNotice(''); setCandidates([]);
    try {
      const { items } = await api<{ items: Candidate[] }>(`/workspace/challenges/${activity.challenge.id}/candidates`);
      setCandidates(items);
      setInviteNotice(items.length ? `協力候補が${items.length}人見つかりました。` : '現在、新たに参加を依頼できる候補はいません。');
    } catch (e) { setInviteError(friendlyError(e)); }
    finally { setAction(undefined); }
  }
  async function invite(candidate: Candidate) {
    if (lock.current) return;
    lock.current = true; setAction('invite'); setInviteError(''); setInviteNotice(`${candidate.aliasLabel}に参加を依頼中…`);
    try {
      const current = await api<RoomRow>(path);
      await api(`${path}/invitations`, 'POST', { candidateToken: candidate.token }, crypto.randomUUID(), current.etag);
      setCandidates([]);
      setInviteNotice(`${candidate.aliasLabel}に参加を依頼しました。`);
      await refresh();
    } catch (e) {
      setInviteNotice('');
      if (e instanceof WorkspaceError && ['CANDIDATE_EXPIRED', 'SOURCE_REVOKED'].includes(e.code)) {
        setCandidates([]);
        setInviteError('候補の情報が変わりました。もう一度、匿名の候補を確認してください。');
      } else {
        setInviteError(friendlyError(e));
      }
    } finally {
      lock.current = false; setAction(undefined);
    }
  }
  async function close() {
    setAction('close'); setCloseError('');
    try {
      const current = await api<RoomRow>(path);
      await api(path, 'PATCH', { status: 'closed', aiAssistance: current.aiAssistance }, crypto.randomUUID(), current.etag);
      await refresh(); await onChanged(); setConfirmClose(false);
    } catch (e) { setCloseError(friendlyError(e)); }
    finally { setAction(undefined); }
  }

  if (accessError) return <>
    <Missing loading={false} />
    <p role="alert">{accessError}</p>
    <button disabled={busy} onClick={() => void refreshChat()}>参加状態を再確認</button>
  </>;

  return <>
    <Go to="rooms" back>活動ルーム一覧へ</Go>
    <Head title={session.challenge.title} />
    <div className="status-line">
      <Pill teal={!closed && session.participantCount > 1}>
        {closed ? '完了' : session.participantCount > 1 ? '活動中' : '参加待ち'}
      </Pill>
      <span className="tag">{session.isOwner ? '相談した活動' : '協力している活動'}</span>
    </div>
    <Privacy />
    {session.isOwner && !closed && (
      <details className="panel room-invite">
        <summary><UserRoundPlus size={18} aria-hidden="true" />匿名で協力を依頼する</summary>
        <p>相談に関連する経験を持つ人を、この活動内の匿名名で表示します。</p>
        <button disabled={busy} onClick={() => void findCandidates()}>
          <UserRoundSearch size={18} aria-hidden="true" />
          {action === 'find' ? '候補を確認中…' : '匿名の候補を確認'}
        </button>
        {inviteError && <p role="alert">{inviteError}</p>}
        {inviteNotice && <p role="status" className="result-note">{inviteNotice}</p>}
        {!!candidates.length && (
          <div className="list">
            {candidates.map(candidate => (
              <article className="list-row" key={candidate.token}>
                <div>
                  <h3>{candidate.aliasLabel}</h3>
                  <p>{candidate.matchingRoutes.map(route => routeNames[route]).filter(Boolean).join('・') || '相談内容'}が一致</p>
                </div>
                <button disabled={busy} onClick={() => void invite(candidate)}>
                  <UserRoundPlus size={18} aria-hidden="true" />{candidate.aliasLabel}に参加依頼
                </button>
              </article>
            ))}
          </div>
        )}
      </details>
    )}
    <div className="split">
      <div className="panel">
        <div className="chat-header">
          <h2>活動の会話</h2>
          <button disabled={busy} onClick={() => void refreshChat()}>
            <RefreshCw size={18} aria-hidden="true" />
            {action === 'refresh' ? '更新中…' : '会話を更新'}
          </button>
        </div>
        <p className="subtle">
          {session.participants.map(p => p.aliasLabel).join(' / ')}
          {closed ? ' · 完了した活動の会話は閲覧のみです。' : session.participantCount > 1 ? ' · 参加者だけが閲覧できます。' : ' · 協力者の参加待ち'}
        </p>
        <ul ref={messageList} className="chat-messages" aria-label="保存済みの会話" aria-busy={!messages}>
          {messages?.map(m => (
            <li key={m.id} className={m.isSelf ? 'mine' : undefined}>
              <strong>{m.authorType === 'ai' ? 'AI支援' : m.authorAliasLabel}{m.isSelf && '（あなた）'}</strong>
              <p>{m.body}</p>
              <small>保存済み</small>
            </li>
          ))}
        </ul>
        {!messages && <p className="subtle" role="status">会話を読み込み中…</p>}
        {messages?.length === 0 && (
          <p className="subtle">まだメッセージはありません。{!closed && '相談の状況を共有しましょう。'}</p>
        )}
        <form className="room-message" onSubmit={e => { e.preventDefault(); void send(); }}>
          <label htmlFor="message">メッセージ</label>
          <textarea id="message" required maxLength={8000} value={text} readOnly={pendingState}
            disabled={busy || closed} onChange={e => setText(e.target.value)} />
          {sendError && <p role="alert">{sendError}</p>}
          <div className="actions">
            <button className="primary" disabled={busy || closed || !text.trim()}>
              <Send size={18} aria-hidden="true" />
              {action === 'send' ? '保存を確認中…' : pendingState ? '同じ内容で保存を再確認' : config.mode === 'Demo' ? '送信する（ローカル）' : '送信する'}
            </button>
          </div>
          {pendingState && action !== 'send' && <p role="status">未保存（結果未確認）。同じキーで再試行し、重複を防ぎます。</p>}
        </form>
      </div>
      <div>
        <div className="panel">
          <h2>今回の相談</h2>
          <p className="preserve-lines">{session.challenge.summary}</p>
          <IdentityDisclosure api={api} roomId={session.id} />
          {session.isOwner && !closed && <>
            <h2>活動を終える</h2>
            <button disabled={busy} aria-expanded={confirmClose} onClick={() => setConfirmClose(true)}>活動を完了する</button>
            {confirmClose && (
              <div className="notice">
                <p>活動を完了すると会話は閲覧のみになります。</p>
                {closeError && <p role="alert">{closeError}</p>}
                <button disabled={busy} onClick={() => { setConfirmClose(false); setCloseError(''); }}>続ける</button>{' '}
                <button disabled={busy} onClick={() => void close()}>{action === 'close' ? '処理中…' : '完了を確定'}</button>
              </div>
            )}
          </>}
        </div>
      </div>
    </div>
    <details className="panel">
      <summary>振り返りと事例公開</summary>
      <p>実名開示とは別に、要約の版と公開範囲について双方の同意が必要です。要約を編集すると公開同意と承認が取り消されます。</p>
      <Knowledge anonymous api={api} sid={session.id} owner={session.isOwner} sessionEtag={session.etag} onChanged={() => void onChanged()} />
    </details>
  </>;
}
function CaseLibrary({ api, initial }: { api: Api; initial: Case[] }) {
  const [query, setQuery] = useState('');
  const [search, setSearch] = useState<{ term: string }>();
  const [results, setResults] = useState<Case[]>([]);
  const [error, setError] = useState(''), [busy, setBusy] = useState(false);
  const input = useRef<HTMLInputElement>(null);
  const items = search ? results : initial;
  useEffect(() => {
    if (!search) return;
    let active = true;
    setBusy(true); setResults([]); setError('');
    void api<{ items: Case[] }>(`/workspace/knowledge?query=${encodeURIComponent(search.term)}`)
      .then(value => { if (active) setResults(value.items); })
      .catch(() => { if (active) setError('事例を取得できませんでした。再試行してください。'); })
      .finally(() => { if (active) setBusy(false); });
    return () => { active = false; };
  }, [api, initial, search]);
  function clearSearch() {
    setQuery(''); setSearch(undefined); setBusy(false); setError('');
    input.current?.focus();
  }
  return <>
    <Head title="事例・ナレッジ" lead="ほかの人が課題をどう解決したか、公開された事例から探せます。" />
    <form className="search" onSubmit={e => {
      e.preventDefault();
      if (!query.trim()) clearSearch();
      else { setBusy(true); setSearch({ term: query.trim() }); }
    }}>
      <label htmlFor="case-search">事例を検索</label>
      <div className="search-field">
        <input id="case-search" ref={input} maxLength={200} value={query}
          onChange={e => e.target.value ? setQuery(e.target.value) : clearSearch()} placeholder="例：引き継ぎ、レビュー" />
        {query && <button type="button" aria-label="検索をクリア" onClick={clearSearch}><X size={18} aria-hidden="true" /></button>}
      </div>
      <button className="primary" disabled={busy || !query.trim()}><Search size={18} aria-hidden="true" />事例を探す</button>
    </form>
    {error && <p role="alert">{error}</p>}
    <div role="status">
      {busy && <p>事例を検索中…</p>}
      {!items.length && !busy && !error && <Empty icon={search ? Search : BookOpen}
        text={search ? '一致する事例はありません。別の言葉でお試しください。' : '公開済みの事例はまだありません。'} />}
      {!busy && !!items.length && search && <p>「{search.term}」の検索結果 {items.length}件</p>}
    </div>
    <div className="cards">{items.map(c => <CaseCard key={c.id} item={c} />)}</div>
    <p className="subtle">公開を許可された現在の版だけを表示します。原会話と個人プロフィールへのリンクは表示しません。</p>
  </>;
}
function CaseDetail({ api, id }: { api: Api; id: string }) {
  const [row, setRow] = useState<Case>(), [error, setError] = useState('');
  useEffect(() => {
    let active = true; setRow(undefined); setError('');
    async function load() {
      try { const item = await api<Case>(`/workspace/knowledge/${id}`); if (active) { setRow(item); setError(''); } }
      catch { if (active) { setRow(undefined); setError('この事例は公開が撤回されたか、現在は取得できません。'); } }
    }
    void load(); const timer = setInterval(() => void load(), 5000);
    return () => { active = false; clearInterval(timer); };
  }, [id, api]);
  return <><Go to="knowledge" back>事例一覧へ</Go>{error ? <p role="alert">{error}</p> : row ? <><Head title={row.title} /><article className="panel case-body"><h2>取り組んだこと</h2>{row.sections.map(section => <p key={section.field}>{section.text}</p>)}<div className="privacy"><ShieldCheck size={20} aria-hidden="true" />事例の公開と実名開示には、それぞれ別の同意が必要です。</div><Go to="compose" primary>この知見を参考に相談する</Go></article></> : <p role="status">事例を読み込み中…</p>}</>;
}
