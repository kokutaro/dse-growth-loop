# AI アダプターと使用量の管理

[AI とデータの流れ](diagrams/ai-guide.html) で、各操作の送信内容、モデルと指示の版、保存先、閲覧者を確認できる。[実行履歴](diagrams/ai-guide.html#history) では、ローカルで保存した実送信と、保存済み応答の再利用を別に集計している。

## ローカルでの試し方

[ローカル起動](../README.md#ローカルですぐに試す)で `python3 scripts/run-local.py --openai` を実行すると、[自然文検索](http://127.0.0.1:5190/validation.html)を架空データで試せる。実行時にルートの `.env` または環境変数から `OPENAI_API_KEY` だけを取り込む。キーをブラウザーやビルド用の子プロセス、コマンド引数に渡さない。実推論は有料。質問、会話、アップロードする資料などはすべてダミーに限る。

`--openai` を外すと同じ画面を Mock で使える。起動スクリプトはループバックに限定し、ローカルに実行状態を永続化する。Demo での権限、本人の同意、公開範囲、テスト人物の隔離はそのまま適用する。専用の技能辞書デモには外部 AI 送信の制限がある。

## 提供元と設定

アプリの Live 推論はサーバーから `https://api.openai.com/v1/chat/completions` に送る。送信先は固定し、リダイレクトを許可しない。各処理が受け取るのは1件の構造化 JSON で、外部ツールの選択やエージェント間の引き継ぎはない。ジョブ、認可、会話履歴は既存のアプリが管理する。

| 項目 | ローカルの `--openai` 設定 |
|---|---|
| `Data__Mode` / `Ai__Mode` | `Demo` / `Live` |
| `AiUsage__Stopped` / `AiUsage__LiveOptIn` | `false` / `true` |
| `OpenAI__ModelId` | `gpt-6-luna` |
| `OpenAI__InputUsdPerMillion` / `OpenAI__OutputUsdPerMillion` | `0.10` / `0.50` |
| `AiUsage__MaxInputTokens` / `AiUsage__MaxOutputTokens` | `16000` / `8000` |
| `OpenAI__OutputLimit` | `8000` |
| `AiUsage__MaxAttempts` / `AiUsage__MaxConcurrency` / `AiUsage__TimeoutSeconds` | `1` / `1` / `60` |
| `AiUsage__AccountingMode` | `Disabled`。累積費用は OpenAI 側で管理 |

日付のない `gpt-6-luna` はローカル保存先のある Demo で累積予算台帳が無効の場合に限って許可する。API が返すモデル名と指定値を照合する。日付付きのモデルと違い、同じ名前でも提供元の更新で結果が変わる可能性がある。

この起動スクリプトの設定は Azure への配置や単独で起動する API/Worker には適用しない。単独構成では日付付きモデルと正の入出力単価を明示し、モデルの出力上限を共通出力枠以上にする。Demo の Live には `Data__LocalPath` が必要。Azure では [Key Vault の版指定参照](deployment.md#azure-で-openai-api-を有効にする場合)を使い、キーの値を Bicep や配置引数に埋め込まない。単価は [モデル情報](https://developers.openai.com/api/docs/models/gpt-6-luna)で利用時に確認する。

## 呼出し境界

`AiCodecs.StructuredRequest` で `store=false`、`max_completion_tokens`、[Structured Outputs](https://developers.openai.com/api/docs/guides/structured-outputs?api-mode=chat) の `json_schema` と `strict=true` を設定する。成功には返却モデル、終了理由、JSON の構造、ID や出典の整合が必要。上流の応答本文・認証情報・例外本文を利用者に返さない。

| 処理 | サーバーが確認すること |
|---|---|
| 質問分類、経験判定、チャット支援、技能提案 | Choice は指定された全選択肢、0〜1 の分布と合計、最大値の選択、独立した confidence を検査する。Noul は肯定の推定値で、根拠がなければ送信せず Unknown とする |
| Word、Excel、技能抽出 | 入力の版と原文、段落・セルの参照、対象範囲を検査する。内容を確定できない場合は要確認とする |
| 検索、事例紹介 | `search-rerank-v3` では候補 ID と根拠 ID の順序だけを返させる。各候補との対応を検査し、先頭の根拠の送信範囲から原文をそのまま引用する |
| 知識の下書き・要約 | 各項目の根拠の有無、報告・推測・不明の区別と引用可能な ID を検査する |
| 事業分析 | 公開済みで同意が有効な要約だけを使う。仮説には対象の根拠 ID が過不足なく必要。共通課題を確認できない場合は仮説を作成しない |

Choice と Noul はアプリ内の型名で、どちらも OpenAI の出力から変換する。確率はモデルが回答した推定値であり、校正精度は未測定。自動承認や人物の経験認定には使用しない。[技能の分布検証](skill-semantic-proposals.md)も参照。新規の外部評価にも OpenAI を使い、旧提供元の応答は過去の結果の読み取り・再採点用に残す。

`AiContext` はサーバー内部で組み立てる。候補 ID は SearchUnit を指す。検索やチャットで送信する根拠は、現在の正本と共有範囲を照合して取得する。会話では参加者、状態、支援設定も確認する。キャッシュの利用と結果の採用時にも、版と閲覧権限を再確認する。

## 2026-10-17：送信前の主体設定照合

共通AI実行器は設定付きAuthorityProviderを保持し、tenant fence取得後、入力組立・AiRun作成・使用量予約・HTTP送信・キャッシュ参照より前に正本と現在設定を照合する。既定/明示Azureではrole/scope/principal/OID/enabled不一致を `AUTHORITY_REVOKED` で拒否する。会話参加の照合にも同じProviderを使う。根拠なしの質問分類も対象で、入力の根拠検査や送信後検査だけに依存しない。[再現・回帰証跡](validation-results/20261017-ai-authority-before-send/results.md)。この変更で実主体の権限や同意を付与せず、実AI品質・実環境認可受入も完了扱いにしない。

## 自然文検索の設定事前検証

設定済みの環境で `dotnet run --project src/Dse.Worker -- --ai-search-preflight` を実行する。実際の分類定義と同じ計算で最低限の入出力枠を検査する。Live の許可、停止、会計方式、固定モデル、キーの有無、永続先の設定も確認する。キーの値や例外本文は出力しない。

準備済みなら終了コード 0、不備があれば 1 で固定コードと設定名を返す。例として `OPENAI_KEY_REQUIRED`、`OPENAI_MODEL_INVALID` がある。外部接続・台帳操作を行わないため、`ready=true` でも認証、利用可能枠や応答品質は未確認。検索 API で設定エラーの場合は 422 `AI_SEARCH_CONFIGURATION_INVALID` を返し、条件に該当しない場合と区別する。

## 台帳・費用・不確定課金

`catalog`の設定済み単一tenantパーティション内に以下の内部レコードを置く。通常業務読取APIには公開しない。

| kind | ID / 内容 |
|---|---|
| `aiUsageDay` | `ai-day-YYYY-MM-DD`。UTCの予約開始日、確定＋予約トークン・回数・推定円 |
| `aiUsageGate` | `system-ai-gate`。未完了予約ID、提供元の上限超過による停止フラグ |
| `aiReservation` | `ai-res-<UUID>`。runId、日、予約トークン/推定円、モデル版、単価版、為替版/値、pending/settled/uncertain |

送信試行ごとに最大入力＋最大出力トークンとその費用、1回、1実行枠を予約する。day・gate・reservationをETag条件付きの同一Transactional Batchで作成/更新し、競合時は最大20回のCAS再試行後に停止する。再起動・API/Worker並行・異なるモデルでも共通上限を使う。ローカル実送信では`Data__LocalPath`による永続台帳が必須。MemoryRecordStoreはfake HTTPテスト用。

上記は Ledger の日次構成。週次の回数・費用枠や留保額については [費用制御](development-cost-controls.md) を参照。入力の事前検査には送信 JSON の UTF-8 バイト数＋256を使う。実トークン数の測定値ではない。出力はリクエストの上限に加え、受信バイト数と応答の `usage.prompt_tokens` / `usage.completion_tokens` でも検査する。

提供元から usage を取得できた場合は出力検証の成否にかかわらず記録する。取得できない場合は最大枠を用いた推定と区別する。請求額の確定には提供元との照合が必要。送信後の通信結果が不明な場合は使用枠を保持し、自動再試行しない。復旧にはプロセスと提供元側の停止を示す証跡が必要で、会計モードの変更では解除できない。アクセス制御用のロックは [手動復旧](persistence.md) を参照。

## 追跡・キャッシュ・縮退

対象のcatalog/conversationsへAiRunを保存する。入力ハッシュ、入力正本の版、根拠ID、モデルID/版/リージョン/SKU、プロンプト/分類体系/データ版、トークン、試行・再試行回数、経過時間、成否、推定円、単価/為替版、推定usageフラグを保持する。生応答・入力本文・秘密を通常ログやAiRunに保存しない。現在は生応答Blob保存を有効化していない。将来調査で保存が必要な場合も、専用非公開Blobと保持/アクセス制御を別途用意してから明示的に有効化する。

HTTPヘッダーで取得できた形式検証済みの要求IDを`providerRequestIds`へ保存する。Cosmos RUは既存repositoryの相関ID付きログで計測し、AiRunの`requestUnits`には現在集約していない（既定0をRU実測値と解釈しない）。

成功結果だけを最大128件・5分のプロセス内キャッシュへ保存。入力/根拠版、モデル設定、プロンプト版、分類体系版、データ版、tenant/主体/sessionをキーへ含める。キャッシュ取得前も現在の正本・認可を再確認し、取得後も版を照合する。検証済みの結果を再利用した AiRun は `succeeded`、`attemptCount=0`、使用量0、`cachedFromRunId` を記録する。[保存済みの成功応答](ai-result-replay.md)を使った場合は `cacheKind=durable` を付ける。実際の送信回数を集計するときは再利用分を除く。

停止・予算枯渇・実行枠不足は `BudgetStopped`、呼出し後の失敗は `Failed` として区別する。分類が使えない場合も手動条件検索が可能。再順位付け失敗を成功や候補0件として扱わず、別の AI へ切り替えない。

## 承認後のライブスモーク

通常の自動テストは Mock または模擬 HTTP で実行する。以下は Azure 専用の接続テストで、ローカル起動には不要。

1. [Azure 接続検証](azure-validation.md#ai接続suite)に従い、ダミー主体と権限、固定モデル、キーの参照、`Data__Mode=Azure`、`Ai__Mode=Live`、停止解除と送信許可を確認する。Ledger では承認予算、料金・為替と予約枠も確認する。
2. `AiSmoke__Approved=true`、`AiSmoke__DummyOnly=true`、`AiSmoke__OperatorPersonId`、`AiSmoke__ApprovalReference` を設定する。`AiUsage__MaxAttempts=1`、入力上限8,000以下、出力上限1,000以下とし、`AiSmoke__MaxInputTokens` と `AiSmoke__MaxOutputTokens` を実行時の値に合わせる。
3. `AiSmoke__Suite=basic` は `AiSmoke__Count=2` で分類と構造化を行う。`connections` は `AiSmoke__Count=3` で、架空の根拠を使う再順位付けも行う。承認された件数に限り、`dotnet run --project src/Dse.Worker -- --ai-smoke` を一度実行する。
4. 監査と提供元の使用量を照合し、停止・送信許可の設定を戻す。過去の接続検証は今回の OpenAI 移行後の実測には含めない。

## 会計を使用しない通常運用

`AiUsage__AccountingMode=Disabled` は費用・累積回数の日次／週次台帳を参照・更新せず、予約・精算も行わない。既存の `aiUsageDay` / `aiUsageWeek` / `aiReservation` は削除せず保持し、週替わりの台帳初期化は不要。既定の `Ledger` は既存検証との互換用であり、通常運用へ古い60回／2,000円の検証設定を戻す用途には使用しない。

Disabledでは `MaxAttempts=1`、`MaxConcurrency=1` を必須とし、停止スイッチ・Live opt-in・モデル固定・入出力上限・timeoutを維持する。`aiExecution` はrun IDごとの二重送信防止用の状態で、金額・累積回数・日付別トークンを保存しない。共有 `system-ai-gate.active` は旧会計モードとの同時送信を防ぐ制御状態としてのみ使用し、`weeklyBudgetRequired` はDisabledの送信条件にしない。運用上の `aiRun` 監査（結果・request ID・当該処理の試行数）は残し、Disabledの推定費用はnullにする。

タイムアウトや通信結果不明のときは実行枠を保持し、自動再試行しない。通常の復旧ではプロセスの停止と提供元の処理終了を確認する。業務分析復旧は各runに記録したaccountingModeから会計予約／実行状態を区別し、古い予約や別runを変更しない。Unknown mode、複数試行・同時実行設定はfail closedとする。

Disabledの `--recover-ai-slot` には `Recovery__ProcessesStopped=true` に加え、`Recovery__ApiStopped` / `WorkerStopped` / `ProvidersStopped` の明示確認、`Recovery__ApprovalReference`、`StopEvidenceReference`、64桁SHA-256の `StopEvidenceSha256` が必要。API/Workerの停止だけでは、timeout後の提供元処理の終了確認に代えられない。復旧はこれらの証跡参照を実行状態に残す。確定したHTTP拒否では通常AIゲートと業務分析スロットを解放するが、同じ処理の自動再送は行わない。

共有ゲートを使用するLedger/Disabledの両モードで、送信後のキャンセル・timeout・結果不明の通信失敗はpendingを保持し、自動再試行しない。明確な拒否以外の5xxも結果不明として扱う。単独slot復旧の提供元終了・停止証跡は両モードで必須であり、モード切替だけでpendingを解放できない。

認証取得と推論送信はリクエスト単位のdispatch状態で区別する。送信前の認証失敗はスロットを解放し、送信後の結果不明は保持する。キャンセルと実送信の境界はCASで閉じ、非協調の認証取得がtimeout後に完了しても古い処理から推論を送信できない。

匿名候補検索では、端末が切断された時点で送信済みの1回だけを既存の提供元タイムアウトまで受信・精算する。後続の分割は送信せず、候補や依頼用識別子も返さない。提供元自体の通信が途切れた場合は従来どおり結果不明として扱う。

本修正以降、`AiService` から OpenAI へ送る各試行の [X-Client-Request-Id](https://developers.openai.com/api/reference/overview/) は、`openai-client-v1|{aiRun.id}|{1始まりの試行番号}` を UTF-8 で SHA-256 に変換した小文字の16進表記。応答ヘッダーが届かない場合も内部監査から再現できる。サポート照会用であり、送信や処理終了を証明する値ではない。氏名・相談内容・会話や案件の識別子は使用しない。

既存Ledgerの業務分析設定ハッシュはAccountingMode導入前と同じ形を維持し、保存済みrunの再取得で推論を再送しない。Disabledは別ハッシュとなる。確定拒否は同時キャンセル時も実行ゲートを解放する。業務分析側のdeadlineが先に満了した場合、drafterの終了を最大12秒だけ待って送信前中断／確定拒否を引き継ぐ。確定できない状態は復旧要求を維持する。

### ローカルデモで中断した匿名検索を放棄する場合

提供元の結果を確認できず、旧リクエストの課金が不明なまま別の検索を行うことを利用者が明示的に了承した場合だけ、[専用コマンド](../src/Dse.Infrastructure/LocalRecordStore.CancelledMatch.cs)で対象1件を放棄できる。この操作は旧リクエストの停止、精算、再送を行わない。新たな検索には別途料金がかかり得る。`--recover-ai-slot` の証跡要件は変わらない。

1. 対象のローカル API と Worker を停止し、自動再起動も止める。保存先を退避する。キューが空でアクセスのロックが解放され、唯一の保留が `matchInvitation` の `AI_CANCELLED` であることを確認する。送信試行は1回、再試行0回、使用量は推定、提供元のリクエスト識別子は空である必要がある。
2. 専用のシェルで `DOTNET_ENVIRONMENT=Development`、`Data__Mode=Demo`、`Data__LocalPath` に対象の絶対パス、`AiUsage__AccountingMode=Disabled`、`AiUsage__Stopped=true`、`AiUsage__LiveOptIn=false`、`Ingestion__RunWorker=false` を設定する。API キーは不要。
3. `Recovery__RunId` に対象の実行ID、`Recovery__SnapshotSha256` に停止後の `records.json` の SHA-256（小文字）、`Recovery__ApprovalReference` に承認記録の参照名を設定する。停止確認後に `Recovery__ProcessesStopped`、`Recovery__ApiStopped`、`Recovery__WorkerStopped` を、課金リスクの了承後に `Recovery__AcceptUnknownCharge` をそれぞれ `true` にする。
4. ビルド済みの `dotnet src/Dse.Worker/bin/Release/net10.0/Dse.Worker.dll --abandon-local-match` を一度実行する。ファイルロック内で一致を検査し、上書き不可の `before-abandon-<runId>.json` を作ってから実行枠とゲートだけを更新する。バックアップはローカルに保管する。
5. 失敗した `aiRun` が残り、対象の `aiExecution` が `state=uncertain`、`providerOutcome=unknown`、`resolution=localMatchAbandoned` となり、ゲートが空になったことを確認する。通常の環境で再起動し、必要な検索を別途画面で実行する。

タイムアウト、別機能の実行、ほかの保留や進行中の作業がある場合、Ledger、Azure は対象外。[拒否条件のテスト](../tests/Dse.Tests/LocalCancelledMatchTests.cs)と[実際の中断記録](validation-results/20261229-engineering-matching/results.md#照合中の切断と復旧の範囲)を参照。
