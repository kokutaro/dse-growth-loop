# DSE Growth Loop

社内の課題を、経験のある人と過去の知見につなぎ、解決の過程を次の課題解決と事業仮説へ還元する仕組み。

**[AI とデータの流れ](docs/diagrams/ai-guide.html)** では、画面ごとの入力、OpenAI に送る情報、保存先、検索・閲覧の条件を追える。[PDF 版](docs/diagrams/ai-guide.pdf) と [登録済み Excel の実例](docs/diagrams/ai-guide.example.1440.light.png) もアプリを起動せずに読める。

**[匿名の協力者検索の仕組みと実測](docs/diagrams/anonymous-matching.html)** では、ラダーと Blazor の相談者画面を見比べ、根拠の組み合わせ、役割、期間を変えて順位を試せる。[PDF 版](docs/diagrams/anonymous-matching.pdf) と [修正後の OpenAI への実送信14回の記録](docs/validation-results/20261228-anonymous-matching/multi-evidence.md) も参照。

## ローカルですぐに試す

.NET SDK 10.0.400、Node.js 24.13.0 以降、Python 3 を用意する。**OpenAI API を使う場合は有料**。リポジトリ直下の Git 管理外の `.env` に `OPENAI_API_KEY` を設定する。環境変数に設定済みならそちらが優先される。

```sh
python3 scripts/run-local.py --openai
```

