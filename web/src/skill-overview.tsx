import { useEffect, useId, useMemo, useRef, useState } from "react";
import { ArrowRight, ChevronDown, FileText, Search, X } from "lucide-react";
import type { Experience } from "./profiles";
import type { SpecificSkills } from "./specific-skills";
import "./skill-overview.css";

type Candidate = NonNullable<SpecificSkills["items"]>[number];
type Source = { row: Experience; item: Candidate };
const categories = [
  { key: "technology", name: "要素技術", help: "職歴に記載された言語やツールです。記入例や操作手順など、案件外の記載は除いています。" },
  { key: "practice", name: "実務経験", help: "担当した業務の要約です。名前を選ぶと、案件ごとの期間と作業内容を確認できます。" },
  { key: "knowledge", name: "知識・学習", help: "職歴から抽出した知識や学習内容です。" },
  { key: "qualification", name: "資格", help: "資格欄などから抽出した候補です。取得の有無は原文で確認してください。" },
] as const;
type Category = typeof categories[number]["key"];
type Entry = { name: string; key: string; category: Category; sources: Source[] };

const normalize = (s: string) => s.normalize("NFKC").trim().toLowerCase();
const byName = new Intl.Collator("ja", { numeric: true, sensitivity: "base" });

function classify(row: Experience, item: Candidate): Category | undefined {
  const state = item.analysis?.experienceState;
  if (state === "blocked" || state === "pending" || item.analysis?.quoteState !== "quote_verified") return;
  if (item.basis === "qualification") return "qualification";
  if (row.workbookSectionKind === "context") return;
  if (item.basis === "experience" && state === "eligible") return "practice";
  if (item.basis === "knowledge" && state === "content_only")
    return item.contentKind === "technology_list" ? "technology" : "knowledge";
}

// Labels are presentation only. Never crop a sentence into a skill or use a
// proposed label to decide whether a person actually performed the work.
function shortLabel(value: string | null) {
  const name = value?.trim();
  if (!name || Array.from(name).length > 32 || /[\r\n。！？!?]/u.test(name)) return;
  // Older records can contain a whole instruction without punctuation.
  // Match the action with its particle so nouns such as 音声入力 stay intact.
  const text = name.normalize("NFKC").replace(/[」』】)\s]+$/u, "");
  if (/(?:です|でした|ます|ました|ません(?:でした)?|ましょう|ください|下さい|する|した|すること)$/u.test(text)) return;
  if (/(?:を|に|へ|から)\s*(?:ダブルクリック|クリック|タップ|押す|押下|開く|選択|入力|記入|移動|保存|コピー|貼り付け|実行)$/u.test(text)) return;
  return name;
}

function summarize(rows: Experience[]) {
  const grouped = new Map<string, Entry>();
  let pending = 0, unknown = 0, excluded = 0, unnamed = 0;
  for (const row of rows) {
    const skills = row.specificSkills;
    if (row.workbookSectionKind === "context" && !skills?.items?.length && !skills?.rejectedItems?.length) continue;
    excluded += skills?.rejectedItems?.length ?? 0;
    if (!skills || skills.state === "not_evaluated") { pending++; continue; }
    if (skills.state === "unknown") { unknown++; continue; }
    for (const item of skills.items ?? []) {
      const category = classify(row, item);
      if (!category) continue;
      const name = shortLabel(item.normalizationCandidate) ?? shortLabel(item.raw);
      if (!name) { unnamed++; continue; }
      // All source expressions remain distinct in the citation dialog.
      const key = category + ":" + normalize(name);
      let entry = grouped.get(key);
      if (!entry) {
        entry = { key, category, name, sources: [] };
        grouped.set(key, entry);
      }
      entry.sources.push({ row, item });
    }
  }
  const entries = Array.from(grouped.values()).sort((a, b) =>
    b.sources.length - a.sources.length || byName.compare(a.name, b.name));
  return { entries, pending, unknown, excluded, unnamed };
}

function sourceKind({ row, item }: Source) {
  if (item.basis === "qualification") return row.workbookSectionKind === "context" ? "資格の記載（案件外）" : "資格の記載";
  if (item.basis === "knowledge") return item.contentKind === "technology_list" ? "要素技術の記載" : "知識・学習";
  if (item.basis === "experience" && item.analysis?.experienceState === "eligible") return "実務経験の候補";
  return "要確認";
}

