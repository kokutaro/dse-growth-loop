import { useEffect, useRef, useState } from "react";
import { authSessionSignal, getToken, type AppConfig } from "./auth";
import { waitForReadAccess } from "./access-busy";
import {apiFetch as fetch,workflowHref,workflowStorageKey} from './workflow-context';

class ProgressReadBusy extends Error {}
type Accepted = { documentId: string; jobId: string; version: number };
type Job = { status: string; lastErrorCode: string | null; resultId: string | null };
type Evidence = { id: string; location: { label: string }; text: string };
type WorkbookCapture = {
  spanCount: number; maxEvidence: number;
  structuredEvidenceCount?: number; processedEvidenceCount?: number; batchCount?: number;
};
type Pipeline = {
  aiState: string; processingMode: string; sourceVersion: number; resultId: string; moreRuns?: boolean;
  workbookCapture?: WorkbookCapture | null;
  job?: Job & { id: string; etag: string };
  runs?: {
    id: string; operation: string; status: string; errorCode?: string;
    trace: { modelId: string | null; promptVersion: string; taxonomyVersion: string; dataVersion: number;
      evidenceIds: string[]; inputTokens: number; outputTokens: number; attemptCount: number };
  }[];
};

const activeJob = (status?: string) => status === "queued" || status === "processing";
const splitWorkbook = (capture?: WorkbookCapture | null) =>
  !!capture && (capture.spanCount > capture.maxEvidence || (capture.batchCount ?? 0) > 1);

function WorkbookProgress({ pipeline }: { pipeline: Pipeline }) {
  const { workbookCapture: capture, job } = pipeline;
  if (job?.lastErrorCode === "WORKBOOK_AI_EVIDENCE_LIMIT" || job?.lastErrorCode === "WORKBOOK_PROFILE_TEXT_LIMIT") return <p>
    以前の処理上限を超えたため、Excelの根拠{capture?.spanCount ? `${capture.spanCount}件` : ""}を保留しました。
    「構造化・分類を再実行」を押すと、保存済みの資料を自動分割して全件を処理します。再アップロードは不要です。
  </p>;
  if (!capture || !job || !capture.spanCount) return null;
  const { spanCount, maxEvidence, structuredEvidenceCount, processedEvidenceCount, batchCount } = capture;
  if (job.lastErrorCode === "PROFILE_FRAGMENT_LIMIT") return <p>
    Excelの分割数や経験の件数が上限を超えたため、処理を保留しました。
    以前の20件の上限で止まった場合は、再アップロードせず「構造化・分類を再実行」を押してください。
    実AI処理では追加のAPI呼び出しに料金がかかります。
  </p>;
  if (job.status === "ready") {
    if (processedEvidenceCount === spanCount && batchCount !== undefined && batchCount > 0) return <p>
      Excelの根拠{spanCount}件を{batchCount}回で処理し、全{processedEvidenceCount}件の照合が完了しました。
    </p>;
    if (splitWorkbook(capture)) return <p role="alert">Excelの根拠{spanCount}件すべての照合を確認できません。「進捗を更新」で確認してください。</p>;
  }
  // A workbook can also split on text size with fewer than maxEvidence spans.
  if (!splitWorkbook(capture) && (structuredEvidenceCount === undefined || !activeJob(job.status))) return null;
  if (job.status === "needs_review" && job.lastErrorCode === "AI_SCHEMAMISMATCH") return <p>
    AIの応答形式を確認できず、結果の反映を停止しました。「構造化・分類を再実行」では、同じ原本と設定で検証済みの結果を再利用します。追加のAPI呼び出しには料金がかかります。
  </p>;
  if (!activeJob(job.status)) return <p>Excelの根拠{spanCount}件を保存しました。全件の処理は完了していません。</p>;
  // Older servers only provide the first page of diagnostic runs.
  const structured = structuredEvidenceCount ?? new Set(pipeline.runs?.filter(run =>
    run.operation === "structureWorkbook" && run.status === "succeeded").flatMap(run => run.trace.evidenceIds)).size;
  return <div aria-live="polite">
    {splitWorkbook(capture) && <p>Excelの根拠{spanCount}件を、1回あたり最大{maxEvidence}件に自動分割して処理します。</p>}
    <label>構造化済みの根拠 {structured} / {spanCount}件{structuredEvidenceCount === undefined && pipeline.moreRuns ? "（表示中の履歴のみ）" : ""}
      <br /><progress value={structured} max={spanCount} />
    </label>
    {structured === spanCount && <p>分類と検索への反映が終わるまでお待ちください。</p>}
  </div>;
}

