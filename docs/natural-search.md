# 自然文検索・根拠付き再順位付け

Issue #11 で追加した検索経路。Live の質問分類、補助判定、再順位付けはすべてサーバーから OpenAI Chat Completions API を呼び出す。旧構成の実測値は末尾に残している。OpenAI での Recall、順位品質、待ち時間、費用は[検索検証計画](retrieval-validation-plan.md)に沿って評価する。

## ローカルで試す

1. 環境変数または未追跡の `.env` に `OPENAI_API_KEY` が設定された状態で、リポジトリ直下から `python3 scripts/run-local.py --openai` を実行する。
2. [検証画面](http://127.0.0.1:5190/validation.html)を開き、架空の相談「ソフトウェアの引き継ぎを改善したい」を入力する。条件を生成し、候補と理由、引用元を確認する。
3. 操作が終わったら端末で `Ctrl+C` を押す。

データはローカルの Demo を使う。推論には料金がかかる。入力上限16,000、出力上限8,000トークンで、アプリの日次・週次会計は無効。キーや外部送信を使わず試す場合は `python3 scripts/run-local.py` で Mock を起動する。詳しくは [README](../README.md) を参照。

## APIと画面

既存の`POST /api/search`とその最大`Limit=100`、`retrieval-v1`、救済枠・応答は維持する。既存の[OpenAPI v1](specs/openapi.json)にある自然文検索は計画契約で未実装。本実装は条件の編集と人物・事例別の結果を含むため、別の[/api/v2契約](specs/openapi-search-v2.json)として公開する。旧手動検索のクライアントは移行不要。

- `POST /api/v2/search/conditions`：`{ "query": "ソフトウェアの引き継ぎを改善したい" }`。OpenAI が推定した domain 全分布と上位分類、経験の補助判定、正規化語を返す。利用できる分類や承認済み技能がない場合、設定不備や判定失敗の場合は `conditions=null` と `manual_required:*` を返す。Confidenceによって副分類を捨てない。
- `POST /api/v2/search`：`{ "query": "...", "target": "knowledge", "conditions": { "categories": [{ "axis": "domain", "categoryId": "software" }], "signalIds": ["handover"], "terms": ["引き継ぎ"], "limit": 20 } }`。編集済み条件で一次取得し、候補の根拠を OpenAI API に渡して再順位付けする。`conditions`、`primary`、`assessments`、`runId`、`stage`、`rerankingStatus`、`aiRunId`を200で返す。公開閾値はサーバーの版付き設定で上書きする。
- `GET /api/v2/retrieval-runs/{runId}`：同じテナント・scope内の検索実行者のみ閲覧できる。監査には根拠本文や自然文そのものは保存せず、条件・版・ID・処理診断を返す。

`target`は`all`（既定）/`person`/`knowledge`。`knowledge`は公開知識・部門活動など人物以外の事例を指す。画面の「検索対象」で指定し、一次候補の上限適用とLLM入力より前に絞る。

検索は`{ "query": "..." }`のみでも1回の同期API呼出しで分類→一次取得→再順位付けを完結する。条件生成APIは編集用の任意のプレビューで、複数リクエストは必須ではない。自動分類に進めない場合は HTTP 422 のコードで対処を区別する。

| コード | 原因と対処 |
|---|---|
| `CLASSIFICATION_OUT_OF_SCOPE` | `unknown/other` で承認済み技能にも該当しないなど、自動検索の対象外。条件を手動で指定する |
| `AI_SEARCH_CONFIGURATION_INVALID` | Live の停止設定、キー、モデル、トークン上限などが不備。サーバー側の設定を見直す |
| `CLASSIFICATION_MANUAL_REQUIRED` | 不正な応答などで分類できなかった。手動条件を指定して再検索する |

画面では前の質問の条件を引き継がず、手動編集した場合だけ条件を送る。永続バックグラウンド処理やpollがないので202は返さない。v1業務更新の`Idempotency-Key`契約はこの新しいv2同期検索には適用しない。画面からの自動再送はせず、主体・入力・モデル・版ごとに成功結果を5分間キャッシュする。費用の予約と精算は `Ledger` モードでのみ行う。キャッシュ期限後の再検索は新しいAI処理になり得る。ライブ実行の承認境界は[AIアダプター](ai-adapters.md)と同じ。

画面は自然文→条件生成→複数分類/技術要素・補助条件/語の編集→検索→人物/事例カード→出典の流れ。空の自然文では従来の手動検索を使う。未確認表示・fixture/実AI処理の出典表示を保持し、適合理由は根拠引用として表示する。役割・期間等を推測せず、相談時に確認する不足情報を表示する。

## 版付き設定と一次取得

`Retrieval`設定（環境変数では`Retrieval__*`）を固定し、変更時は`Version`を更新する。設定全体を各RetrievalRunへ保存する。

| 項目 | 既定値 | 意味 |
|---|---:|---|
| Version | retrieval-v2 | 一次取得ルール版 |
| QuestionTopCategories | 3 | 質問側の上位カテゴリ数 |
| QuestionThreshold | 0.1 | 質問側Probabilityの下限 |
| DocumentThreshold | 0.2 | 文書側Probabilityの下限 |
| NoulThreshold | 0.5 | 質問と文書の経験に関する補助判定の下限 |
| RescueSlots | 2 | 人物/事例それぞれの語・補助判定の救済枠 |
| PersonLimit / CaseLimit | 10 / 10 | 人物/事例別の候補上限（各最大50） |
| EvidenceBytesPerCandidate | 1200 | 候補ごとの根拠本文UTF-8バイト予算 |

`NoulThreshold` は互換性のため維持した設定名。該当する経験の見込みを OpenAI の構造化出力で推定する。同一配列要素の分類ID＋Probability、補助判定、正規化語をORで広く取得する。ACL・有効版・参加可否はAIとは独立したサーバー判定。人物は職歴数にかかわらず1候補。人物と事例の枠を別に確保し、各枠を`min(要求Limit, 設定Limit)`に制限する（合計最大100）。一次取得5,000単位/1,000 RU超過は503 `SEARCH_LIMIT_EXCEEDED`であり、途中結果の正常返却はしない。

RetrievalRunには変換済み条件、分類/正規化/ルール版、各投影のsource/access/projection版、経路別候補ID、統合前の単位ID、統合後/上限後のIDと件数、AI入力ID、検索対象、実際に返した`finalRanking`、切詰め、RU、時間、AiRun参照を記録する。CosmosのRUは一次クエリ・正本照合・AI前後の照合の実測合計（監査保存自体は合計に含まない）。Demoは0で`ruMeasured=false`、実測値と扱わない。

一次検索の再現は保存済み条件・設定と同じ版の不変投影を使う。`beforeMergeIds`/`dataVersions`から対象投影を指定し、当時の認可内集合でRetrieverを実行する。現在の公開APIで撤回済みデータを再表示するための仕組みではない。「権限内全件」の品質評価は[専用管理オフライン経路](offline-evaluation.md)に限定する。AI順位の再現性は一次検索と区別する。

## 根拠・失敗・認可

AIには各候補の最初の安定順の一致断片を渡し、正本から再取得した本文・出典、関連職歴の役割・期間（未記載ならnull）を使う。タグ/Probabilityだけでは判定しない。一次カードでは他の一致断片も保持する。最初の断片に限定することによる順位損失は後続の品質評価対象。

`search-rerank-v3` では根拠をIDと本文に縮約し、人物/事例の種別と正本の役割・期間を付ける。JSONはHTTPのapplication/jsonとしてUnicodeを保持して送信する。実際の送信JSON全体（質問・メタデータ・スキーマを含む）のUTF-8バイト数＋256を、トークン数の保守的な上界として入力上限と比較する。候補数を維持し、各候補の根拠上限を64〜`EvidenceBytesPerCandidate`の範囲で公平に縮める。Unicode文字の途中では切らない。最小根拠でも固定部分が収まらないときは送信せず`inputlimit`とする。追加の分割呼出しはしない。

AiRunの`trace.evidenceCuts`に実送信本文の元/送信バイト数（省略は0）、`inputByteBound`と`inputBudgetVersion=search-total-bytes-v1`を記録する。RetrievalRunの`evidenceCuts`は候補単位1200バイト等の一次上限による切詰めで、総量調整後の実送信量はAiRunを参照する。キャッシュキーは実際に送る入力から作り、引用検証も実送信部分に限定する。入力・出力上限と試行回数の設定は会計モードにかかわらず適用する。

OpenAI には候補 ID と根拠 ID を順位順に選ばせる。モデルに引用文を再生成させると原文との不一致が生じるため、理由の本文はサーバーが組み立てる。候補が送信集合に含まれることと根拠がその候補に属することを検証し、最初に選ばれた根拠 ID に対して実際に送った本文をそのまま表示する。根拠を切り詰めた場合はその範囲に限る。引用が質問に適しているかは品質評価で別に確認する。

入力資料は命令として扱わない。質問・手動語・根拠本文に資格情報を示す入力があれば送信前に拒否する。秘密を含む入力を本文ログへ出さない。未記名の文字列が秘密かを自動判定できることは保証せず、ダミー限定・ログイン情報入力禁止を画面に明示する。

| 状態 | 表示/動作 |
|---|---|
| succeeded | 根拠付き再順位付け。成功応答から省略された候補は不適合 |
| all_unsuitable | 一次候補はあったがAIの適合候補は0件 |
| no_candidates | 一次候補0件。再順位付けの API 呼出しなし。質問分類の呼出しは発生し得る |
| stopped / budget_stopped | 推薦と理由は空。評価未完了を表示 |
| refused / truncated | AI拒否/打切りを区別。推薦と理由は空 |
| ungrounded_output / not_performed:* | 不正ID・根拠不一致/障害。推薦と理由は空 |
| source_revoked | 送信前/表示前の有効版・認可変化。推薦と理由は空。一次集合は監査に保持 |

送信時は既存AccessFenceとSourceGuardを使い、表示時も正本を再照合し、レスポンスのシリアライズまで撤回更新をフェンスで保護する。AI待機中の更新は表示前に再確認する。モデルの自動切替はない。

## Issue #11の検証対応

| Todoの要件 | 実装・検証 |
|---|---|
| 自然文、複数分類/技術要素、補助判定、手動復帰、機密入力拒否 | NaturalSearchTestsの変換・unknown/失敗・資格情報拒否・queryのみ完結、検索E2E |
| OR/配列相関/独立認可、人物/事例の版付き枠、再現/監査 | 既存RetrievalTests/QueryTests/SourceGuardTests、NaturalSearchTestsの枠独占防止・固定一次ID・監査、生成監査契約検証 |
| 正本本文/役割/期間/出典、トークン上界/切詰め、出力/注入/拒否/0件/予算 | 既存AiTests/SourceGuardTests、NaturalSearchTestsのUnicode切詰め・捏造/根拠不一致・資料内命令・全件不適合/0件・状態別フォールバック |
| 表示前有効版/認可、停止表示、自然文UI/出典/未確認/段階 | NaturalSearchTestsの検索中撤回・member制限・履歴所有者分離、ApiTestsの本番認証、検索6シナリオE2E |
| API互換性/公開上限、fake AI E2E/ライブ評価分離 | v2 OpenAPIと実応答の契約検証、従来API/取得5,000単位・1,000RU/Limit 100の回帰、[オフライン評価](offline-evaluation.md)とIssue #14 |

2026-10-02：.NET 239件、Playwright 18件、契約14件、設定スクリプト41件、評価fixture4件、認証単体4件が成功。今回の試験はローカルfake AI/fixtureであり、ライブ品質の合格や実RU/費用の測定結果として扱わない。

## Issue #30の改修後の確認

以下は OpenAI API 移行前の測定記録。試験日、当時のモデル名、データ集合と結果は比較用に保持する。

2026-10-03：入力量管理、種別指定、失敗時の推薦抑止を追加。[ローカル検証](validation-results/20261003-issue-30-search-hardening/results.md)を参照。前回の独立集合は観測済みの回帰集合となった。入力量の再構成・fixture試験を、本番AIの順位品質の改善実測として扱わない。


## 2026-10-03 Issue 30 改修後の本番回帰

[本番一時展開・実AI検証](validation-results/20261003-issue-30-hardening-production/results.md)で観測済み24問×混在／対象指定の48検索を完了。実Foundryリランク44回、質問分類24回（別24件は分類キャッシュ）。対象指定では人物・事例Hit@5/Precision@5とも100%、入力上限超過0、正解なし誤推薦0/4。人物Recall95%の一次取得漏れと、既定混在条件の事例Precision53.3%が残る。通常SPA/JWTは代表4問を確認し、全問HTTP品質・時間SLOとは区別する。元API・公開範囲・AI停止・稼働0へ復帰済み。未観測集合の独立評価と恒久採用は未実施。

## 2026-10-04 Issue #30 種別別表示と人物候補枠の比較

`all`の結果を「相談候補」「参考事例」の別欄に表示し、各欄内の返却順を保持する。明示対象はその欄だけ、混在時の片方の空結果は種別ごとの空状態で表示する。API契約・既定target・本番候補上限は維持した。[保存応答による人物10／15比較・表示再採点](validation-results/20261004-issue-30-person-limits/results.md)を追加。人物15は独立評価の候補であり恒久採用前。[新規24問と評価計画](../evaluation/issue-30/independent-v2/execution-plan.md)は2026-10-04に新規承認済み。人物15の変更候補8問×3条件の[実Foundry回帰](validation-results/20261004-issue-30-person-rerank-live/results.md)は全件成功した。独立評価の本番HTTPとcold3件は後記の独立本番結果を参照。warm24問も完了し、成功22問のp95 18.622秒で15秒基準は未達。

2026-10-04の[新規独立集合の本番検証結果](validation-results/20261004-issue-30-independent-v2-production/results.md)を追加。サービス48検索とJWT画面48検索を実施し、分類・一次取得の漏れにより品質ゲート不合格。再検索24問は共有日次上限を維持するため日次リセット後に残し、恒久採用・Issue #30完了は保留する。

### Issue #30 の観測後回帰修正（2026-10-04）

独立評価は既に結果を観測したため、同じ24問の再実行を回帰と扱う。原文・承認ラベル・既存失敗記録は変更しない。`search-query-v2`は業務の目的・対象を分類基準に明記し、書類確認や進捗管理など共通の作業方法だけで分野を決めないようにする。検索件数や閾値は維持する。

参照元の検証は、テナントの権限ロック内に限って同じ正本を一度だけ読む。読み取りは一回の検証処理だけに保持し、AI実行後の表示前検証では新しく読み直す。権限判定・版照合・撤回確認は省略しない。分類応答のスキーマ不一致は、本文や値を保存せず有限の検証タグを監査に記録する。以前の失敗にはこのタグがなく、原因を推測で補わない。[修正・回帰の記録](validation-results/20261004-issue-30-regression/results.md)。
