import type { ReactNode } from 'react';
import {
  ArrowLeft, ArrowRight, BookOpen, ChevronRight, CircleCheck, Clock3,
  FilePenLine, Files, Inbox, Mail, MessagesSquare, ShieldCheck, SquarePen,
  UserRoundPlus, UsersRound, type LucideIcon,
} from 'lucide-react';
import type { Challenge, InvitationRow, RoomRow, WorkspaceCase } from './workspace-api';

export type Draft = {
  id: string; title: string; detail: string; key: string;
  saved?: boolean; pending?: boolean; uncertain?: boolean; posted?: string; error?: string;
};
export type Activity = { challenge: Challenge; session?: RoomRow; participation?: InvitationRow; owner: boolean };

export function Go({ to, children, primary = false, back = false }: {
  to: string; children: ReactNode; primary?: boolean; back?: boolean;
}) {
  return <a className={back ? 'back-link' : primary ? 'button primary' : 'button'} href={`#${to}`}
    onClick={to === 'compose' ? e => { e.preventDefault(); location.hash = 'compose/new-' + crypto.randomUUID(); } : undefined}>
    {back && <ArrowLeft size={17} aria-hidden="true" />}
    {to === 'compose' && <SquarePen size={18} aria-hidden="true" />}
    {children}
  </a>;
}

export function Head({ title, lead }: { title: string; lead?: string }) {
  return <><h1>{title}</h1>{lead && <p className="lead">{lead}</p>}</>;
}

export function Pill({ children, teal = false }: { children: ReactNode; teal?: boolean }) {
  return <span className={`state-label ${teal ? 'teal' : ''}`}>{children}</span>;
}

export function Privacy() {
  return <div className="privacy">
    <ShieldCheck size={20} aria-hidden="true" />
    <div><strong>この活動の表示は匿名です</strong>
      本文は自動で匿名化されません。氏名・部署名・顧客名・連絡先・機密情報は入力しないでください。
      実名開示と事例公開には、それぞれ双方の同意が必要です。
    </div>
  </div>;
}

export function Empty({ icon: Icon, text, children }: { icon: LucideIcon; text: string; children?: ReactNode }) {
  return <div className="empty">
    <Icon size={32} strokeWidth={1.6} aria-hidden="true" />
    <p>{text}</p>{children}
  </div>;
}

function status(a: Activity) {
  if (a.session?.status === 'closed') return '完了';
  return a.session && a.session.participantCount > 1 ? '活動中' : '参加待ち';
}

export function ActivityCard({ activity, heading: Title = 'h2' }: { activity: Activity; heading?: 'h2' | 'h3' }) {
  const { challenge, session, owner } = activity;
  const state = status(activity);
  const StateIcon = state === '完了' ? CircleCheck : state === '活動中' ? UsersRound : Clock3;
  return <article className="card">
    <div className="status-line">
      <Pill teal={state === '活動中'}><StateIcon size={15} aria-hidden="true" />{state}</Pill>
      <span className="tag">{owner ? '相談した活動' : '協力している活動'}</span>
    </div>
    <Title>{challenge.title}</Title>
    <p>{challenge.summary}</p>
    <div className="card-foot">
      <small>{state === '参加待ち' ? '協力者の参加を待っています' : session?.participants.map(p => p.aliasLabel).join(' / ')}</small>
      <Go to={`room/${challenge.id}`}>ルームを開く<ArrowRight size={16} aria-hidden="true" /></Go>
    </div>
  </article>;
}

export function InviteCard({ activity, heading: Title = 'h2' }: { activity: Activity; heading?: 'h2' | 'h3' }) {
  const { challenge } = activity;
  return <article className="card">
    <div className="status-line"><Pill><Mail size={15} aria-hidden="true" />回答待ち</Pill></div>
    <Title>{challenge.title}</Title>
    <p>{challenge.summary}</p>
    <div className="card-foot">
      <small>投稿者は匿名</small>
      <Go to={`invitation/${challenge.id}`}>内容を確認<ArrowRight size={16} aria-hidden="true" /></Go>
    </div>
  </article>;
}

