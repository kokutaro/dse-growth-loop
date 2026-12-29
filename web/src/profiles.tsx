import { SkillDetails, type SpecificSkills } from "./specific-skills";
import { SkillOverview } from "./skill-overview";
import { RefreshCw, Layers3 } from "lucide-react";
import {apiFetch as fetch} from './workflow-context';
import { useEffect, useRef, useState } from "react";
import { authSessionSignal, getToken, type AppConfig } from "./auth";
import { waitForReadAccess } from "./access-busy";

type Period = { start: string | null; end: string | null; precision: string; months: number | null };
type Decisions = { choices: Record<string, { probabilities: Record<string, number>; confidence: number }>; nouls: Record<string, { state: number; yesProbability: number | null }> };
export type Experience = { title?: string; periodEndState?: "dated" | "ongoing" | "unknown"; periodWarnings?: string[]; workbookSectionKind?: "project" | "context"; id: string; documentId: string; description: string; period: Period; confirmationState: string; correctionState: string; pendingExtraction?: { description: string }; evidenceRefs: { id: string }[]; decisions?: Decisions; specificSkills?: SpecificSkills };
type Person = { id: string; displayName: string; available: boolean; publicationState?: string; confirmationState: string; sourceVersion: number; activeVersion: number | null; projectionJobId?: string; totalExperienceMonths?: number | null };
const isCalendarMonth = (period: Period) => period.precision === "month" && (!period.start || period.start.length === 7) && (!period.end || period.end.length === 7);

// Older workbooks can have template instructions among their skill candidates.
// Keep their original text in the editor, separate from the person's skills.
function profileExperience(row: Experience): Experience {
  const skills = row.specificSkills;
  if (row.workbookSectionKind !== "context" || !skills) return row;
  return { ...row, specificSkills: {
    ...skills, items: skills.items?.filter(item => item.basis === "qualification") ?? null,
    rejectedItems: skills.rejectedItems?.filter(rejected => rejected.item.basis === "qualification"),
  } };
}

