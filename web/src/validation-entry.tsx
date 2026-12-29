import { Search } from "lucide-react";
import { SkillDetails, type SpecificSkills } from "./specific-skills";
import { useEffect, useRef, useState } from "react";
import { createRoot } from "react-dom/client";
import { initializeAuth, getToken, endAuth, type AppConfig } from "./auth";
import "./style.css";
import { Conversations } from "./conversations";
import { Profiles } from "./profiles";
import { Documents } from "./documents";
import {SkillSearch,type SkillMatch} from './skill-search';
import {skillDemoId} from './skill-demo-context';
import {apiFetch as fetch,workflowHref,workflowId} from './workflow-context';

type SourceRef = {
  id: string;
  documentTitle: string;
  location: string;
  text: string;
};
type Candidate = {
  entityId: string;
  entityType: string;
  title: string;
  routes: string[];
  units: { summary: string; sourceRefs: SourceRef[]; confirmationState: string; processingMode?: string; specificSkills?: SpecificSkills;skillMatch?:SkillMatch;skillBindings?:{candidateId:string;conceptId:string;eligibility:string}[];skillDictionaryVersion?:number }[];
};
type SearchResult = {
  candidates: Candidate[];
  matchedUnits: number;
  beforeLimit: number;
  rerankingStatus: string;
  assessments?: { entityId: string; entityType: string; reason: string; evidenceIds: string[]; missingInformation: string[] }[];
  runId?: string;
  skillDictionaryVersion?:number;
};
const routeNames: Record<string, string> = {
  probability: "分類一致",
  noul: "経験の補助判定",
  terms: "語一致",
  specificSkills: "具体スキルの経験タグ一致",
  skillDictionary:"承認済み技能IDの一致",
};