export function CaseCard({ item, heading: Title = 'h2' }: { item: WorkspaceCase; heading?: 'h2' | 'h3' }) {
  return <article className="card">
    <div className="status-line"><Pill teal><BookOpen size={15} aria-hidden="true" />参考事例</Pill></div>
    <Title>{item.title}</Title>
    <p>{item.summary}</p>
    <div className="card-foot">
      <small>{item.processingMode === 'fixture' ? 'ローカルの架空データ' : '公開を確認した事例'}</small>
      <Go to={`case/${item.id}`}>事例を読む<ArrowRight size={16} aria-hidden="true" /></Go>
    </div>
  </article>;
}

function DraftRow({ draft, heading: Title = 'h2' }: { draft: Draft; heading?: 'h2' | 'h3' }) {
  return <article className="list-row">
    <div>
      <Pill><FilePenLine size={15} aria-hidden="true" />{draft.pending ? '投稿中' : draft.uncertain ? '投稿結果の確認待ち' : '下書き'}</Pill>
      <Title>{draft.title.trim() || 'タイトル未入力の相談'}</Title>
    </div>
    <Go to={`compose/${draft.id}`}>{draft.pending || draft.uncertain ? '投稿を確認' : '続きを書く'}</Go>
  </article>;
}

function SummaryLink({ to, icon: Icon, label, count }: {
  to: string; icon: LucideIcon; label: string; count: number;
}) {
  return <a className="summary-link" href={`#${to}`}>
    <span className="icon-tile"><Icon size={23} aria-hidden="true" /></span>
    <span className="summary-label">{label}</span>
    <span className="summary-number"><b>{count}</b>件</span>
    <ChevronRight size={18} aria-hidden="true" />
  </a>;
}

function Section({ title, to, children }: { title: string; to: string; children: ReactNode }) {
  return <section>
    <div className="section-head">
      <h2>{title}</h2>
      <a href={`#${to}`} aria-label={`${title}をすべて見る`}>すべて見る<ChevronRight size={16} aria-hidden="true" /></a>
    </div>
    {children}
  </section>;
}

export function Home({ drafts, invites, ongoing, cases, refresh }: {
  drafts: Draft[]; invites: Activity[]; ongoing: Activity[]; cases: WorkspaceCase[]; refresh: ReactNode;
}) {
  return <>
    <div className="page-head"><Head title="ホーム" />{refresh}</div>
    <section className="welcome">
      <div>
        <h2>困りごとを、<span>匿名で相談しよう</span></h2>
        <p>課題を投稿して、関連する経験を持つ人に協力を依頼できます。</p>
        <Go to="compose" primary>課題・相談を投稿する</Go>
      </div>
      <img src="/conversation.svg" alt="" width="400" height="212" />
    </section>
    <section className="overview">
      <h2>活動状況</h2>
      <div className="summary-links">
        <SummaryLink to="rooms/ongoing" icon={MessagesSquare} label="進行中の活動" count={ongoing.length} />
        <SummaryLink to="invitations" icon={Mail} label="届いた参加依頼" count={invites.length} />
        <SummaryLink to="tasks/drafts" icon={FilePenLine} label="下書き" count={drafts.length} />
      </div>
    </section>
    {invites.length > 0 && <Section title="回答待ちの参加依頼" to="invitations">
      <div className="cards">{invites.slice(0, 2).map(a => <InviteCard heading="h3" key={a.challenge.id} activity={a} />)}</div>
    </Section>}
    {drafts.length > 0 && <Section title="書きかけの相談" to="tasks/drafts">
      <div className="list">{drafts.slice(0, 2).map(d => <DraftRow heading="h3" key={d.id} draft={d} />)}</div>
    </Section>}
    {ongoing.length > 0 && <Section title="進行中の活動" to="rooms/ongoing">
      <div className="cards">{ongoing.slice(0, 2).map(a => <ActivityCard heading="h3" key={a.challenge.id} activity={a} />)}</div>
    </Section>}
    <section className="shortcuts">
      <h2>経験とナレッジ</h2>
      <div>
        <a href="#profile">
          <UserRoundPlus size={23} aria-hidden="true" />
          <span><strong>経験を登録する</strong><small>得意なことを登録して、ほかの人の相談に協力できます。</small></span>
          <ChevronRight size={18} aria-hidden="true" />
        </a>
        <a href="#knowledge">
          <BookOpen size={23} aria-hidden="true" />
          <span><strong>事例を探す</strong><small>過去の相談から、課題解決のヒントを探せます。</small></span>
          <ChevronRight size={18} aria-hidden="true" />
        </a>
      </div>
    </section>
    {cases.length > 0 && <Section title="役立つ事例" to="knowledge">
      <div className="cards">{cases.slice(0, 2).map(c => <CaseCard heading="h3" key={c.id} item={c} />)}</div>
    </Section>}
  </>;
}