function Citation({ entry, close, openRow }: { entry: Entry; close: () => void; openRow: (id: string) => void }) {
  const dialog = useRef<HTMLDialogElement>(null);
  const title = useId();
  useEffect(() => {
    const node = dialog.current!;
    node.showModal();
    return () => node.close();
  }, []);
  return <dialog ref={dialog} className="skill-dialog" aria-labelledby={title}
    onClose={close} onClick={e => { if (e.target === e.currentTarget) dialog.current?.close(); }}>
    <div className="skill-dialog-body">
      <div className="skill-dialog-head">
        <div>
          <small>{categories.find(c => c.key === entry.category)?.name} ・ 記載 {entry.sources.length}件</small>
          <h2 id={title}>{entry.name}</h2>
        </div>
        <button aria-label="閉じる" onClick={() => dialog.current?.close()}><X size={21} /></button>
      </div>
      <div className="skill-citations">
        {entry.sources.map(({ row, item }, index) => {
          const start = item.quote.indexOf(item.raw);
          const period = row.period;
          return <section key={index} className="skill-citation">
            <h3><FileText size={16} aria-hidden="true" />{row.title || "登録資料"}</h3>
            <p className="source-info">{sourceKind({ row, item })}
              {period.start && <> ・ {period.start} 〜 {period.end ?? (row.periodEndState === "ongoing" ? "継続中" : "終了不明")}</>}
            </p>
            <blockquote>{start < 0 ? item.quote : <>
              {item.quote.slice(0, start)}<mark>{item.raw}</mark>{item.quote.slice(start + item.raw.length)}
            </>}</blockquote>
            <button className="source-jump" onClick={() => { dialog.current?.close(); openRow(row.id); }}>
              この記載をプロフィールで確認<ArrowRight size={15} aria-hidden="true" />
            </button>
          </section>;
        })}
      </div>
    </div>
  </dialog>;
}

const pageSize = 60;
function Group({ category, matches, searching, select }: {
  category: typeof categories[number]; matches: Entry[]; searching: boolean; select: (entry: Entry) => void;
}) {
  const [limit, setLimit] = useState(pageSize);
  return <div className="skill-group">
    {searching && <h3>{category.name} <span>{matches.length}</span></h3>}
    <p className="skill-hint">{category.help}</p>
    <div className="skill-chips">
      {matches.slice(0, limit).map(entry => <button key={entry.key} aria-haspopup="dialog" onClick={() => select(entry)}>
        <span>{entry.name}</span>
        {entry.sources.length > 1 && <span className="skill-frequency" aria-label={`記載${entry.sources.length}件`}>{entry.sources.length}</span>}
      </button>)}
    </div>
    {matches.length > limit && <button className="skill-more" onClick={() => setLimit(limit + pageSize)}>
      さらに表示（残り{matches.length - limit}件）<ChevronDown size={16} aria-hidden="true" />
    </button>}
  </div>;
}

export function SkillOverview({ rows, showExperience }: { rows: Experience[]; showExperience: (id: string) => void }) {
  const { entries, pending, unknown, excluded, unnamed } = useMemo(() => summarize(rows), [rows]);
  const [filter, setFilter] = useState<Category>();
  const [query, setQuery] = useState("");
  const [selected, select] = useState<string>();
  const search = useRef<HTMLInputElement>(null);
  const term = normalize(query);
  const visible = term ? entries.filter(e => normalize(e.name).includes(term) ||
    e.sources.some(s => normalize(s.item.raw).includes(term))) : entries;
  const groups = categories.map(category => ({ category, matches: visible.filter(e => e.category === category.key) }))
    .filter(group => group.matches.length > 0);
  const active = groups.find(g => g.category.key === filter) ?? groups[0];
  const detail = entries.find(e => e.key === selected);
  const reset = () => { setQuery(""); search.current?.focus(); };
  return <>
    {entries.length ? <>
      <div className="skill-tools">
        <p>AIが整理したスキル候補です。名前を選ぶと原文を確認できます。</p>
        <div className="skill-find">
          <Search size={17} aria-hidden="true" />
          <input ref={search} type="search" aria-label="スキルを検索" placeholder="すべてのスキルを検索"
            value={query} onChange={e => setQuery(e.target.value)} />
          {query && <button aria-label="検索をクリア" onClick={reset}><X size={16} /></button>}
        </div>
      </div>
      {!term && <div className="skill-filters" role="group" aria-label="スキルの種類">
        {groups.map(({ category, matches }) => <button key={category.key}
          aria-pressed={category.key === active.category.key} onClick={() => setFilter(category.key)}>
          {category.name}<span>{matches.length}</span>
        </button>)}
      </div>}
      {term && <p className="skill-results" role="status">{visible.length ? `「${query}」の検索結果　${visible.length}件（原文の表現も含む）` : "一致するスキルはありません。別の名前で検索してください。"}</p>}
      {(term ? groups : [active]).map(({ category, matches }) => <Group key={category.key + term}
        category={category} matches={matches} searching={!!term} select={entry => select(entry.key)} />)}
      <p className="skill-caption">同じ種類の同名候補をまとめています。名前の横の数字は記載件数です。</p>
      {detail && <Citation entry={detail} close={() => select(undefined)} openRow={showExperience} />}
    </> : <p className="skill-hint">{!rows.length
      ? "職歴・スキルの文書を取り込むと、抽出された要素技術や実務経験がここに表示されます。"
      : "現在、表示できるスキル候補はありません。"}</p>}
    {!!(excluded || pending || unknown || unnamed) && <p className="skill-status">
      {[unnamed && `短い名称がない記載 ${unnamed}件`, excluded && `保留・除外した候補 ${excluded}件`, pending && `未評価の経験 ${pending}件`, unknown && `情報不足の経験 ${unknown}件`].filter(Boolean).join(" ／ ")}
      <span>「自分のプロフィール・経験」で詳細を確認できます。</span>
    </p>}
  </>;
}