function App() {
  const isolatedDemo=skillDemoId()!==undefined;
  const [config, setConfig] = useState<AppConfig>();
  const [searchMode,setSearchMode]=useState(isolatedDemo||new URLSearchParams(location.search).has('skillVersion')?'skills':'terms');
  const [conditionsReady, setConditionsReady] = useState(false);
  const [approvedSkills,setApprovedSkills]=useState<{ids:string[];version:number}>();
  const [query, setQuery] = useState("");
  const [target, setTarget] = useState("all");
  const [categoryIds, setCategoryIds] = useState("operations");
  const [signalIds, setSignalIds] = useState("handover");
  const [conversionStatus, setConversionStatus] = useState("");
  const [stage, setStage] = useState("");
  const [category, setCategory] = useState("operations");
  const [specificSkills, setSpecificSkills] = useState("");
  const [terms, setTerms] = useState("引き継ぎ");
  const [noul, setNoul] = useState(true);
  const [result, setResult] = useState<SearchResult>();
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const [sessionEnded, setSessionEnded] = useState(false);
  const [logoutError, setLogoutError] = useState(false);
  const [sourceRevision,setSourceRevision]=useState(0),[resultStale,setResultStale]=useState(false);
  const searchGeneration = useRef(0);
  const renderGeneration=searchGeneration.current;
  function invalidateResults(message:string) {
    searchGeneration.current++;
    setSourceRevision(x=>x+1);setResultStale(true);setResult(undefined);setError('');setBusy(false);
    setStage(message);
  }
  function invalidateKnowledge(){invalidateResults("知識の公開状態が変わりました。検索結果を再取得してください。");}
  async function logout() {
    searchGeneration.current++;
    setSessionEnded(true);
    setResult(undefined);
    try { await endAuth(); }
    catch { setLogoutError(true); }
  }
  useEffect(() => {
    fetch("/api/config")
      .then(async (response) => {
        if (!response.ok) throw new Error();
        const value: AppConfig = await response.json();
        await initializeAuth(value);
        setConfig(value);
      })
      .catch(() =>
        setError(
          "接続設定を読み込めませんでした。ページを再読み込みしてください。",
        ),
      );
  }, []);
  async function convert() {
    if (!config) return;
    const generation=++searchGeneration.current;
    setResultStale(false);setBusy(true); setError(""); setResult(undefined);setApprovedSkills(undefined); setStage("質問の分類中");
    try {
      const headers: Record<string, string> = { "Content-Type": "application/json" };
      if (config.mode === "Azure") headers.Authorization = `Bearer ${await getToken(config)}`;
      if(generation!==searchGeneration.current)return;
      const response = await fetch("/api/v2/search/conditions", { method: "POST", headers, body: JSON.stringify({ query }) });
      if (!response.ok) throw new Error("条件の生成に失敗しました。機密ログイン情報を除き、手動条件を確認してください。");
      const value = await response.json();
      if(generation!==searchGeneration.current)return;
      setConditionsReady(!!value.conditions);
      if (value.conditions) {
        setCategoryIds(value.conditions.categories.map((c: { categoryId: string }) => c.categoryId).join(" "));
        setSignalIds(value.conditions.signalIds.join(" "));
        setTerms(value.conditions.terms.join(" "));
        setApprovedSkills(value.conditions.skillIds?.length?{ids:value.conditions.skillIds,version:value.conditions.skillDictionaryVersion}:undefined);
        setConversionStatus("条件を生成しました。複数分野・技術要素・経験条件を編集できます。");
      } else {
        setCategoryIds(""); setSignalIds(""); setTerms(""); setSpecificSkills("");
        setConversionStatus(value.status === "manual_required:configuration"
          ? "検索のAI設定が整っていません。運用者による設定確認後に再実行してください。"
          : value.status === "manual_required:unknown"
          ? "自動検索の対象分野を判断できませんでした。検索は実行していません。必要な条件を手動で入力できます。"
          : "分類できませんでした。手動で条件を入力してください。");
      }
      setStage(value.status === "manual_required:unknown" ? "自動検索対象外" : "条件の確認待ち");
    } catch (e) { if(generation===searchGeneration.current){setError(e instanceof Error ? e.message : "条件の生成に失敗しました。"); setStage("条件生成失敗");} }
    finally { if(generation===searchGeneration.current)setBusy(false); }
  }
  async function search(event: React.SubmitEvent) {
    event.preventDefault();
    const generation = ++searchGeneration.current;
    setResultStale(false);
    setError("");
    setResult(undefined);
    setBusy(true);
    setStage(query.trim() ? "一次取得・根拠確認・再順位付け中" : "一次取得中");
    try {
      if (!config) throw new Error("設定を読み込み中です。");
      const headers: Record<string, string> = {
        "Content-Type": "application/json",
      };
      if (config.mode === "Azure")
        headers.Authorization = `Bearer ${await getToken(config)}`;
      if(generation!==searchGeneration.current)return;
      const conditions = { categories: query.trim() ? categoryIds.split(/[\s、,]+/u).filter(Boolean).map(categoryId => ({ axis: "domain", categoryId })) : category ? [{ axis: "domain", categoryId: category }] : [],
        signalIds: query.trim() ? signalIds.split(/[\s、,]+/u).filter(Boolean) : noul ? ["handover"] : [],
        specificSkills: specificSkills.split(/[、,]+/u).map(s => s.trim()).filter(Boolean),
        terms: terms.split(/[\s、,]+/u).filter(Boolean), probabilityThreshold: 0.2, noulThreshold: 0.5, limit: 20,...(approvedSkills?{skillIds:approvedSkills.ids,skillDictionaryVersion:approvedSkills.version}:{}) };
      const response = await fetch(query.trim() ? "/api/v2/search" : "/api/search", {
        method: "POST",
        headers,
        body: JSON.stringify(query.trim() ? { query, target, ...(conditionsReady ? { conditions } : {}) } : conditions),
      });
      if (generation !== searchGeneration.current) return;
      if (response.status === 422) {
        const failure = await response.json();
        if(generation!==searchGeneration.current)return;
        setConditionsReady(false); setCategoryIds(""); setSignalIds(""); setTerms(""); setSpecificSkills("");setApprovedSkills(undefined);
        if (failure.code === "CLASSIFICATION_OUT_OF_SCOPE") {
          setConversionStatus("自動検索の対象分野を判断できませんでした。検索は実行していません。必要な条件を手動で入力できます。");
          setStage("自動検索対象外");
          return;
        }
        if (failure.code === "AI_SEARCH_CONFIGURATION_INVALID")
          throw new Error("検索のAI設定が整っていません。運用者による設定確認後に再実行してください。");
        throw new Error("自動分類を利用できません。手動で条件を編集して検索してください。");
      }
      if (!response.ok)
        throw new Error(
          response.status === 403
            ? "このデモへの参加権限がありません。"
            : response.status === 400
              ? "分野・検索語・経験の条件を確認し、機密ログイン情報を除いてください。"
              : `検索に失敗しました（${response.status}）。時間をおいて再実行してください。`,
        );
      const value = await response.json();
      if (generation !== searchGeneration.current) return;
      if (value.conditions) {
        setCategoryIds(value.conditions.categories.map((c: { categoryId: string }) => c.categoryId).join(" "));
        setSignalIds(value.conditions.signalIds.join(" "));
        setTerms(value.conditions.terms.join(" "));
        setConditionsReady(true);
        setApprovedSkills(value.conditions.skillIds?.length?{ids:value.conditions.skillIds,version:value.conditions.skillDictionaryVersion}:undefined);
      }
      const failed = value.primary && !["succeeded", "all_unsuitable", "no_candidates"].includes(value.rerankingStatus);
      setResult(value.primary ? { ...value.primary, candidates: failed ? [] : value.primary.candidates, assessments: failed ? [] : value.assessments, runId: value.runId,skillDictionaryVersion:value.conditions?.skillDictionaryVersion } : value);
      setStage("完了・表示前の権限確認済み");
    } catch (e) {
      if (generation !== searchGeneration.current) return;
      setError(e instanceof Error ? e.message : "検索に失敗しました。");
      setStage("検索失敗");
    } finally {
      if (generation === searchGeneration.current) setBusy(false);
    }
  }
  const rerankFailed = !!result?.runId && !["succeeded", "all_unsuitable", "no_candidates"].includes(result.rerankingStatus);
  return (
    <>
      <header>
        <a className="brand" href={workflowHref('/')}>
          DSE <span>Growth Loop</span>
        </a>
        <span className="mode">
          {config?.openAiLive ? "OpenAI API（有料）" : config?.mode === "Demo"
            ? "ローカル・ダミーデータ"
            : "ダミーデータ検証"}
        </span>
        {config?.mode === "Azure" && !sessionEnded && <button onClick={() => { void logout(); }}>ログアウト</button>}
      </header>
      {sessionEnded ? <main>
        <h1>接続を終了しました</h1>
        <p>この画面の会話接続と認証情報を解除しました。</p>
        {logoutError && <p role="alert">Microsoftのログアウトを完了できませんでした。再ログイン時にアカウントを確認してください。</p>}
        <button onClick={() => location.reload()}>ログインし直す</button>
      </main> : <main>
        <div className="intro">
          <p className="eyebrow">経験をつなぐ。解決を次へ。</p>
          <h1>
            その困りごとに、
            <br />
            別の部署の経験を。
          </h1>
          <p>経験のある人や過去の事例を見つけ、相談のきっかけにします。</p>
        </div>
        <div className="layout">
          <section
            className="panel search-panel"
            aria-labelledby="search-title"
          >
            <p className="eyebrow">01 / 相談先を探す</p>
            <h2 id="search-title">探したい経験は？</h2>
            <label htmlFor="search-method">探し方</label><select id="search-method" disabled={busy} value={searchMode} onChange={e=>{searchGeneration.current++;setSearchMode(e.target.value);setResult(undefined);setError('');setStage('');}}><option value="terms" disabled={isolatedDemo}>検索語・自然文</option><option value="skills">承認済み技能</option></select>
            {searchMode==='skills'?config&&<SkillSearch invalidationVersion={sourceRevision} config={config} onInvalidate={()=>{setResultStale(false);setResult(undefined);setStage('');}} onResult={value=>{if(renderGeneration!==searchGeneration.current)return;setResultStale(false);setResult(value);setError('');setStage('完了・表示前の権限確認済み');}}/>:
            <form onSubmit={search}>
              <label htmlFor="query">自然文の課題</label>
              <textarea id="query" disabled={busy} value={query} maxLength={2000} onChange={e => { setQuery(e.target.value); setConditionsReady(false);setApprovedSkills(undefined); setCategoryIds(""); setSignalIds(""); setTerms(""); setSpecificSkills(""); setConversionStatus(""); setResult(undefined); }} placeholder="例：ソフトウェアの引き継ぎを改善したい" />
              <small>{config?.openAiLive
                ? "AI 処理では入力と候補の根拠を OpenAI に送信します。ダミーデータのみ入力してください。"
                : "ダミーの課題を入力してください。パスワード・キーなどのログイン情報は入力できません。"}</small>
              <button type="button" disabled={busy || !config || !query.trim()} onClick={() => { void convert(); }}>自然文から条件を生成</button>
              {conversionStatus && <p role="status">{conversionStatus}</p>}
              {approvedSkills&&<div><p>承認済み技能IDの条件：{approvedSkills.ids.join('、')} ／ 辞書版 {approvedSkills.version}</p><button type="button" disabled={busy} onClick={()=>{setApprovedSkills(undefined);setResult(undefined);}}>技能IDの条件を外す</button></div>}
              <label>具体スキル（カンマ区切り）<input disabled={busy} value={specificSkills} onChange={e => { setSpecificSkills(e.target.value); setConditionsReady(true); }} placeholder="C#, 回帰試験" /></label>
              {query.trim() && <>
                <label htmlFor="search-target">検索対象</label>
                <select id="search-target" value={target} disabled={busy} onChange={e => { setTarget(e.target.value); setResult(undefined); }}>
                  <option value="all">人物と事例</option>
                  <option value="person">人物</option>
                  <option value="knowledge">事例</option>
                </select>
                <label htmlFor="category-ids">業務・技術分野の大分類ID</label>
                <input id="category-ids" disabled={busy} value={categoryIds} onChange={e => { setCategoryIds(e.target.value); setConditionsReady(true); }} />
                <small>operations sales manufacturing software mechanical（スペース区切り）</small>
                <label htmlFor="signal-ids">補助経験条件ID</label>
                <input id="signal-ids" disabled={busy} value={signalIds} onChange={e => { setSignalIds(e.target.value); setConditionsReady(true); }} />
              </>}
              {!query.trim() && <>
              <label htmlFor="category">分野</label>
              <select
                id="category"
                value={category}
                onChange={(e) => setCategory(e.target.value)}
              >
                <option value="">指定しない</option>
                <option value="operations">業務改善</option>
                <option value="sales">営業</option>
                <option value="manufacturing">製造</option>
                <option value="software">ソフトウェア</option>
                <option value="mechanical">機械設計</option>
              </select>
              </>}
              <label htmlFor="terms">検索語</label>
              <input
                id="terms"
                value={terms}
                maxLength={500}
                onChange={(e) => { setTerms(e.target.value); setConditionsReady(true); }}
                placeholder="例：引き継ぎ 標準化"
              />
              <small>複数の語はスペースで区切ってください。</small>
              {!query.trim() && <label className="checkbox">
                <input
                  type="checkbox"
                  checked={noul}
                  onChange={(e) => setNoul(e.target.checked)}
                />
                引き継ぎ経験の補助判定を加える
              </label>}
              <button disabled={busy || !config}>
                {busy ? "検索中…" : "相談候補を探す"}
              </button>
            </form>}
            <p className="note">
              {searchMode==='skills'?'技能名・辞書版・原文根拠を確認できます。人物・経験はすべて架空のデモ用データです。':'自然文は条件を確認・編集して検索できます。人物・経験・分類値はすべて架空の検証用データです。'}
            </p>
          </section>
          <section aria-labelledby="results-title" aria-live="polite">
            {stage && <p role="status">処理段階：{stage}</p>}
            <div className="results-heading">
              <h2 id="results-title">相談候補と参考事例</h2>
              {result && <span>{result.candidates.length}件</span>}
            </div>
            {error && (
              <p className="error" role="alert">
                {error}
              </p>
            )}
            {!result && !error && !resultStale && (
              <div className="empty">
                <Search className="loop" size={44} strokeWidth={1.6} aria-hidden="true" />
                <h3>部署を越えたヒントを見つける</h3>
                <p>
                  「引き継ぎ」で、営業と製造の経験を
                  <br />
                  つなぐ検索を試してみてください。
                </p>
              </div>
            )}
            {result && (
              <>
                {result.skillDictionaryVersion!==undefined&&<p>固定した辞書版：{result.skillDictionaryVersion}</p>}
                <p className="notice">
                  <strong>{result.rerankingStatus === "succeeded" ? "根拠に基づく再順位付け済み" : result.rerankingStatus === "all_unsuitable" ? "全件不適合" : rerankFailed ? "候補の評価を完了できませんでした" : "再順位付け未実施"}</strong>
                  <br />
                  {rerankFailed ? "推薦の適合性を確認できないため、候補を表示していません。検索対象を人物または事例に絞るか、時間をおいて再検索してください。" : "表示順は能力の順位ではありません。根拠と不足情報を確認してください。"}
                  {result.runId && <small>検索履歴：{result.runId} ／ {result.rerankingStatus}</small>}
                </p>
                {result.candidates.length === 0 && !rerankFailed && (
                  <p>条件に合う候補はありません。</p>
                )}
                {!rerankFailed && (["person", "knowledge"] as const).filter(type => !result.runId || target === "all" || target === type).map(type => (
                  <section key={type} aria-label={type === "person" ? "相談候補" : "参考事例"}>
                    <h3>{type === "person" ? "相談候補" : "参考事例"}</h3>
                    {!result.candidates.some(c => (c.entityType === "person" ? "person" : "knowledge") === type) &&
                      <p>{type === "person" ? "相談候補" : "参考事例"}はありません。</p>}
                    {result.candidates.filter(c => (c.entityType === "person" ? "person" : "knowledge") === type).map((candidate) => (
                      <article
                        className="panel candidate"
                        key={`${candidate.entityType}:${candidate.entityId}`}
                      >
                        <div className="candidate-top">
                          <span className="kind">
                            {candidate.entityType === "person"
                              ? "相談候補"
                              : candidate.entityType==='document'?'参考資料':"参考事例"}
                          </span>
                          <span className="fixture">架空データ</span>
                        </div>
                        <h3>{candidate.title}</h3>
                        {result.assessments?.filter(a => a.entityId === candidate.entityId && a.entityType === candidate.entityType).map(a => <div key={a.entityId}>
                          <p>適合理由（根拠引用）：{a.reason}</p>
                          <small>不足情報：{a.missingInformation.join(" ")}</small>
                        </div>)}
                        {candidate.entityType === "person" && <small>相談する人物ID：{candidate.entityId}</small>}
                        <p>{candidate.units[0].summary}</p>
                        {candidate.units.map((u,i)=>u.skillMatch&&<div key={'skill-'+i}>
                          <p>{u.skillMatch.eligibility==='content_only'?'知識内容のみ':'経験候補・本人未確認'} ／ 技能ID：{u.skillMatch.conceptId}</p>
                          <details><summary>辞書承認の記録</summary>{u.skillMatch.reviews.map((r,j)=><p key={j}>{r.action} ／ 辞書 {r.previousVersion} → {r.approvedVersion} ／ {r.reason} ／ {r.createdAt}</p>)}</details>
                        </div>)}
                        {candidate.units.map((u,i)=>u.skillBindings?.length?<div key={'binding-'+i}>{u.skillBindings.map(b=><p key={b.candidateId}>{b.eligibility==='content_only'?'知識内容のみ':'経験候補・本人未確認'} ／ 技能ID：{b.conceptId} ／ 辞書版 {u.skillDictionaryVersion}</p>)}<a href={workflowHref('/skill-dictionary.html')}>技能の承認履歴を確認する</a></div>:null)}
                        {candidate.units.map((u, i) => !u.skillMatch&&<SkillDetails key={i} value={u.specificSkills} />)}
                        <small>{candidate.units.some(u=>u.skillMatch||u.skillBindings?.length)?<>原文照合・辞書対応{!result.runId&&' ／ 追加AIなし'}</>:<>{candidate.units.some(u => u.confirmationState === "reviewed") ? "参加者確認・公開承認済み" : candidate.units.some(u => u.confirmationState === "ai_unconfirmed") ? "AI抽出・本人未確認" : candidate.units.some(u => u.confirmationState === "self_corrected") ? "本人訂正済み" : candidate.units.some(u => u.confirmationState === "self_confirmed") ? "本人確認済み" : "固定fixture"} ／ {candidate.units.some(u => u.processingMode === "live") ? "実AI処理" : "fixture"}</>}</small>
                        <div className="routes">
                          {candidate.routes.map((route) => (
                            <span key={route}>{routeNames[route] ?? route}</span>
                          ))}
                        </div>
                        <details>
                          <summary>根拠を見る</summary>
                          {candidate.units
                            .flatMap((u) => u.sourceRefs)
                            .map((source, i) => (
                              <blockquote key={`${source.id}:${i}`}>
                                <p>{source.text}</p>
                                <cite>
                                  {source.documentTitle} / {source.location}
                                </cite>
                              </blockquote>
                            ))}
                        </details>
                      </article>
                    ))}
                  </section>
                ))}
                <p className="note">
                  {result.skillDictionaryVersion!==undefined?`表示した記載 ${result.matchedUnits}件 ／ 上限前 ${result.beforeLimit}件`:<>一致した職歴・事例 {result.matchedUnits}件 ／ 重複排除後 {result.beforeLimit}件</>}
                </p>
              </>
            )}
          </section>
        </div>
        {config && !config.dictionaryFixture && !isolatedDemo && workflowId()===undefined && <Conversations config={config} candidates={result?.candidates ?? []} onKnowledgeChanged={invalidateKnowledge} />}
        {config && (!config.dictionaryFixture||workflowId()!==undefined) && !isolatedDemo && <Documents config={config} onSourceChanged={change=>invalidateResults(change==='withdrawn'?'資料が撤回されました。検索結果を再取得してください。':'資料が訂正されました。検索結果を再取得してください。')} />}
        {config && (!config.dictionaryFixture||workflowId()!==undefined) && !isolatedDemo && <Profiles config={config} />}
        {config && workflowId()===undefined && <p><a href="/test-profiles.html">検証専用の架空人物・資料取込（運用者専用）</a></p>}
        {config && <p><a href={workflowHref('/skill-dictionary.html')}>共通技能辞書と候補レビュー（既存の運用者権限が必要）</a></p>}
        {config && <p><a href="/skill-demo.html">以前の架空2資料で辞書承認と検索を試す</a></p>}
      </main>}
      <footer>
        人の優劣ではなく、経験との接点を探す。DSE Growth Loop / 開発初期版
      </footer>
    </>
  );
}
createRoot(document.getElementById("root")!).render(<App />);
