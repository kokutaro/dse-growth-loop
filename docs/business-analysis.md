# 許可済み課題の手動分析（ローカル版）

## 2026-12-27 のローカル動作確認

`OPENAI_API_KEY` を環境変数かローカルの `.env` に設定し、リポジトリのルートで `python3 scripts/run-local.py --openai` を実行する。[マイページ](http://127.0.0.1:5190/#profile)で相談者として「許可済み課題の分析」を開き、「今すぐ分析」を押すと、承認と分析同意を確認できた公開要約を OpenAI API に送信する。利用料が発生するため、架空のデータだけを使う。この起動方法の分析期限は75秒、1回の API 呼び出しの期限は60秒。アプリ側の累積予算台帳は無効になる。

専用のローカル保存先で、架空の星灯台点検に関する公開要約3件を使い、アプリの API から `gpt-6-luna` を修正前後に各1回呼び出した。初回は「既存の対応」に要約にない口頭での補足が含まれた。この項目を参加者の申告の逐語引用に変更したところ、再実行では共同確認と手順の再利用条件についての原文だけが表示用データに入った。

修正後の実行では、判断の引き継ぎ不足が共通課題に挙がり、判断根拠と引き継ぎ内容を記録する仕組みが仮説として示された。根拠IDと公開要約の本文が3件とも一致し、2部署・申告工数12時間・未解決2件の集計、権限のない利用者への403応答も確認した。入力1,086トークン、出力430トークン、再試行0回。要約本文は3件とも同一であり、仮説の品質や市場性の評価は別途必要になる。

## 2026-10-17：発生部署の正本と同意の再確認

部署と履歴、参加epoch、公開・分析・表示名の同意を[手動ダミー部署正本](organization-authority.md)へ接続した。旧tokenの同意は再有効化・値の復元だけでは復活しない。以下の2026-10-11の記録は当時の実装境界であり、現行の確認版・復元手順はリンク先を参照する。実環境受入が完了したという意味ではない。

Issue #15 の Demo/Mock と Live 向け輸送・費用台帳・管理用復旧のコードを実装した。自動テストでは fake IAiTransport とローカル保存でコード経路を検証する。実社員データの利用、Azure Job の配置・起動と Azure 復旧は未実施であり、実社員用の匿名ワークスペースも引き続き閉じる。

## 利用範囲と同意

相談者のマイページで「許可済み課題の分析」を開き、「今すぐ分析」を押す。OpenAI API を使う Live モードでは送信と課金について画面に表示する。Mock モードの見出しには「ローカル検証」と表示する。5メニューは維持し、人材検索を中心にしない。Demo の相談者だけに analyst を追加した。本番 Auth bindings は変更していない。

分析は `member` と `analyst` が必要で、実施者の scope 内にある公開知識を使用する。正本の公開版・参加者・双方の公開同意と別の分析同意を毎回確認する。入力は承認済み要約と、その版に含まれる公開申告情報だけ。原会話、個人プロフィール、非公開工数から推測しない。

要約編集で任意の `analysisMetadata` を保存する。公開用部署コード、解決状態、申告工数、発生回数、申告評価は各項目 nullable。空欄は不明、未評価は0点にしない。部署コードは公開可能なIDで、氏名や実部署名を記入しない。正本と catalog の同版コピーが一致する時だけ分析に使う。申告情報だけの編集でも版・権限版を増やし、双方同意・承認・検索公開を取り消す。未保存の編集がある間も同意・承認を禁止する。

## 分析・結果・人の判断

同じ challenge または元 session に由来する要約・週報・改訂版を一つの独立課題にまとめる。承認済み課題本文の正規化語、または現行投影の分類 Probability>=0.3 で候補をグループ化し、Top1だけに絞らない。Mock は共通課題確認・価値仮説の固定応答であり、意味的一致・市場性の実測ではない。

件数、部署数、再発課題数、未解決率、申告工数、低評価課題数はコードで計算する。欠損がある指標は null。初期条件は独立3課題・複数部署で、設定可能なデモ用パラメーター。需要・市場規模の採用基準ではない。表示する仮説は対象・共通課題・既存対応・価値仮説・反証・次に確認すること・許可済み要約ID。根拠にないIDと空の仮説を拒否する。

候補ごとに candidate / investigating / on_hold / rejected を人が保存する。根拠、件数や分析同意が変われば、保存済み仮説・集計・除外理由をまとめて非表示にする。APIは結果の再照合から応答のシリアライズまで tenant fence を保持する。画面も再読・定期確認が失敗したら結果を閉じる。

## APIと上限

- `GET /api/v1/business-analysis/capabilities`: allowed/enabled/reason/configVersion/mode、自己専用cache区画requestOwnerKey、サーバー時計currentTime。cache keyは認可credentialではなく、非analystにはkey/timeを返さない。
- `POST /api/v1/business-analysis` に `{runId,cutoff,configVersion}` を渡す。`configVersion` は capabilities の値、`Idempotency-Key` は runId と同じ値を使う。
- `GET /api/v1/business-analysis/{runId}`: 実施者本人・権限・現在の正本を再確認する。
- `GET /api/v1/business-analysis/{runId}/sources/{knowledgeId}`: 実施者本人、run内の根拠、全入力の現在の同意・版を確認して公開要約を返す。原会話のID・参加者・principal・部署IDは返さず、公開DTOのdepartmentIdはnull。内部の別部署集計は維持する。UIは本文確認後に候補の判断を保存できる。
- `PATCH /api/v1/business-analysis/{runId}/decision`: `{status,groupId?}`、Idempotency-KeyとIf-Match必須。groupId省略は全候補一括、UIは候補別。

手動分析APIの実行契約は上記とコード・統合テストで確認した。[OpenAPI 3.1](specs/openapi-business-analysis-v1.json)に5経路・入力/応答DTO・権限と同意・冪等と競合・停止境界を記載し、契約検証を追加した。

UIはrunId/cutoff/configVersionを本人cache区画へ保存し、画面移動/reload後は同じrunをGET確認する。停止中も保存済みGETだけ可能で、404時にPOSTしない。400未受理ならserverのcurrentTimeと現在configVersionへ同じrunIdのまま訂正し、次の手動確認でGETを先に行う。既存runがあれば再送せず、bodyが違う既存runはserverの冪等照合で拒否し、別runIdへ自動置換しない。公開・分析同意は同意時Principalと現在Binding/member/Grant範囲/原Profile ownerを再照合する。

runId/cutoff/config/上限/正本manifestとinputHashを固定する。同じ要求は再読し、失敗したAIを自動再送しない。既定は50入力、要約合計8000 UTF-8 bytes、30秒、tenant当たり永続スロット1件、試行1回。最小課題数と部署数は `BusinessAnalysis:MinimumIndependentChallenges` / `MinimumDepartments`。入力・設定・部署情報不足、予算停止、途中失敗、処理中を区別する。

Live は OpenAI API の Chat Completions に `store=false` と厳密な JSON Schema を指定して仮説を作る。[共通設定](ai-adapters.md)の `OPENAI_API_KEY` とモデル、`Ai:Mode=Live`、`BusinessAnalysis:Enabled=true`、`AiUsage:Stopped=false`、`AiUsage:LiveOptIn=true` が必要。Ledger では共有予算、単価と為替の値・版も検査する。`Data:Mode=Demo` は Development 環境のテナント `demo` と永続保存先 `Data:LocalPath`、`Data:Mode=Azure` は `Auth:TenantId` で指定したテナントに限る。無効は501、停止または未 opt-in は409、設定不備は422で、分析 run を作る前に拒否する。Mock も `AiUsage:Stopped` が未指定・true・不正値なら停止する。

タイムアウトでプロバイダーの停止を確証できない場合は `recoveryRequired=true`、永続スロットblocked、新規runを拒否する。送信後の通信切断・応答上限超過でも終結が不明なら保守的に保持する。API/Worker停止とプロバイダー側の旧要求終結を外部の証跡で確認し、正本/同意と保存runを調査してから明示復旧が必要。slotを自動解放したり、ストアを消して再実行したりしない。

## ローカル手動Worker・Job定義

ローカルの `--analyze-business` は Development・Demo と永続 `Data__LocalPath` で使う。下の例は無料の Mock。OpenAI API を使う場合は上記の Live 設定を使う。`BusinessAnalysis__PersonId`、`RunId`、`Cutoff` を明示する。Demo では Mock・Live とも `BusinessAnalysis__DemoFixtures=true` の時だけ fixture を追加し、利用者の訂正・撤回を上書きしない。初期データの作成時に OpenAI API は呼ばない。検索投影のない分析専用ダミー3件を使う。AppHostはこれを有効にするが、通常のE2Eは無効、分析E2Eだけ有効。

```sh
analysis_cutoff=$(date -u +%Y-%m-%dT%H:%M:%SZ)
DOTNET_ENVIRONMENT=Development Data__Mode=Demo Ai__Mode=Mock \
Data__LocalPath="$PWD/.artifacts/manual-analysis" AiUsage__Stopped=false \
BusinessAnalysis__DemoFixtures=true BusinessAnalysis__PersonId=demo-person-01 \
BusinessAnalysis__RunId=analysis-local-example \
BusinessAnalysis__Cutoff="$analysis_cutoff" \
dotnet run --project src/Dse.Worker -- --analyze-business
```

Cutoff は実行時点以前のUTC値を指定する。再実行は同じcutoffと設定を維持する。

Bicep は `deployBusinessAnalysisJob=false` が既定。`DEPLOY_BUSINESS_ANALYSIS_JOB=false` と同期し、明示配置のみ。Manual、並列1、完了1、180秒、再試行0。定期トリガーを作らない。Azureでの `--analyze-business` は本番 identity binding の analyst とmember、Liveの明示配置・予算・固定モデル契約が必要で、repoやcredentialを解決する前に検証する。Jobの配置/起動とLive輸送の有効化は今回行っていない。

再利用する Job テンプレートに実行者・run ID・cutoff を固定保存しない。既定テンプレートをそのまま起動すると、この3値が不足して Worker が拒否する。Azureでは各回の execution override に必須値を渡す。`deploy.py analysis-plan` は、取得・レビュー済みの private ARM Job snapshot から起動用 JSON をローカルに準備する。Azure CLI・認証・`.env` の読み取りや Job 起動は行わない。

```sh
python3 scripts/deploy.py analysis-plan \
  --analysis-job-snapshot /private/path/reviewed-job.json \
  --analysis-person-id REVIEWED_BOUND_ANALYST_PERSON_ID \
  --analysis-run-id APPROVED_FIXED_RUN_ID \
  --analysis-cutoff APPROVED_ISO8601_TIMESTAMP_WITH_OFFSET \
  --analysis-output /private/path/new-execution-template.json
```

対象は `dse-business-analysis`、Manual/180秒/再試行0/並列1、analysis container の既存 command/image/resources と照合する。出力は上書きせず mode 0600 で作り、既存の環境値と secretRef、AI停止・予算・単価/FX・モデル・本人紐付けを保持して3値だけを置き換える。停止解除や実行有効化は自動で行わない。snapshot と出力に private 設定が含まれ得るため Git/通常ログへ保存しない。

別途承認した単一検証枠で、現在の Job/template の一致、本人の analyst/member binding、モデル/予算、累計稼働、独立停止と復元の準備を確認した操作者だけが、承認済み既存 Job の `/start?api-version=2025-07-01` へ出力 JSON を送信する。JSON は `containers`（必要なら `initContainers`）を持つ execution template であり、Job 全体の ARM 定義ではない。[Microsoft の起動 API 契約](https://learn.microsoft.com/en-us/rest/api/resource-manager/containerapps/jobs/start?view=rest-resource-manager-containerapps-2025-07-01)に従う。既定値だけの `az containerapp job start` は使わない。今回確認したのは offline の生成・入力拒否・設定保持だけで、実Azure起動・停止/復元の成功ではない。

前段の検証は [既存結果](validation-results/20261011-remaining-issues/results.md)、Liveアダプター・復旧CLIの追加ローカル検証は [追加結果](validation-results/20261011-production-contracts/results.md)。全体受入と実環境再開条件は [残Issueの棚卸し](remaining-issues-acceptance-20261011.md)。

## Live の輸送と費用境界

Demo と Azure の Live の設定版は `business-analysis-live-v1`、Demo の Mock は互換の `business-analysis-demo-v1`。モデル・価格・FX・入力/出力/予算/時間上限・prompt版をconfigurationHashに固定し、run/cutoff/業務上限と共にrequestHashへ含める。同じrunIdで設定を変えると409になり、成功・失敗・中断runとも再送しない。GETはAI停止中でも保存結果を読めるが、毎回のrole/scope/全入力正本・同意照合で失効した結果を閉じる。

Live のプロンプトは `business-hypothesis-v3`。LLMへ送るのは承認済み公開要約のid/version/textだけ。原チャット、元session/主体ID、プロフィール、非公開情報と集計値を送らない。モデルは全入力に共通課題があるか確認し、なければ `commonProblemConfirmed=false,hypothesis=null` を返す。JSONキー・型・生成する5項目の非空文字列と長さ、根拠IDの全入力一致を厳密に検証する。拒否・打切・モデル違い・不明ID・財務値の追加などを拒否する。財務語を含む引用は公開要約の逐語引用だけ許容する。この検査は意味的妥当性を保証しないため、反証と次の顧客確認を人が読む。件数・部署・工数・比率は引き続きコード計算である。

既存の対応（`existingWorkaround`）には、公開要約の「試したこと」欄のうち、根拠付きの参加者申告（`participant_report`）だけを重複を除いて引用する。提案や否定も原文のまま残し、実施状況は確認が必要と明示する。推測・不明の記載は使わない。引用できる申告がなければ「未確認」、全文が1,500文字を超える場合は各公開要約の確認を案内する。

送信前に、要約正本・公開版・双方の分析同意・scope・membershipを再確認してtenant fenceを保持する。送信本文のUTF-8 byte数を保守的token上界として上限確認し、既存共有AiLedgerへinput/outputの全上限で予約する。AiUsageのMaxAttemptsに関わらず送信1回・retry0。輸送は既存IAiTransportを使い、固定モデル/endpoint、応答byte上限、期限、usageの非負整数・非推定を要求する。実usageが判明すれば共通台帳のJPY/tokensに精算する。usageなし/不正なら全予約額をuncertainとして保持し、上限超過は共有gateをblockedにする。日/週の承認予算・他機能の予約も同じ台帳に合算する。

新Live traceのrequestUnitsは未測定を0とせずnull/not_collected。輸送操作と原本/fence/監査/台帳の各保存操作は既存OperationMeasurementsへ接続する。ローカルfakeのRUはnullで、SDK内部再試行や全費用測定は未完了、Issue #34のcomplete/acceptance gateはfalseのまま。

AiRun監査にはjob ID、モデル/価格/FX/prompt、入力hashと公開根拠版、provider request ID、usage、試行1回/再試行0、時間、失敗コードを保存する。原文/生成仮説をAiRun監査へ重複保存しない。タイムアウトや通信切断で実要求の終結が不明な時はpending予約の額とshared gate占有を維持し、business-analysis-slotもblockedにする。CancellationTokenやWaitAsyncは遠隔停止の証明ではない。

## 証跡を伴うオフライン復旧

HTTP復旧APIは公開しない。Workerの `--inspect-business-analysis-recovery` はrun/slotのETag・状態・一致と対象runのpending予約IDを読み取るだけ。`--recover-business-analysis` は次を明示したoperator+analystの管理操作である。

- `AiUsage:Stopped=true`、`LiveOptIn=false`。全API/Workerの終了とプロバイダー側要求の終結を別手段で確認し、`Recovery:ApiStopped` / `WorkerStopped` / `ProvidersStopped=true` を指定する。
- `Recovery:OperatorPersonId`（Azureは現行binding）、`OwnerPrincipalId`、`RunId`、`RunETag`、`SlotETag`、`ApprovalReference`、`StopEvidenceReference`、64桁SHA256の`StopEvidenceSha256`、正確な`PendingReservationIds`配列。
- DemoはDevelopment・Data:LocalPathと`Recovery:LocalOperatorConfirmed=true`が必須。これはダミー保存先への明示ローカル許可で、本番認証の検証ではない。HTTP Demoのoperator権限は増やさない。

これらのtrueフラグやdigestの形式検査は、外部プロセスが終了した実証そのものではない。operatorが実際の停止証跡を独立に確認し、その参照とdigestを付けてオフライン操作する前提であり、稼働中のAPI/Workerと同時に実行してはならない。実Azureの操作は別途費用上限・停止手順・権限の承認が必要で、今回は実行しない。

復旧serviceはrole/tenant/scope、run所有者、run/slot ETag、slotの対象run、全pending予約IDを照合する。保持中のaccess fenceは勝手に解除せず `RECOVERY_REQUIRES_FENCE_RECOVERY` で拒否し、既存の証跡付きfence復旧を別途要求する。対象runの派生候補・集計・manifestを消してabortedにし、対象slotだけreadyに戻し、対象pending予約を全予約額のuncertainとして共通gateから解除する。日/週の金額・tokens/callsは払い戻さず、他runの予約・slotや共有blocked状態は変更しない。単一catalog batchのCASで保存し、安全な参照・digest・結果だけを監査に残す。同じapprovalと同じ要求の再送は同じreceiptを返す。違う証跡/予約/ETagは競合し、AIの自動再試行や再開は起こさない。

Worker入口に加えて復旧service自身も、現在のPersonAuthorityと設定に一致するoperator/analyst・principal・scope・accessEpochを検査する。inspectの出力前、復旧receiptの再読込結果を返す前、復旧batchの直前にも再照合する。正本上のroleを持たない呼出者、失効後の古いactor、役割/本人紐付けが設定と不一致の主体は拒否し、CLIのselectorや過去のreceiptから権限を補わない。

復旧batchにはcontrol・管理者PersonAuthority・解放済みaccess fenceの同値ReplaceをCAS条件として含める。最終検査後に失効・所属変更・別操作のfence取得があれば、復旧のrun/slot/予約/gate更新を一括拒否する。正本のrole/scope/enabled/generation/revision/accessEpochやfenceのholder値は変えず、guard行のETagだけが進むため、別の管理変更には新しいETagを取得する。inspectと同じreceiptの再読込はguard行も書き換えない。fenceが欠損・不正なら `RECOVERY_FENCE_INCONSISTENT`、正本が検査中に変われば失効または `STALE_AUTHORITY`、検査後の競合は `StoreConflictException` とし、停止証拠と状態を再確認する。外部プロセスの終結をこのCASだけで保証したとは扱わない。

正本初期化や復元後にoperatorだけを残した状態では、復旧用analyst権限を自動追加しない。別途確認した管理主体・権限と停止証跡が必要である。[2026-10-17のローカル回帰と受入の残範囲](validation-results/20261017-analysis-recovery-authority/results.md)を参照。

保存済み結果・承認済み根拠の取得・判断の新規保存/receipt再読込でも、設定を持つ同じAuthorityProviderで分析主体の現在の正本とbinding/role/scope/OIDを照合する。根拠取得・判断は保存行を読む前にも検査する。資料の同意者だけを調べて分析主体を見落とさず、本文消費callbackへ渡す前に拒否する。偽principalは正本認可で `AUTHORITY_REVOKED`、現在も認可された別所有者は `NOT_FOUND`。設定不一致による拒否で保存済み分析・判断receipt・正本を書き換えたりAIを再送したりしない。[非参加者の分析主体を使った回帰](validation-results/20261017-analysis-reader-authority/results.md)を参照。

fake輸送とLocalRecordStoreのテストは、Liveモード設定・共有台帳・再起動時再送禁止・不正応答・入力上限・予算停止・timeout保守保持・オフライン復旧のコード契約を確認するためのもの。実AI共通課題判定、事業仮説の品質、実認証とAzureの費用/停止は合格と呼ばない。

識別子検査は許可公開正本に既にあるparticipant/owner/承認者/scope/部署/根拠参照と必要なsession/challenge link、呼出者のIDに限定し、既知literal・email/GUID/内部ID prefix形状を入力/titleと生成本文で拒否する。検査のためにpersonやprivate profile、原チャット、非同意者の資料を追加照会しない。既知でない人名・職務記述による間接特定などの意味的匿名化は保証しない。実社員の匿名ワークスペースを開ける前に、これを別の品質・プライバシー受入条件として検証する。

2026-10-11 の統合再検証で .NET 全531件が成功し、このうち BusinessAnalysisTests は52件すべて成功した。ローカルの独立ダミー保存先で管理CLIのinspect/apply/同じ要求の再送を確認し、同じreceipt、派生情報の消去、slot=ready、払い戻しJPY=0を確認した。これは外部停止の実証ではなく、remoteStopProved=false・Azure操作0・有料AI呼出し0として記録する。

## 合成データ検証サマリーの独立ファイル出力

`Dse.Worker --export-business-validation` は、既に完了したローカル合成データ分析の**数値検証サマリーだけ**を専用ファイルへ保存する。新しい分析・AI送信・公開・人の判断・業務記録の作成は行わない。通常の `--analyze-business` は変更しない。R5固有の入力・ID・接続先・運用スクリプトは製品に含めない。

既定は無効。このコマンドの設定は環境変数だけを読む。Host・設定ファイルwatcher・サービスを生成する前に検査し、次の全条件が必要で、共有環境のProduction/Azure/Live構成では拒否する。共有配備時にこれらの設定を追加・変更しない。

- `DOTNET_ENVIRONMENT=Development`、`Data__Mode=Demo`、`Ai__Mode=Mock`。
- `AiUsage__Stopped=true`、`AiUsage__LiveOptIn=false`。
- `ValidationExport__Enabled=true`、`ValidationExport__Synthetic=true`。
- `Data__LocalPath` は既存の合成データ用ローカル正本の絶対パス。`records.json` が必要で、自動初期化・seed・Azureへのfallbackをしない。
- `ValidationExport__PersonId` は既存の同じ実行所有者、`ValidationExport__RunId` は既存の完了済みfixture分析。現在の正本に `member`・`analyst`・`operator` と対象scopeが必要。設定や入力のroleだけでは付与しない。このコマンドは主体・権限を新設しない。
- `ValidationExport__Directory` は事前に用意した非公開の絶対パスのディレクトリ（Unix 0700）。正本ディレクトリ内、アプリ配布ディレクトリ内、symlink、存在しない/他者に読めるディレクトリは拒否。Windowsは非対応として拒否する。
- `ValidationExport__FileName` は既存でない単一の `名前.json`。絶対パスや相対移動は不可。

通常の `BusinessAnalysisService.ConsumeAsync` 内で、所有者・scope・現行公開版・双方の公開/分析同意・authorityを再照合する。同じフェンス内でoperatorも再確認し、完了/fixture/未確定推論なしを検証する。失効・撤回・フェンス保持中は出力しない。フェンスの取得・解放以外のアプリ正本・承認・AI台帳は変更しない。

出力schema `synthetic-business-validation-v1` は、合成データ/完了フラグと各groupの独立課題数、部署数、申告時間、根拠数・引用数のみ。本文・仮説文・入力・source/run/group/tenant/person ID・認証情報・任意の監査payloadをコピーしない。ログへは固定の成功文言または安全なエラーコードだけを出し、ファイル内容・パスは出さない。共有ログやBlobへアップロードする経路はない。

ファイルはCreateNew/0600で保存し、flush・再読を行う。専用ディレクトリ内のrun所有者単位の `.validation-<hash>.claim` もCreateNewで先に保存し、別名での重複試行も拒否する。コマンドはモデルを呼ばないため推論の重複送信は発生しない。既存ファイルやclaimは削除・上書きせず、書込み失敗・結果不明を自動再送しない。出力開始後の未知のI/O障害では通常の非期限フェンスが残り得る。保存物と停止状態を照合し、必要なら既存の正規フェンス復旧手順を使う。自動解除やclaim削除でやり直さない。

これは数値・引用整合のファイル検証であり、実モデル品質の再検証や通常UIへの新結果登録ではない。ローカルの合成データへの本人/模擬同意を、別環境の同意へ持ち込める機能でもない。