type UploadContext = { personId: string; departmentId: string; scopeIds: string[]; maxBytes: number;canReviewSkills?:boolean };
type SavedDocument={id:string;title:string;sourceVersion:number;status:string;currentVersionId:string;etag:string;ingestionJobId?:string};
const statuses: Record<string, string> = { queued: "処理待ち", processing: "処理中", ready: "機械抽出済み", failed: "失敗", needs_review: "確認待ち", cancelled: "取り消し", budget_stopped: "保留" };
const warningLabels: Record<string, string> = { IMAGES_NOT_OCR: "画像の文字は抽出していません。", EMPTY_DOCUMENT: "抽出できる本文がありません。", EXTERNAL_LINKS_IGNORED: "外部リンク先は取得していません。", FORMULA_CACHED_VALUES_ONLY: "数式は保存済みの値です。再計算していません。", FORMULA_CACHE_MISSING: "保存値のない数式セルがあります。", AUXILIARY_PARTS_NOT_EXTRACTED: "ヘッダー・フッター・注釈は抽出対象外です。", EXCEL_1900_LEAP_DAY: "Excel固有の日付1900-02-29を含みます。", INVALID_DATE_SERIAL: "変換できない日付は元の値を表示します。" };
export function Documents({ config, person, onSourceChanged, onOwnerResolved, onProfileReady, waitForReads }: {
  config: AppConfig; person?: string; onSourceChanged?:(change:'corrected'|'withdrawn')=>void;
  onOwnerResolved?: (personId: string) => void; onProfileReady?: () => void; waitForReads?: boolean;
}) {
  const [context, setContext] = useState<UploadContext>();
  const [checkingContext, setCheckingContext] = useState(false);
  const lifetime = useRef(new AbortController());
  const [saved,setSaved]=useState<SavedDocument[]>([]),[savedCursor,setSavedCursor]=useState<string|null>(null);
  const [documentState,setDocumentState]=useState(''),[revisionFile,setRevisionFile]=useState<File>(),[changeReason,setChangeReason]=useState('');
  const [fragments,setFragments]=useState<{id:string;description:string;contentOnly:boolean;historyOnly:boolean}[]>([]);
  const documentEtag=useRef(''),revisionKey=useRef(crypto.randomUUID()),withdrawKey=useRef(crypto.randomUUID());
  const activeDocument=useRef<Accepted|undefined>(undefined),documentView=useRef('');
  const [sourceView,setSourceView]=useState<{key:string;version:number}>();
  const fragmentRead=useRef(0);
  const documentKey=(value:Accepted|undefined)=>value?`${value.documentId}:${value.version}:${value.jobId}`:'';
  const [accepted, setAccepted] = useState<Accepted>();
  const [job, setJob] = useState<Job>();
  const [evidence, setEvidence] = useState<Evidence[]>([]);
  const [warnings, setWarnings] = useState<string[]>([]);
  const [pipeline, setPipeline] = useState<Pipeline>();
  const [latestProfileJob, setLatestProfileJob] = useState<string>();
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const [waitingForProgress, setWaitingForProgress] = useState(false);
  const [previewWait, setPreviewWait] = useState<number>();
  const [title, setTitle] = useState("");
  const [type, setType] = useState("profile");
  const [file, setFile] = useState<File>();
  const key = useRef(crypto.randomUUID());
  const etag = useRef("");
  const uploadStorageKey = useRef<string | undefined>(undefined);
  const generation = useRef(0), mounted = useRef(true);
  const progressReadId = useRef(0);
  const current = (version: number) => mounted.current && version === generation.current;
  async function request(path: string, init?: RequestInit, progressRead = false, currentPreview?: () => boolean) {
    const read = (init?.method ?? "GET") === "GET";
    const lifecycle = AbortSignal.any([lifetime.current.signal, authSessionSignal()]);
    const headers = new Headers(init?.headers);
    if (config.mode === "Demo" && person) headers.set("X-Demo-Person", person);
    if (config.mode === "Azure") headers.set("Authorization", `Bearer ${await getToken(config)}`);
    for (let attempt = 0; ; attempt++) {
      lifecycle.throwIfAborted();
      const response = await fetch(path, { ...init, headers, signal: progressRead || path === "/api/v1/upload-context" ? lifecycle : init?.signal });
      if (response.ok) return response;
      const body = await response.json().catch(() => ({}));
      // Long previews can cross the records GET allowance. Retry this page
      // once after the server's window, keeping earlier pages in this read.
      if (read && response.status === 429 && attempt === 0 && currentPreview?.()) {
        const seconds = Number(response.headers.get("Retry-After"));
        if (Number.isInteger(seconds) && seconds > 0 && seconds <= 60) {
          setPreviewWait(seconds);
          const resume = AbortSignal.any([lifecycle, AbortSignal.timeout(seconds * 1000)]);
          if (!resume.aborted) await new Promise<void>(resolve => resume.addEventListener("abort", () => resolve(), { once: true }));
          if (!currentPreview()) throw new DOMException("Preview changed", "AbortError");
          setPreviewWait(undefined);
          continue;
        }
      }
      // The AI worker holds the access fence during an external call. Let the
      // regular progress timer handle contention instead of issuing a burst of GETs.
      if (response.status === 503 && body.code === "ACCESS_BUSY" && body.retryable !== false) {
        if (!read) throw new Error(path === "/api/v1/documents"
          ? "ほかの処理が続いているため、アップロードを受け付けられませんでした。入力内容とファイルは保持しています。少し待ってから「アップロード」を押してください。"
          : "ほかの処理が続いているため、操作を受け付けられませんでした。少し待ってからもう一度操作してください。");
        if (progressRead) throw new ProgressReadBusy();
        if (await waitForReadAccess(attempt, lifecycle)) continue;
        throw new Error("ほかの処理が続いています。しばらく待ってからもう一度読み込んでください。");
      }
      throw new Error(`${body.code ?? "接続エラー"}（${response.status}）${response.headers.get("Retry-After") ? ` ${response.headers.get("Retry-After")}秒後に再試行してください。` : ""}`);
    }
  }
  async function loadContext() {
    const version = ++generation.current; uploadStorageKey.current = undefined;
    setCheckingContext(true); setError("");
    setWaitingForProgress(false); setContext(undefined); setAccepted(undefined);activeDocument.current=undefined; setJob(undefined); setEvidence([]); setWarnings([]); setPipeline(undefined);setSaved([]);setFragments([]);setSourceView(undefined);
    try {
      const resolved: UploadContext = await (await request("/api/v1/upload-context")).json();
      if (!current(version)) return;
      if (!resolved.personId || !/^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$/.test(resolved.personId)) throw new Error("本人の登録先を確認できませんでした。");
      const storageKey = workflowStorageKey(`dse-upload-job:v2:${config.mode}:${config.tenantId || 'demo'}:${resolved.personId}`);
      uploadStorageKey.current = storageKey; setContext(resolved); setError("");
      onOwnerResolved?.(resolved.personId);
      // Legacy generic/client-person keys cannot establish the authenticated owner.
      sessionStorage.removeItem("dse-upload-job");
      if (person) sessionStorage.removeItem(`dse-upload-job:${config.tenantId}:${person}`);
      const saved = sessionStorage.getItem(storageKey);
      if (saved) {
        const value: Accepted = JSON.parse(saved);
        if (/^[A-Za-z0-9._:-]+$/.test(value.documentId) && /^(?:[A-Za-z0-9._:-]+)?$/.test(value.jobId)) { activeDocument.current=value;setAccepted(value); await refresh(value); }
      }
    }
    catch (e) { if (current(version)) setError(String(e)); }
    finally { if (current(version)) setCheckingContext(false); }
  }
  useEffect(() => {
    const controller = new AbortController();
    lifetime.current = controller;
    mounted.current = true;
    uploadStorageKey.current = undefined;
    setWaitingForProgress(false); setContext(undefined); setAccepted(undefined);activeDocument.current=undefined; setJob(undefined); setEvidence([]); setWarnings([]); setPipeline(undefined);setSaved([]);setFragments([]);setSourceView(undefined);
    setTitle(""); setFile(undefined); setBusy(false); setError(""); key.current = crypto.randomUUID();
    if (config.mode === "Demo" || onOwnerResolved) void loadContext();
    else setCheckingContext(false);
    return () => { mounted.current = false; generation.current++; uploadStorageKey.current = undefined; controller.abort(); };
  }, [config, person]);
  async function listDocuments(more=false){
    const version=generation.current;
    const page=await (await request('/api/v1/documents?pageSize=20'+(more&&savedCursor?'&continuationToken='+encodeURIComponent(savedCursor):''))).json();
    if(!current(version))return;
    setSaved(xs=>more?[...xs,...page.items]:page.items);setSavedCursor(page.continuationToken);
  }
  async function refresh(value = accepted) {
    const version = generation.current;
    if (!value || !uploadStorageKey.current || documentKey(activeDocument.current) !== documentKey(value)) return;
    const readId = ++progressReadId.current;
    setPreviewWait(undefined);
    const selected = () => current(version) && progressReadId.current === readId && documentKey(activeDocument.current) === documentKey(value);
    const readProgress = (path: string) => request(path, undefined, true);
    let completedProfileJob: string | undefined;
    try {
      let jobState:Job={status:'ready',lastErrorCode:null,resultId:null};
      if(value.jobId){const response = await readProgress(`/api/v1/jobs/${value.jobId}`);if(!selected())return;etag.current=response.headers.get('ETag')??'';jobState=await response.json();}
      if (!selected()) return;
      const docResponse=await readProgress(`/api/v1/documents/${value.documentId}`);const doc=await docResponse.json();if(!selected())return;documentEtag.current=docResponse.headers.get('ETag')??'';
      setWarnings(doc.warnings ?? []);
      const view=`${doc.id}:${doc.sourceVersion}:${doc.activeVersion}:${doc.accessVersion}`;if(documentView.current!==view){documentView.current=view;fragmentRead.current++;setFragments([]);}setSourceView(previous=>previous?.key===view?previous:{key:view,version:doc.sourceVersion});
      setDocumentState(doc.status);if(doc.status==='withdrawn'){setWaitingForProgress(false);setEvidence([]);setPipeline(undefined);setJob({status:'cancelled',lastErrorCode:null,resultId:null});return;}
      const next: Pipeline | undefined = doc.enrichmentJobId
        ? await (await readProgress(`/api/v1/documents/${value.documentId}/pipeline`)).json() : undefined;
      if (!selected()) return;
      setPipeline(next);
      if (doc.documentType === "profile" && next?.job?.status === "ready" && next.sourceVersion === doc.sourceVersion)
        completedProfileJob = next.job.id;
      // A completed job must stop the poller before a long preview can be
      // interrupted by a fresh progress read.
      setJob(jobState);
      setWaitingForProgress(false);
      // Avoid rereading every evidence page for each intermediate batch.
      const processingWorkbook = splitWorkbook(next?.workbookCapture) && activeJob(next?.job?.status);
      if (!processingWorkbook && jobState.status === "ready" && doc.activeVersion!==null) {
        const all: Evidence[] = []; let token: string | null = null;
        do {
          const path = `/api/v1/documents/${value.documentId}/evidence?pageSize=100${token ? `&continuationToken=${encodeURIComponent(token)}` : ""}`;
          const page: { items: Evidence[]; continuationToken: string | null } = await (await request(path, undefined, true, selected)).json();
          if (!selected()) return;
          all.push(...page.items); token = page.continuationToken;
        } while (token);
        setEvidence([...new Map(all.map(row => [row.id, row])).values()]);
      } else setEvidence([]);
      setError("");
    } catch (e) {
      if (!selected()) return;
      setEvidence([]);
      setWaitingForProgress(e instanceof ProgressReadBusy);
      setError(e instanceof ProgressReadBusy ? "" : String(e));
    } finally {
      // Preview and profile reads share an access fence. Start the profile
      // refresh after this preview attempt, including when the preview failed.
      if (selected() && completedProfileJob && completedProfileJob !== latestProfileJob) {
        setLatestProfileJob(completedProfileJob);
        onProfileReady?.();
      }
    }
  }
  async function chooseDocument(doc:SavedDocument){
    if(!uploadStorageKey.current)return;const value={documentId:doc.id,jobId:doc.ingestionJobId??'',version:doc.sourceVersion};fragmentRead.current++;activeDocument.current=value;setAccepted(value);setPipeline(undefined);setSourceView(undefined);setFragments([]);setEvidence([]);setChangeReason('');setRevisionFile(undefined);revisionKey.current=crypto.randomUUID();withdrawKey.current=crypto.randomUUID();sessionStorage.setItem(uploadStorageKey.current,JSON.stringify(value));await refresh(value);
  }
  async function readFragments(){
    if(!accepted)return;
    const version=generation.current,selected=documentKey(accepted),view=documentView.current,read=++fragmentRead.current;
    const valid=()=>current(version)&&fragmentRead.current===read&&documentKey(activeDocument.current)===selected&&documentView.current===view;
    try{const page=await(await request(`/api/v1/documents/${accepted.documentId}/skill-fragments`)).json();if(valid())setFragments(page.items);}
    catch(e){if(valid())setError(String(e));}
  }
  useEffect(()=>{
    if(context?.canReviewSkills&&documentState!=='withdrawn'&&sourceView&&sourceView.key===documentView.current&&pipeline?.job?.status==='ready'&&pipeline.sourceVersion===sourceView.version)void readFragments();
  },[context?.canReviewSkills,sourceView?.key,pipeline?.job?.status,pipeline?.sourceVersion,documentState]);
  async function revise(event:React.SubmitEvent){
    event.preventDefault();if(!accepted||!revisionFile||!context||!uploadStorageKey.current)return;let version=generation.current,received=false;const storageKey=uploadStorageKey.current;setBusy(true);setError('');
    try{if(revisionFile.size>context.maxBytes)throw new Error('ファイルが上限を超えています。');const body=new FormData();body.set('file',revisionFile);body.set('reason',changeReason);
      const response=await request(`/api/v1/documents/${accepted.documentId}/versions`,{method:'POST',headers:{'If-Match':documentEtag.current,'Idempotency-Key':revisionKey.current},body});
      if(!current(version)||storageKey!==uploadStorageKey.current)return;
      received=true;version=++generation.current;fragmentRead.current++;
      activeDocument.current=undefined;setAccepted(undefined);setDocumentState('queued');setSourceView(undefined);setEvidence([]);setPipeline(undefined);setFragments([]);setWarnings([]);setJob(undefined);setSaved([]);setRevisionFile(undefined);onSourceChanged?.('corrected');sessionStorage.removeItem(storageKey);
      // A successful POST already changed the source. Never restore the old view
      // if the response body is lost, malformed, or no longer belongs to this view.
      const next:Accepted=await response.json();
      if(!current(version)||storageKey!==uploadStorageKey.current)return;
      if(!next||next.documentId!==accepted.documentId||!Number.isInteger(next.version)||next.version<=accepted.version||typeof next.jobId!=='string'||!/^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$/.test(next.jobId))throw new Error('受付結果を確認できません。');
      activeDocument.current=next;setAccepted(next);sessionStorage.setItem(storageKey,JSON.stringify(next));setJob({status:'queued',lastErrorCode:null,resultId:null});revisionKey.current=crypto.randomUUID();await refresh(next);await listDocuments();
    }catch(e){if(current(version)){setEvidence([]);setFragments([]);setError(received?'訂正は受理されましたが、受付結果を読めません。再取込せず、資料一覧を更新して新版を開いてください。':String(e));}}finally{if(current(version))setBusy(false);}
  }
  async function withdraw(){
    if(!accepted||!changeReason.trim())return;let version=generation.current;setBusy(true);setError('');
    try{await request(`/api/v1/documents/${accepted.documentId}/withdraw`,{method:'POST',headers:{'Content-Type':'application/json','If-Match':documentEtag.current,'Idempotency-Key':withdrawKey.current},body:JSON.stringify({reason:changeReason})});if(!current(version))return;
      version=++generation.current;fragmentRead.current++;
      setDocumentState('withdrawn');setSourceView(undefined);setEvidence([]);setFragments([]);setPipeline(undefined);setWarnings([]);setJob({status:'cancelled',lastErrorCode:null,resultId:null});onSourceChanged?.('withdrawn');
      await refresh();await listDocuments();}
    catch(e){if(current(version)){setEvidence([]);setFragments([]);setError(String(e));}}finally{if(current(version))setBusy(false);}
  }
  useEffect(() => {
    const active = activeJob(job?.status) || activeJob(pipeline?.job?.status);
    if (!accepted || (!waitingForProgress && !active)) return;
    // Large workbooks can take longer than five minutes. Slow down on long jobs
    // and schedule the next read only after the previous one finishes.
    const started = Date.now();
    let stopped = false;
    let timer: ReturnType<typeof setTimeout>;
    function schedule() {
      const elapsed = Date.now() - started;
      timer = setTimeout(async () => {
        if (!document.hidden) await refresh(accepted);
        if (!stopped) schedule();
      }, elapsed < 30000 ? 3000 : elapsed < 300000 ? 10000 : 30000);
    }
    schedule();
    return () => {
      stopped = true;
      clearTimeout(timer);
    };
  }, [accepted?.documentId, accepted?.jobId, accepted?.version, job?.status, pipeline?.job?.id, pipeline?.job?.status, waitingForProgress]);
  async function upload(event: React.SubmitEvent) {
    event.preventDefault();
    if (busy || waitForReads) return;
    setBusy(true); setError("");
    const version = generation.current, storageKey = uploadStorageKey.current;
    try {
      if (!file || !context || !storageKey) throw new Error("ファイルと登録先を確認してください。");
      if (file.size > context.maxBytes) throw new Error("ファイルが上限を超えています。");
      const body = new FormData(); body.set("file", file); body.set("title", title); body.set("documentType", type);
      const value: Accepted = await (await request("/api/v1/documents", { method: "POST", headers: { "Idempotency-Key": key.current }, body })).json();
      if (!current(version) || storageKey !== uploadStorageKey.current) return;
      sessionStorage.setItem(storageKey, JSON.stringify(value));
      activeDocument.current=value;setAccepted(value); setPipeline(undefined); setEvidence([]); setJob({ status: "queued", lastErrorCode: null, resultId: null }); await refresh(value);await listDocuments();
    } catch (e) { if (current(version)) setError(e instanceof Error ? e.message : String(e)); } finally { if (current(version)) setBusy(false); }
  }
  async function retry() {
    const version = generation.current, storageKey = uploadStorageKey.current;
    if (!accepted || !storageKey) return;
    setBusy(true);
    try {
      const result = await (await request(`/api/v1/jobs/${accepted.jobId}/retry`, { method: "POST", headers: { "Content-Type": "application/json", "If-Match": etag.current, "Idempotency-Key": crypto.randomUUID() }, body: JSON.stringify({ reason: "画面から手動再実行" }) })).json();
      if (!current(version) || storageKey !== uploadStorageKey.current) return;
      const next = { ...accepted, jobId: result.jobId };activeDocument.current=next; sessionStorage.setItem(storageKey, JSON.stringify(next)); setAccepted(next); await refresh(next);
    } catch (e) { if (current(version)) setError(String(e)); } finally { if (current(version)) setBusy(false); }
  }
  async function retryEnrichment() {
    const previous = pipeline?.job;
    if (!previous || !accepted || busy) return;
    const version = generation.current;
    const selected = () => current(version) && documentKey(activeDocument.current) === documentKey(accepted);
    setBusy(true);
    setError("");
    try {
      await request(`/api/v1/jobs/${previous.id}/retry`, {
        method: "POST",
        headers: { "Content-Type": "application/json", "If-Match": previous.etag, "Idempotency-Key": crypto.randomUUID() },
        body: JSON.stringify({ reason: "構造化・分類の手動再実行" }),
      });
      if (!selected()) return;
      // The new job belongs to the same document. A busy read must not expose
      // the superseded retry action or resubmit the original upload.
      setPipeline(undefined);
      setWaitingForProgress(true);
      await refresh(accepted);
    } catch (e) { if (selected()) setError(e instanceof Error ? e.message : String(e)); }
    finally { if (current(version)) setBusy(false); }
  }
  async function original() {
    const version = generation.current;
    if (!accepted || !uploadStorageKey.current) return;
    try {
      const response = await request(`/api/v1/documents/${accepted.documentId}/original`);
      const blob = await response.blob(); if (!current(version)) return;
      const url = URL.createObjectURL(blob); const link = document.createElement("a");
      link.href = url; link.download = `${accepted.documentId}.${response.headers.get("Content-Type")?.includes("spreadsheet") ? "xlsx" : "docx"}`;
      link.click(); setTimeout(() => URL.revokeObjectURL(url), 10000);
    } catch (e) { if (current(version)) setError(String(e)); }
  }
  return <section className="panel documents" aria-labelledby="documents-title">
    <h2 id="documents-title" tabIndex={-1}>文書を取り込む</h2>
    <p>ダミーのWord（docx）・Excel（xlsx）を登録できます。画像OCRは対象外です。構造化・分類・検索投影の状態を下に表示します。</p>
    <p>Excelは全シートのテキストと出典を取り込みます。Google スプレッドシートはExcel形式で書き出して登録してください。</p>
    {!context ? checkingContext ? <p role="status">登録先を確認しています…</p> : <button onClick={loadContext}>登録先を確認する</button> : <p>対象者：{context.personId} ／ 部署：{context.departmentId} ／ 閲覧範囲：{context.scopeIds.join("、")} ／ 上限：{context.maxBytes / 1024 / 1024} MiB</p>}
    {context&&<section aria-label="保存した資料"><h3>保存した資料</h3><p>資料一覧を更新すると、保存した資料を開けます。</p><button disabled={busy} onClick={()=>void listDocuments().catch(e=>setError(String(e)))}>資料一覧を更新</button><ul>{saved.map(doc=><li key={doc.id}><button disabled={busy} onClick={()=>void chooseDocument(doc)}>{doc.title}（第{doc.sourceVersion}版{doc.status==='withdrawn'?'・撤回済み':''}）</button></li>)}</ul>{savedCursor&&<button disabled={busy} onClick={()=>void listDocuments(true).catch(e=>setError(String(e)))}>次の資料を読む</button>}</section>}
    <form onSubmit={upload}>
      <label htmlFor="document-title">文書名</label><input id="document-title" value={title} required maxLength={300} onChange={e => { setTitle(e.target.value); key.current = crypto.randomUUID(); }} />
      <label htmlFor="document-type">文書種別</label><select id="document-type" value={type} onChange={e => { setType(e.target.value); key.current = crypto.randomUUID(); }}><option value="profile">職歴・スキル</option><option value="report">部署週報</option><option value="case">事例</option></select>
      <label htmlFor="document-file">原本ファイル</label><input key={`${config.mode}:${config.tenantId}:${person ?? ''}`} id="document-file" type="file" accept=".docx,.xlsx" required onChange={e => { setFile(e.target.files?.[0]); key.current = crypto.randomUUID(); }} />
      <button disabled={busy || !context || waitForReads} type="submit">{busy ? "処理しています…" : "アップロード"}</button>
      {context && waitForReads && !busy && <p>マイページの読み込みが終わるとアップロードできます。</p>}
    </form>
    {error && <p role="alert">{error}</p>}
    {accepted && <div><p role="status">{waitingForProgress
      ? "処理中のため、しばらくしてから進捗を自動で確認します。"
      : <>{statuses[job?.status ?? "queued"]} ／ AI構造化：{pipeline?.job?.status === "ready" ? "検索投影済み" : pipeline?.job ? (statuses[pipeline.job.status] ?? pipeline.job.status) : "未実施"}</>}</p><p>文書ID：{accepted.documentId} ／ 版：{pipeline?.sourceVersion ?? accepted.version}</p>
      {onProfileReady && latestProfileJob && pipeline?.job?.status === "ready" && latestProfileJob === pipeline.job.id &&
        <button onClick={() => {
          const heading = document.getElementById("skill-overview-title");
          heading?.focus({ preventScroll: true });
          heading?.scrollIntoView({ block: "start" });
        }}>登録されたスキルを見る</button>}
      {pipeline && <div><p>{pipeline.processingMode === "live" ? "実AI処理" : pipeline.processingMode === "fixture" ? "fixture（fake AI）" : "処理方式未確定"} ／ 抽出版：{pipeline.sourceVersion}</p>
        <p>構造化・分類ジョブ：{pipeline.job?.id} ／ 結果：{pipeline.resultId || "未確定"}</p>
        {pipeline.runs && pipeline.runs.length > 0 && <details><summary>各段階の成否・根拠・モデル版</summary>{pipeline.runs.map(run => <p key={run.id}>{run.operation === "structureWorkbook" ? "Excel構造化" : run.operation === "structure" ? "構造化" : run.operation === "extractSkills" ? "具体スキル抽出" : "分類"}：{run.status} {run.errorCode} ／ モデル：{run.trace.modelId ?? "未呼出し"} ／ プロンプト：{run.trace.promptVersion} ／ 分類体系：{run.trace.taxonomyVersion} ／ データ版：{run.trace.dataVersion} ／ 試行：{run.trace.attemptCount} ／ tokens：{run.trace.inputTokens}/{run.trace.outputTokens} ／ 根拠：{run.trace.evidenceIds.join("、")}</p>)}{pipeline.moreRuns && <p>最初の100件を表示しています。</p>}</details>}
        <WorkbookProgress pipeline={pipeline} />
        {pipeline.job?.lastErrorCode && <p>AI処理詳細：{pipeline.job.lastErrorCode}</p>}
        {!waitingForProgress && pipeline.job && ["failed", "needs_review", "budget_stopped", "queued", "cancelled"].includes(pipeline.job.status) &&
          <button disabled={busy} onClick={retryEnrichment}>構造化・分類を再実行</button>}
      </div>}
      {job?.lastErrorCode && <p>詳細：{job.lastErrorCode}</p>}
      <button onClick={() => refresh()}>進捗を更新</button> <button disabled={documentState==='withdrawn'} onClick={original}>原本を取得</button>
      {!waitingForProgress && job && ["failed", "needs_review", "queued", "budget_stopped"].includes(job.status) && <button disabled={busy} onClick={retry}>再実行・再通知</button>}
      {warnings.map(w => <p key={w}>{warningLabels[w] ?? w}</p>)}
      {documentState==='withdrawn'?<p role="status">この資料は撤回済みです。以前の原文は検索・候補確認に使いません。</p>:<section aria-label="資料の訂正と撤回"><h3>資料の訂正・撤回</h3><p>訂正すると旧版を検索から外し、新版を通常の取込処理へ送ります。過去の版と承認履歴は残します。</p><form onSubmit={e=>void revise(e)}><label>訂正・撤回の理由<input value={changeReason} maxLength={500} required onChange={e=>{setChangeReason(e.target.value);revisionKey.current=crypto.randomUUID();withdrawKey.current=crypto.randomUUID();}}/></label><label>訂正版の原本<input type="file" accept=".docx,.xlsx" onChange={e=>{setRevisionFile(e.target.files?.[0]);revisionKey.current=crypto.randomUUID();}}/></label><button disabled={busy||!revisionFile||!changeReason.trim()}>訂正版を取り込む</button><button type="button" disabled={busy||!changeReason.trim()} onClick={()=>void withdraw()}>この資料を撤回する</button></form>
      {context?.canReviewSkills&&<>{pipeline?.job?.status==='ready'&&<><h3>技能ID検索への次の手順</h3><p>構造化・分類の投影が完了しました。技能ID検索には、下の断片から保存済み抽出を収集して現在の辞書と照合します。未登録の技能は人の承認後に利用します。ここでは収集・承認・AIの追加実行は行いません。</p></>}<button disabled={busy} onClick={()=>void readFragments()}>技能候補の元になる断片を確認</button>{fragments.length>0?<ul>{fragments.map(f=><li key={f.id}><p>{f.description} ／ {f.contentOnly?'知識内容のみ':'経験候補・本人未確認'}</p>{!f.historyOnly&&<a href={workflowHref('/skill-dictionary.html?fragment='+encodeURIComponent(f.id))}>この断片の保存済み抽出を確認する</a>}</li>)}</ul>:<p>技能候補の確認では、現在の原文と保存済み抽出だけを読みます。</p>}</>}
      </section>}
      {previewWait && <p aria-live="polite">出典プレビューの読み込みが混み合っています。{previewWait}秒後に続きから再開します。</p>}
      {evidence.length > 0 && <h3>出典プレビュー</h3>}{evidence.map(span => <article key={span.id}><h4>{span.location.label}</h4><p className="evidence-text">{span.text}</p></article>)}
    </div>}
  </section>;
}