export function Profiles({ config, person: demoPerson, owner, profileRevision, onReadingChange }: {
  config: AppConfig; person?: string; owner?: string; profileRevision?: number; onReadingChange?: (reading: boolean) => void;
}) {
  const [person, setPerson] = useState<Person>(); const [etag, setEtag] = useState("");
  const [experiences, setExperiences] = useState<Experience[]>([]); const [changed, setChanged] = useState<Set<string>>(new Set());
  const [message, setMessage] = useState(""); const [error, setError] = useState(""); const [busy, setBusy] = useState(false);
  const lifetime = useRef(new AbortController());
  const [saved, setSaved] = useState<Experience[]>([]);
  const latestRead = useRef<AbortController | null>(null);
  const dirty = useRef(false);
  const [updatePending, setUpdatePending] = useState(false);
  const [editing, setEditing] = useState(false);
  useEffect(() => {
    const controller = new AbortController();
    lifetime.current = controller;
    dirty.current = false; setSaved([]); setUpdatePending(false); setEditing(false);
    setPerson(undefined); setEtag(""); setExperiences([]); setChanged(new Set()); setBusy(false); setError(""); setMessage("");
    return () => controller.abort();
  }, [config.mode, config.tenantId, config.clientId, config.scope, demoPerson]);
  const currentSignal = () => AbortSignal.any([lifetime.current.signal, authSessionSignal()]);
  // Share the owner resolved by Documents. The validation page still loads on demand.
  useEffect(() => {
    if (!owner) return;
    if (dirty.current) { setUpdatePending(true); return; }
    const controller = new AbortController();
    void load(AbortSignal.any([controller.signal, currentSignal()]), owner);
    return () => controller.abort();
  }, [owner, profileRevision]);
  async function request(path: string, signal: AbortSignal, init?: RequestInit) {
    signal.throwIfAborted();
    const headers = new Headers(init?.headers);
    if (config.mode === "Demo" && demoPerson) headers.set("X-Demo-Person", demoPerson);
    if (config.mode === "Azure") headers.set("Authorization", `Bearer ${await getToken(config)}`);
    for (let attempt = 0; ; attempt++) {
      signal.throwIfAborted();
      const response = await fetch(path, { ...init, headers, signal });
      signal.throwIfAborted();
      if (response.ok) return response;
      const body = await response.json().catch(() => ({}));
      if ((init?.method ?? "GET") === "GET" && response.status === 503 && body.code === "ACCESS_BUSY" && body.retryable !== false) {
        if (await waitForReadAccess(attempt, signal)) continue;
        throw new Error("ほかの処理が続いています。しばらく待ってから「プロフィールを更新」を押してください。");
      }
      // ACCESS_BUSY rejects before the access fence is acquired. Reuse the same
      // request and idempotency key for writes; never retry a stale If-Match (412).
      if (response.status === 503 && body.code === "ACCESS_BUSY" && body.retryable === true && attempt < 4) {
        await new Promise<void>((resolve, reject) => {
          signal.throwIfAborted();
          const cancel = () => { clearTimeout(timer); reject(signal.reason); };
          const timer = setTimeout(() => { signal.removeEventListener("abort", cancel); resolve(); }, 250 * 2 ** attempt);
          signal.addEventListener("abort", cancel, { once: true });
        });
        continue;
      }
      throw new Error(response.status === 412 ? "別の更新があります。プロフィールを更新してから訂正し直してください。" : `${body.code ?? "接続エラー"}（${response.status}）`);
    }
  }
  async function load(parent = currentSignal(), resolvedOwner?: string) {
    latestRead.current?.abort();
    const controller = new AbortController();
    latestRead.current = controller;
    const signal = AbortSignal.any([parent, controller.signal]);
    onReadingChange?.(true);
    setBusy(true); setError("");
    try {
      const target = resolvedOwner ?? (await (await request("/api/v1/upload-context", signal)).json()).personId;
      const response = await request(`/api/v1/people/${encodeURIComponent(target)}`, signal);
      const value: Person = await response.json();
      if (!value.id || value.id !== target) throw new Error("本人のプロフィールを確認できませんでした。");
      const all: Experience[] = []; let cursor: string | null = null;
      do {
        const page = await (await request(`/api/v1/people/${value.id}/experiences?pageSize=100${cursor ? `&continuationToken=${encodeURIComponent(cursor)}` : ""}`, signal)).json();
        all.push(...page.items.map(profileExperience)); cursor = page.continuationToken;
      } while (cursor);
      signal.throwIfAborted();
      setSaved(all); dirty.current = false; setUpdatePending(false);
      setPerson(value); setEtag(response.headers.get("ETag") ?? ""); setExperiences(all); setChanged(new Set());
    } catch (e) { if (!signal.aborted) setError(String(e)); }
    finally {
      if (latestRead.current === controller && !lifetime.current.signal.aborted) {
        onReadingChange?.(false);
        setBusy(false);
      }
    }
  }
  function edit(id: string, update: Partial<Experience>) {
    dirty.current = true;
    setExperiences(rows => rows.map(row => row.id === id ? { ...row, ...update } : row)); setChanged(old => new Set([...old, id]));
  }
  function refreshProfile() {
    if (dirty.current && !window.confirm("未保存の変更を破棄してプロフィールを読み直しますか？")) return;
    setEditing(true);
    void load();
  }
  function showExperience(id: string) {
    setEditing(true);
    requestAnimationFrame(() => {
      const field = document.getElementById("experience-" + id);
      field?.focus({ preventScroll: true });
      field?.scrollIntoView({ block: "center" });
    });
  }
  function periodDate(row: Experience, key: "start" | "end", value: string) {
    const period = { ...row.period, [key]: value || null };
    const calendarMonth = isCalendarMonth(row.period);
    period.precision = calendarMonth ? "month" : period.start ? "day" : "unknown";
    if (period.start && period.end) {
      const start = new Date(period.start), end = new Date(period.end);
      period.months = (end.getUTCFullYear() - start.getUTCFullYear()) * 12 + end.getUTCMonth() - start.getUTCMonth() + (calendarMonth ? 1 : -(end.getUTCDate() < start.getUTCDate() ? 1 : 0));
    } else period.months = null;
    edit(row.id, { period });
  }
  async function save(action: "correct" | "confirm", publicationState = person?.publicationState ?? "published") {
    if (!person) return;
    const signal = currentSignal();
    setBusy(true); setError(""); setMessage("");
    try {
      const response = await request(`/api/v1/people/${person.id}`, signal, { method: "PATCH", headers: { "Content-Type": "application/json", "If-Match": etag, "Idempotency-Key": crypto.randomUUID() }, body: JSON.stringify({
        displayName: person.displayName, available: person.available, action, publicationState,
        experienceEdits: experiences.filter(e => changed.has(e.id) || action === "confirm").map(e => ({ experienceId: e.id, description: e.description, period: e.period })),
      }) });
      const value: Person = await response.json(); signal.throwIfAborted();
      setPerson(value); setEtag(response.headers.get("ETag") ?? ""); setChanged(new Set());
      setMessage(publicationState === "withdrawn" ? "公開を撤回しました。検索から除外しました。" : "保存しました。検索投影の更新後に検索へ反映されます。");
      await load(signal);
    } catch (e) { if (!signal.aborted) setError(String(e)); } finally { if (!signal.aborted) setBusy(false); }
  }
  return <div className="profiles">
    <section className="panel skill-overview" aria-labelledby="skill-overview-title">
      <div className="skill-heading">
        <h2 id="skill-overview-title" tabIndex={-1}><Layers3 aria-hidden="true" size={22} />登録されたスキル</h2>
        <button className="skill-refresh" disabled={busy} onClick={refreshProfile}><RefreshCw size={15} aria-hidden="true" />プロフィールを更新</button>
      </div>
      {error && <p role="alert">{error}</p>}
      {message && <p role="status">{message}</p>}
      {updatePending && <p role="status">登録資料が更新されました。編集中の内容を確認してからプロフィールを更新してください。</p>}
      {!person && !error && <p className="skill-hint">{busy ? "登録されたスキルを読み込んでいます…" : demoPerson
        ? "登録先を確認すると、スキルが自動で表示されます。"
        : "「プロフィールを更新」で職歴から抽出されたスキルを確認できます。"}</p>}
      {person && <SkillOverview rows={saved} showExperience={showExperience} />}
      {person && !saved.length && config.mode === "Demo" && demoPerson && <p className="skill-hint">
        登録済みの資料が見つからない場合は、「ローカル検証の役割」で取込時と同じ役割を選び、マイページを開いてください。
      </p>}
    </section>
    {person && <details className="panel profile-editor" open={editing} onToggle={event => setEditing(event.currentTarget.open)}>
      <summary>自分のプロフィール・経験<span>確認・訂正</span></summary>
      {editing && <fieldset disabled={busy}>
      <p>根拠のあるAI抽出値は本人未確認でも検索対象です。訂正は再取込より優先されます。</p>
      {!!changed.size && <p>スキル一覧には保存済みの内容を表示しています。</p>}
      <p>データ版：{person.sourceVersion} ／ {person.activeVersion ? `有効版：${person.activeVersion}` : "検索投影待ち・非公開"} ／ {person.confirmationState}</p>
      <label>表示名<input value={person.displayName} maxLength={100} onChange={e => { dirty.current = true; setPerson({ ...person, displayName: e.target.value }); }} /></label>
      <label className="checkbox"><input type="checkbox" checked={person.available} onChange={e => { dirty.current = true; setPerson({ ...person, available: e.target.checked }); }} />相談への参加が可能</label>
      <p>公開状態：{person.publicationState === "withdrawn" ? "撤回済み" : "公開"} ／ 日付から算出した経験月数（重複除外）：{person.totalExperienceMonths ?? "不明"}</p>
      <p>Probabilityは分類への適合度で、経験年数・経験割合・熟練度ではありません。Confidenceは分類の確信度です。</p>
      {experiences.map(row => <article className="profile-experience" data-testid={row.documentId} key={row.id}>
        {row.workbookSectionKind === "context" && <p>案件外の原文文脈（自己PR・記入例・補足等）。案件経験や具体技能の検索には公開しません。</p>}
        <label>経験の説明<textarea id={"experience-" + row.id} value={row.description} maxLength={8000} onChange={e => edit(row.id, { description: e.target.value })} /></label>
        <label>{isCalendarMonth(row.period) ? "開始月" : "開始日"}<input type={isCalendarMonth(row.period) ? "month" : "date"} value={row.period.start ?? ""} onChange={e => periodDate(row, "start", e.target.value)} /></label>
        <label>{isCalendarMonth(row.period) ? "終了月（この月を含む）" : "終了日"}<input type={isCalendarMonth(row.period) ? "month" : "date"} value={row.period.end ?? ""} onChange={e => periodDate(row, "end", e.target.value)} /></label>
        <p>期間精度：{row.period.precision === "month" ? "月" : row.period.precision === "day" ? "日" : "不明"} ／ 終了状態：{row.periodEndState === "ongoing" ? "継続中（終了日・月数は未確定）" : row.periodEndState === "unknown" ? "不明" : row.period.end ? "終了日付あり" : "不明"}</p>
        {(row.periodWarnings?.length ?? 0) > 0 && <p>期間は原文確認が必要：{row.periodWarnings!.join("、")}</p>}
        <p>月数：{row.period.months ?? "不明"} ／ {row.confirmationState}</p>
        <details><summary>根拠ID（{row.evidenceRefs.length}件）</summary><p>{row.evidenceRefs.map(r => r.id).join("、")}</p></details>
        {(row.workbookSectionKind !== "context" || !!row.specificSkills?.items?.length || !!row.specificSkills?.rejectedItems?.length) &&
          <SkillDetails value={row.specificSkills} />}
        {row.pendingExtraction && <p>再取込との差分確認：{row.pendingExtraction.description}（現在の本人訂正を保持。確認または訂正を保存すると差分を解消します）</p>}
        {row.decisions && <details><summary>業務・技術分野の大分類と補助判定</summary>
          {Object.entries(row.decisions.choices).map(([axis, choice]) => <p key={axis}>{axis}：{Object.entries(choice.probabilities).map(([k, v]) => `${k} ${(v * 100).toFixed(1)}%`).join(" ／ ")} ／ Confidence {choice.confidence}</p>)}
          {Object.entries(row.decisions.nouls).map(([id, noul]) => <p key={id}>{id}：{noul.state === 2 ? "未評価" : noul.state === 1 ? "情報不足" : `経験ありの確率 ${noul.yesProbability}（0は経験なしの判定）`}</p>)}
        </details>}
      </article>)}
      <button disabled={busy} onClick={() => save("correct")}>訂正を保存</button>{" "}
      <button disabled={busy} onClick={() => save("confirm")}>内容を本人確認</button>{" "}
      <button disabled={busy} onClick={() => save("correct", person.publicationState === "withdrawn" ? "published" : "withdrawn")}>{person.publicationState === "withdrawn" ? "再公開する" : "公開を撤回"}</button>
      </fieldset>}
    </details>}
  </div>;
}