const filters = [
  { route: 'tasks', label: 'すべて', empty: 'まだ相談を投稿していません。' },
  { route: 'tasks/drafts', label: '下書き', empty: '下書きはありません。' },
  { route: 'tasks/waiting', label: '参加待ち', empty: '参加待ちの相談はありません。' },
  { route: 'tasks/active', label: '活動中', empty: '活動中の相談はありません。' },
  { route: 'tasks/closed', label: '完了', empty: '完了した相談はありません。' },
];

export function Tasks({ route, drafts, mine }: { route: string; drafts: Draft[]; mine: Activity[] }) {
  const selected = filters.find(f => f.route === route) ?? filters[0];
  const visibleDrafts = ['すべて', '下書き'].includes(selected.label) ? drafts : [];
  const visiblePosts = mine.filter(a => selected.label === 'すべて' || status(a) === selected.label);
  return <>
    <div className="page-head"><Head title="自分の課題・相談" /><Go to="compose" primary>課題・相談を投稿する</Go></div>
    <div className="tabs" role="group" aria-label="相談の絞り込み">
      {filters.map(f => <button key={f.route} aria-pressed={selected === f} onClick={() => { location.hash = f.route; }}>{f.label}</button>)}
    </div>
    <div className="list">
      {visibleDrafts.map(d => <DraftRow key={d.id} draft={d} />)}
      {visiblePosts.map(a => <ActivityCard key={a.challenge.id} activity={a} />)}
      {!visiblePosts.length && !visibleDrafts.length && <Empty icon={selected.label === '下書き' ? FilePenLine : Files} text={selected.empty}>
        {selected !== filters[0] && <a href="#tasks">すべての相談を見る</a>}
      </Empty>}
    </div>
  </>;
}

export function Invitations({ invites }: { invites: Activity[] }) {
  return <>
    <Head title="参加依頼" lead="相談内容を確認してから、協力するかどうかを選べます。" />
    {invites.length ? <div className="cards">{invites.map(a => <InviteCard key={a.challenge.id} activity={a} />)}</div>
      : <Empty icon={Inbox} text="回答待ちの参加依頼はありません。"><Go to="profile">協力できる経験を登録する</Go></Empty>}
  </>;
}

export function Rooms({ rooms, ongoingOnly }: { rooms: Activity[]; ongoingOnly: boolean }) {
  return <>
    <Head title="活動ルーム" lead="自分が投稿した相談と、協力している相談の会話を確認できます。" />
    <div className="tabs" role="group" aria-label="活動の絞り込み">
      <button aria-pressed={!ongoingOnly} onClick={() => { location.hash = 'rooms'; }}>すべて</button>
      <button aria-pressed={ongoingOnly} onClick={() => { location.hash = 'rooms/ongoing'; }}>進行中</button>
    </div>
    {rooms.length ? <div className="cards">{rooms.map(a => <ActivityCard key={a.challenge.id} activity={a} />)}</div>
      : <Empty icon={MessagesSquare} text={ongoingOnly ? '現在、進行中の活動はありません。' : '参加している活動はありません。'}>
        {ongoingOnly ? <a href="#rooms">すべての活動を見る</a> : <Go to="compose" primary>課題・相談を投稿する</Go>}
      </Empty>}
  </>;
}