[検索画面](http://127.0.0.1:5190/validation.html)で「営業案件の引き継ぎを改善したい。経験者と参考事例を探しています。」と入力し、**相談候補を探す** を押す。候補と引用元を確認できる。[社員ワークスペース](http://127.0.0.1:5190/) も同じサーバーで開ける。

- `--openai` を付けると、質問や権限を確認した根拠などを OpenAI API の `gpt-6-luna` に送る。ダミーデータだけを使う。累積費用は OpenAI 側で管理する。アプリ側の累積予算台帳はこの起動方法では無効。
- 無料の動作確認は `python3 scripts/run-local.py`。キーは不要で外部 AI を呼び出さない。起動時に必要に応じて npm 依存関係を導入し、UI と API をビルドする。Azure 接続や Docker は不要。
- 終了は `Ctrl+C`。ポートを変更するには `--port 5191` を追加する。ダミーデータの保存先は `.artifacts/local-openai` と `.artifacts/local-mock` に分かれる。

### Tailscale 経由で iPhone から試す

Mac と iPhone で同じ利用者の Tailscale に接続し、リポジトリ直下で次を実行する。

```sh
python3 scripts/run-local.py --openai --tailscale --port 49172
```

Mac を起動したまま、[Tailscale Serve](https://tailscale.com/docs/features/tailscale-serve) が表示する `https://…ts.net/` を iPhone の Safari で開く。`49172` は Mac 内部のポートで、Safari では指定しない。端末の所有者と同じ Tailscale ログインでアクセスする。デモの役割は画面下で切り替えられる。

- 通常は HTTPS の 443 番を使う。使用中の場合は既存の設定を残して起動を中止する。終了は `Ctrl+C`。ほかのポートの資料はそのまま利用できる。
- 保存先は `.artifacts/tailnet-openai`。無料で試す場合は `--openai` を外すと `.artifacts/tailnet-mock` を使う。通常のローカル環境からの自動コピーや同期は行わない。初回はこの環境でダミーのスキルと相談を登録する。
- [機械設計の M01・M02 と電子技術の E01・E02](docs/validation-results/20261229-engineering-matching/results.md) を使う場合は、起動時に `--engineers` を加える。マイページ上部の「ローカル検証の役割」で4人を切り替えられる。新しい保存先では、各人を選んで対応する Excel を「職歴・スキル」として1冊ずつ登録する。起動時に用意するのは架空の協力者の登録枠だけで、既存の経歴を上書きせず、AI 解析も自動実行しない。再起動後も同じ保存先とオプションで確認できる。
- 相談者が活動ルームの URL の末尾に `/candidates` を付けて開くと、候補検索のボタンまで移動する。リンクを開くだけでは AI 検索も参加依頼も実行しない。

### 機械設計2人と電子技術2人だけで試す

[実測した4問の順位と匿名画面](docs/validation-results/20261229-engineering-matching/results.md)と[スキルシート・結果の閲覧ページ](outputs/01a2b5e1-3629-7441-ab42-4dfb1c76f47b/index.html#matching/vibration)は、再検索せずに確認できる。

Mac の再起動後などに**閲覧ページだけ**を起動するには、次を実行する。iPhone からは同じ Tailscale アカウントで `https://…ts.net:9443/#matching/vibration` を開く。閲覧用 HTML、Excel 4冊、ZIP の6ファイルを配信する。API キーは不要。起動中のページはそのまま使える。

```sh
python3 scripts/preview-engineering.py
```

実際のアプリから**新たに照合**する場合は、別のターミナルで次を実行する。OpenAI API の呼び出しには料金がかかる。

```sh
python3 scripts/run-local.py --openai --engineers-only --tailscale --port 49174
```

同じ Tailscale アカウントの iPhone で `https://…ts.net:9444/` を開く。通常版とは別の `.artifacts/tailnet-engineers-openai` を使い、相談者と4人だけを用意する。標準のデモ案件は入らない。通常版と同時に動かす場合は Mac 側のポートも分ける。既に起動中なら重ねて起動する必要はない。

新しい保存先には通常版のデータを自動転送しない。マイページで4人を切り替えて、[ダミーのExcel一式](outputs/01a2b5e1-3629-7441-ab42-4dfb1c76f47b/engineering-skills.zip)を展開し、対応するファイルを各人に登録する。登録済みの場合は再取込不要。`--tailscale` を外すと `http://127.0.0.1:49174/` で `.artifacts/local-engineers-openai` を使う。`--openai` を外すと末尾が `-mock` の別の保存先で無料の動作確認ができる。`--engineers` と `--engineers-only` は同時に指定できない。

### 活動ルームで協力者を探す

[通常版35案件と4人限定28案件の検証結果](outputs/01a2b5e1-3629-7441-ab42-4dfb1c76f47b/index.html#matching/enclosure)では、全8問の順位、点数の内訳、Excel の該当案件と実際の匿名画面を確認できる。ダウンロードした HTML はブラウザで開ける。閲覧だけで API 料金は発生しない。「アプリでこの相談を開く」は、同じ題名の活動ルームがある検証環境で利用する。[検証手順と測定結果](docs/validation-results/20261229-engineering-matching/results.md)も参照。

協力者のスキルを登録した後、[社員ワークスペース](http://127.0.0.1:5190/) で相談者に切り替えて新しい相談を作る。活動ルームで「匿名で協力を依頼する」を開く。すでに依頼した人や参加済みの人は候補に出ない。

- 「AIで匿名の候補を確認」を押すと、相談文と照合可能な案件の作業・技術・習得スキルの抜粋を OpenAI に送る。技術と担当作業の対応、習得スキルや別案件での裏付け、役割、重複を除いた案件期間をもとに、匿名で最大10人を表示する。技術欄のみの一致では実務での使用は未確認と表示する。
- 「登録語で検索」は外部送信なし。Mock では同じ検索を「匿名の候補を確認」から使う。どちらも、相手を選んで参加依頼を送るまで通知されない。

### Excel の職歴・スキルを試す

1. [マイページ](http://127.0.0.1:5190/#profile)の「文書を取り込む」で登録先を確認し、文書名を入力する。「職歴・スキル」を選び、[3シートの架空職歴表](web/tests/fixtures/internal-resume.xlsx)または[35シート・140件の分割試験用 Excel](web/tests/fixtures/workbook-35-sheets.xlsx)をアップロードする。
2. 通常の Excel は、根拠が100件を超えるか、区切りを含む本文が8,000文字を超えると自動分割する。1回の入力は最大100件で、分割数も案件数も20件を超えて処理できる。Live では分割数や案件数に応じて複数回の API 利用料が発生する。
3. 「構造化済みの根拠」で進捗を確認する。総件数に達した後も分類・技能抽出が続く。ローカルでは全件の検証後に結果をまとめて公開する。「検索投影済み」と照合完了を確認して「登録されたスキルを見る」を押す。
4. 取込時と同じ役割でマイページを開くと、保存済みの候補を自動で読み込む。「要素技術」には資料に列挙された言語やツール、「実務経験」には担当した業務の候補を表示する。実務経験は短い名称で表示し、名前を選ぶと記載ごとの原文と期間を確認できる。検索欄では種類をまたいで原文の表現と AI の名称案を検索できる。記入例の行や案件外の説明文はスキル一覧に含めない。閲覧や絞り込みに追加の OpenAI API 呼び出しは発生しない。

[35シートの実 API 検証](docs/validation-results/20261227-openai-local/workbook-large.md)では、構造化・分類・技能抽出を各35回実行した。結果の閲覧だけなら再送は不要。

**以前の上限で送信前に保留された資料**は、登録時と同じ起動モードで「資料一覧を更新」から開き、「構造化・分類を再実行」を押す。再アップロードは不要。旧版ですでに送信した記録があると、重複送信を防ぐために確認待ちになる場合がある。

[分割の条件・上限と再実行の手順](docs/full-workbook-ingestion.md)と[検証用の Word・Excel と各 AI 機能の実行結果](docs/validation-results/20261227-openai-local/results.md)を参照。

## 設計資料

- [手動ダミー部署正本と同意失効](docs/organization-authority.md)：発生時の主部署、通常異動、退職・認可変更・復元後の再確認。

- [許可済み課題の手動分析](docs/business-analysis.md)：公開申告情報・双方同意・集計・候補ごとの人の判断、Demo/Mockと実環境の境界。
- [残Issueの受入条件](docs/remaining-issues-acceptance-20261011.md)：最新Issueの棚卸し、実測・採用・運用の未完了条件。
- [匿名専用API](docs/anonymous-workspace-contract.md)、[独立した表示名開示](docs/identity-disclosure.md)、[部分操作計測](docs/operation-measurements.md)。
- [社員ワークスペース UI](docs/anonymous-workspace-ui.md)：5メニュー・マイページ、匿名専用API接続、起動方法と実環境で残る検証。
- [アーキテクチャ文書](docs/architecture.md)：コンセプト、仕組み、構成、データ、処理、検証計画。
- [正本永続化・認可・復旧手順](docs/persistence.md)：Issue #5のAPI、RBAC、失効フェンス、検証境界。
- [AIアダプター・使用量台帳](docs/ai-adapters.md)：Issue #8の型付きポート、固定モデル、予算予約、承認後のライブ確認手順。
- [実装契約 v1](docs/specs/README.md)：正本・状態遷移・API・権限・分類体系、JSON Schema/OpenAPIと検証例。後続Issue共通の入口。
- [技術選定の調査記録](docs/technology-research-2026-09-21.md)：2026年9月21日に確認した一次情報と選定理由。
- [検索検証計画](docs/retrieval-validation-plan.md)：Probability・補助Noulによる一次検索とLLM再順位付けを段階別に検証。
- [チャット事例自動支援](docs/chat-assistance.md)：ON/OFF、出典・評価、既定値、Queue復旧、fake/live検証境界。
- [構成図](docs/diagrams/architecture.html)：ブラウザで開ける単独HTML。図中の文章は日本語。ビューアの固定操作UIとHTMLの言語指定は英語。
- [構成図の編集元](docs/diagrams/architecture.json)。

設計版0.2に沿って初期実装を開始。React UI、.NET 10 API/Worker、Aspire AppHost、Bicepを追加した。現在動くのは手動条件による一次検索と根拠表示、および認可付きの本人訂正・正本照合API。docx/xlsxのアップロード・機械抽出・出典プレビューと永続ジョブ回復にも対応。[取込手順](docs/document-ingestion.md)を参照。原本からの構造化・全分布分類・検索投影、本人訂正・再取込差分・公開撤回にも対応。[プロフィール手順](docs/profile-pipeline.md)を参照。課題・参加承諾・永続チャット・再接続にも対応。[会話手順](docs/conversations.md)を参照。チャットの事例自動投稿にも対応し、別承認でダミーライブ検証を実施。[結果](docs/validation-results/20261003-issue-13-live/results.md)を参照。[実装状況](docs/implementation-status.md)に実装済み・未実装・未検証を区別する。

社内職務経歴表はGoogle SheetsからXLSXへ書き出し、既存の本人アップロードで取り込む。[Excel全テキスト取込の手順と確認範囲](docs/full-workbook-ingestion.md)を参照。直接URL取込や未確認AIラベルの正解承認は行わない。

## Aspire での開発起動（Mock）

.NET SDK 10.0.400、Node.js 24.13.0以降、Python 3を使用する。ダミーデータでの起動にAzure接続やAPIキーは不要。

```sh
dotnet restore --locked-mode
npm --prefix web ci
dotnet run --project src/Dse.AppHost
```

UIは `http://localhost:5173`。新しい課題・協力ワークスペースを表示し、以前の検証画面は `/validation.html` に保持する。ワークスペースは匿名専用APIの能力・版・旧API隔離を確認して開く。Azureモード向けのDTOと認可コードも実装したが、実Entra・実Cosmosでの受入は未実施。自由入力の完全匿名化は保証しない。AppHostはAPIとViteを開発用Demoモードで起動する。DockerやCosmosエミュレーターは不要。

個別起動や接続先設定には `.env` を使える。既存の環境変数が優先される。

```sh
test -f .env || cp .env.example .env
python3 scripts/run-env.py -- dotnet run --project src/Dse.Api --no-launch-profile
# 別ターミナル
npm --prefix web run dev
```

## Azure配置

RGは **`dse-growth-loop-rg`** 固定。[Azure展開手順](docs/deployment.md)を参照。APIはHTTP起動の最小0／最大1、WorkerはQueue消費を明示opt-inし、手動seed／フェンス回復／通知回復を提供する。ビルドはローカル既定で、有料操作には承認予算と明示フラグが必要。[費用ガードとAI上限契約](docs/development-cost-controls.md)を参照。OpenAI への移行後は Azure に未展開。Live 構成では Key Vault の固定版からサーバーへキーを渡す。

[Azure接続検証](docs/azure-validation.md)では、読み取り専用の事前点検とレプリカ記録、許可ユーザー1名の配置ガード、件数承認付きのOpenAI 分類・構造化・再順位付けの接続テスト、復旧・image復帰・停止の手順を提供する。移行前にAzureの主要接続、3推論試行、API/Workerの0→1→0、通知再送、検証後停止を実測した。[実環境結果](docs/validation-results/20261001-issue-9-live/results.md)を参照。認証拒否ケース・MIの残りの範囲・プローブ原因確定・請求照合が残るためIssue全体は未完了。

## 検証

```sh
dotnet build --no-restore
dotnet test tests/Dse.Tests --collect:"XPlat Code Coverage"
npm --prefix web run build
cd web
npx playwright install chromium
for suite in conversations documents search; do
  npm run test:e2e -- "tests/$suite.spec.ts" --workers=1 || exit 1
done
cd ..
python3 scripts/deploy.py validate
python3 -m unittest discover -s tests/scripts
python3 -m venv /tmp/dse-contracts-venv
/tmp/dse-contracts-venv/bin/pip install -r tests/contracts/requirements.txt
/tmp/dse-contracts-venv/bin/python -m unittest discover -s tests/contracts
git diff --check
```

E2EはCIと同じくテスト群ごとにAPIを再起動し、ダミー主体のレート枠とデータを分離する。一括実行では共有の読み取り上限に達して429になる場合がある。本番のレート制限は緩和しない。

Bicep検証にはAzure CLIとBicep CLIが必要。E2E時は5173/5180ポートを空ける。CIも同じビルド・テストを実行し、Azure展開は行わない。

## 今回の前提

数名へのコンセプト説明・デモを目的とする。入力はすべてダミーデータ。Live での AI 処理は OpenAI API に統一した。実データを使う限定パイロットとは区別する。

## 採用する検証構成

Azure 構成では原本を Blob に保管し、機械抽出した文章を OpenAI で構造化・分類する。Choice は全選択肢の推定値、Noul は経験有無などの推定値を返す。Cosmos DB for NoSQL Serverless の属性索引で候補を取得し、OpenAI が候補と根拠の ID を選んで順序を付ける。引用文はサーバーが原文から取り出す。モデルや出力検証は [AI アダプター](docs/ai-adapters.md) を参照。

AI Search、PostgreSQL、埋め込み・ベクトル検索は初期構成から外す。`confidence`は分類分布全体の補助情報であり、各分類の`probability`とは区別する。非同期通知はAzure Queue Storageを用いる提案とし、DBの常時巡回を避ける。

本資料に記載したモデル・価格条件・APIの提供状況は調査時点の情報。実装開始時に利用リージョン、契約、クォータ、バージョンを再確認する。

## オフライン検索評価

[ダミー正解集合と評価器](docs/offline-evaluation.md)で、有料呼出しなしの検索回帰と指標計算を実行できます。正解の人手確認・既存試験の受領・実AI品質の測定は未実施です。

## Issue #11の実装経路

自然文の条件生成・編集、人物/事例別の一次取得、根拠引用による再順位付けと失敗時の表示を`/api/v2`で追加した。既存の手動`/api/search`を維持し、v1の自然文検索は計画契約として区別する。同期APIなので202/pollは使わない。版付き設定・候補上限・根拠予算・検索履歴と再現の範囲は[自然文検索手順](docs/natural-search.md)を参照。fixture試験はライブRecall/順位品質の合否ではなく、ライブ評価はIssue #14で行う。

Issue #30では混在結果を人物・事例別に表示するローカル改修と、人物上限10／15の保存応答比較を追加した。[結果と残課題](docs/validation-results/20261004-issue-30-person-limits/results.md)、[承認済み新規独立集合・実行計画](evaluation/issue-30/independent-v2/execution-plan.md)を参照。本番設定の恒久変更は行っていない。

解決評価・根拠付き要約レビュー・公開知識の検索と撤回は[知識公開手順](docs/knowledge-publication.md)を参照してください。ローカルダミーでは架空人物01が参加publisherです。実運用の公開責任者・尺度・分析方針は暫定のままです。

## 移行前の検索評価記録

以下の数値と予算は旧構成の記録であり、現行モデルの品質・費用は別途評価する。検索比較の実行・承認条件は[Issue #14の比較手順](docs/retrieval-experiments.md)を参照。[実JEV分類と語一致の比較結果](docs/validation-results/20261003-issue-14-jev/results.md)と、ラベル承認後の[追加20問による再評価](docs/validation-results/20261003-issue-14-jev-v2/results.md)を追加した。[Luna6の実再順位付け](docs/validation-results/20261003-issue-14-luna6/results.md)では最終HitRate@5が19/20、正解なしの誤推薦0/4。[評価グラフ](docs/validation-results/20261003-issue-14-luna6/figures.md)で品質・順位安定性・費用を確認できる。合成fixture・実AI応答の測定・未測定の検索全体SLOを区別する。

実Cosmosの投影RU・少量利用の費用推計は[検証結果](docs/validation-results/20261003-issue-14-cosmos/results.md)を参照。追加AI呼出しなしで既存候補との一致を確認した。

2026-10-04の[新規独立集合の本番検証結果](docs/validation-results/20261004-issue-30-independent-v2-production/results.md)を追加。サービス48検索とJWT画面48検索を実施し、分類・一次取得の漏れにより品質ゲート不合格。再検索24問は共有日次上限を維持するため日次リセット後に残し、恒久採用・Issue #30完了は保留する。

検証費用は追加承認によりAI・検証用インフラの合計2,000円/週、固定162円/USDへ変更。[週次予算の制御・過去利用の移行](docs/validation-results/20261004-issue-30-independent-v2-production/weekly-budget.md)を記録した。

2026-10-04の[観測後修正・実AI回帰](docs/validation-results/20261004-issue-30-regression/results.md)で、入札の正解取得漏れを解消し、全対象24問の人物・事例Recall100%／スキーマ不一致0を確認した。独立確認への転用はしない。HTTPの15秒基準と新しい独立集合の確認が残る。この時点では新規v3ラベルと累計稼働延長案は承認待ちだった。後続の新規承認と実測を以下に記録する。

2026-10-04の新規承認後、[独立v3の実サービス48検索](docs/validation-results/20261004-issue-30-independent-v3-production/results.md)を完了。全対象・対象指定とも人物／事例の一次Recall、種別欄HitRate／Precision／Recallは100%、誤推薦0/4、根拠整合120/120。v3結果を見た調整なし。Mac再ロックにより認証付きHTTP・画面・coldは未実施で、APIを再展開せず元設定・実レプリカ0・Job0を確認した。Issue #30と恒久採用は保留。
