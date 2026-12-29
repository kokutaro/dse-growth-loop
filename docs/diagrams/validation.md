# 構成図の検証記録

## 2026-12-28 匿名の協力者検索の方式と実測

[編集元](../../scripts/ai-guide/anonymous-matching.html) に相談者の実画面を埋め込み、[操作できる資料](anonymous-matching.html) と [印刷用4ページ](anonymous-matching.pdf) を出力した。登録済みダミー Excel 第12版の作業・技術・習得スキルと照合し、[実 API での確認結果](../validation-results/20261228-anonymous-matching/multi-evidence.md) と配点の試算を区別した。修正後の新規送信は14回。修正途中の2回と再利用2回は別集計。資料を表示・再生成する際の API 呼び出しは0回。

- [Playwright検証](../../scripts/ai-guide/verify-matching.cjs) を `node scripts/ai-guide/verify-matching.cjs --write` で実行した。320〜1920px の14幅、ライトとダークの2種類、相談2件の計56通りで表示範囲とボタンの高さを確認した。[検証記録](anonymous-matching.check.json) に使用したブラウザ、画面幅、生成物のハッシュを記載した。
- [ラダーの例](anonymous-matching.ladder.1440.light.png) と [Blazorの例](anonymous-matching.blazor.1440.dark.png) のPC表示、スマートフォン幅の [ラダー](anonymous-matching.ladder.390.light.png) と [Blazor](anonymous-matching.blazor.390.dark.png)、[試算の明](anonymous-matching.ranking.390.light.png)・[暗](anonymous-matching.ranking.390.dark.png) を保存した。裏付けの種類による82点・74点・66点への変化、技術欄のみの24点、配点の境界、対象外、リセット、各節への移動も確認した。PDFは macOS の PDFKit で4ページの本文と、相談の題名や配点を含む12語を確認した。
- [資料専用の配信スクリプト](../../scripts/ai-guide/serve-matching.py) は `127.0.0.1:49171` のみで待ち受ける。[Tailscale Serve](https://tailscale.com/docs/reference/tailscale-cli/serve) の内向きHTTPSを通し、Chromium の iPhone 13 相当のタッチ操作で、明暗双方の相談切り替え、順位の再計算、PDFの取得、配信内容のバイト一致を確認した。Mac の WKWebView でも同じ HTTPS のページを開いた。幅390px の明暗、375px の明、430px と320px の暗で、横にはみ出さず、相談切替・実画面の読み込み・100点への再計算・リセット・結果8行の表示に成功。iPhone 実機の Safari は未確認。アプリAPI・設定ファイル・保存データへのアクセスは404、POSTは拒否された。Funnelは無効。

再確認は `--write` を外すと生成物を `.artifacts/anonymous-matching/` にのみ書き出す。資料の配信は `python3 scripts/ai-guide/serve-matching.py` で起動できる。Tailscaleで共有する場合、既存の設定を確認し、8443番が空いていれば別ターミナルから `tailscale serve --bg --https=8443 http://127.0.0.1:49171` を実行する。停止は `tailscale serve --https=8443 off` の後に配信プロセスを終了する。アプリのポートやリポジトリのディレクトリは共有しない。

## Azure と OpenAI API の連携図

[編集元](architecture.json)から [Azure と OpenAI API の連携図](architecture.html)を生成した。Azure 配置の設計を示す。分類・再順位付け・生成の接続先を OpenAI API に統一し、サーバー用の `OPENAI_API_KEY` は Azure Key Vault で管理する。ローカルでは [README](../../README.md) の起動手順を使う。

| 項目 | 結果 |
|---|---|
| diagram_type | architecture |
| output | docs/diagrams/architecture.html |
| specification_sha256 | ffeb42e1aa443a0b31774ee6dac4375512142349b5fbe642c9d7ea107236de6f |
| specification_bytes | 2386 |
| artifact_sha256 | 9255d33062ef993d5dae682ff0a7cc6fd04042d2be93ffc90d579d4a6554dd80 |
| artifact_bytes | 709010 |
| validation | 9/9 showcase、0 errors、0 warnings |
| browser_evidence | passed |
| visual_review | passed |
| correction_rounds | 0 |

Archify の `validate` と `deliver` で上記の生成結果を確認した。初回の `visual-check` は Chrome が起動時に終了したため、同じ HTML で再実行した。[再実行の測定記録](architecture.visual-check.json)では、ライト表示の 1440×900、1600×1000、1920×1080、2048×1320 で縦横ともにはみ出しがなかった。

[ライト・ダークの画像一覧](architecture.visual-check.html)に含まれる 1440×900 と 2048×1320 の計4枚を別途確認した。ノード内に説明が収まり、OpenAI API、Cosmos DB、Key Vault に向かう経路とラベルは重なっていない。生成された測定記録の `visualReview: pending` は機械測定時の状態のまま保持した。

図中の説明は日本語、ビューアの固定操作と HTML の `lang` は英語。検証範囲は図の表示であり、全操作・全形式のエクスポート、Azure への展開、OpenAI API への接続や検索品質は対象外とした。

## AI とデータの流れ（2026-12-28）

[全体図・工程別の説明](ai-guide.html) と [PDF 版](ai-guide.pdf) はローカルでの実装を扱う。全体図の9経路から27工程に進める。[Excel と相談の実例](ai-guide.html#example)、[画面と権限](ai-guide.html#roles)、[保管場所](ai-guide.html#storage)、[実行履歴](ai-guide.html#history) を分けた。HTML は日本語で、アプリやネットワークなしで読める。実装ファイルへの相対リンクにはリポジトリが必要。

### 保存記録との照合

2026-12-27 22:02 JST が最終更新のローカル Live 保存先を読み取り、元の文書・会話・個人名・内部 ID を資料に転記せず集計した。この保存先での再取込、依頼送信や公開処理は行っていない。資料は自動更新しない。2026-12-28 の匿名候補検索は別の保存先で実施し、下の履歴集計から除外した。

- [取込結果](../validation-results/20261227-openai-local/workbook-batches.md) と文書の第12版を照合した。構造化、分類、技能抽出で各353件の根拠 ID が現行版の集合と一致し、重複は0件。経験、分類結果、検索単位の根拠と出典本文にも欠落・重複はなかった。
- 採用した延べ168件の引用が参照先の全文に一致し、元の表現が引用に含まれた。同じ分類・表示名でまとめると135件。検索に利用可能な7件はすべて案件の区分だった。登録語検索ではラダーは1案件の技術と実務、Blazor は2案件の技術が一致した。AI 検索では Blazor の2案件で本人の作業と技術が対応し、片方の習得スキルにも同じ技術があった。保存時点では両ルームで対象の協力者が承諾済みだった。依頼前の例を現在の新規候補数と区別した。
- 全版の `aiRun` 568件から、提供元の異なる要求 ID を持つ419件と、試行0回の保存応答再利用149件を分離した。旧モデル363件と現設定56件の合計が419件。第12版の35件はすべて現設定で成功し、再試行は0回。これらはこの保存先の集計であり、他の環境の送信、請求額、技能判定・検索順位の品質を示さない。

### ガイドの再生成

編集元は [集計値と説明](ai-guide.json)、[生成スクリプト](../../scripts/render_ai_guide.py)、[スタイル](../../scripts/ai-guide/guide.css)、[画面操作](../../scripts/ai-guide/guide.js)。集計対象を更新するときは、保存した時刻、文書版、実行履歴と画面の説明も再確認する。生成スクリプトは検証環境のデータや認証情報を読み込まない。

リポジトリ直下で次を実行する。ブラウザー検証は web の依存関係と Playwright の Chromium を使用する。検証だけの場合は `--write` を外すと結果は `.artifacts/ai-guide/` に残る。

```sh
python3 scripts/render_ai_guide.py
python3 scripts/render_ai_guide.py --check
node scripts/ai-guide/verify.cjs --write
```

[表示検証とハッシュ](ai-guide.check.json) を参照。Chromium で幅320〜2048pxの15種類、6画面、ライトとダークの計180通りをオフラインで検査した。全体図と実例を [PC ライト](ai-guide.map.1440.light.png)、[PC ダーク](ai-guide.example.1440.dark.png)、[スマホ ライト](ai-guide.map.390.light.png)、[スマホ ダーク](ai-guide.example.390.dark.png) でも目視し、表の列、流れの線、件数、ラベルの重なりを確認した。スマホはブラウザーの幅を変更した検証で、iPhone 実機での試験は含まない。

[検証スクリプト](../../scripts/ai-guide/verify.cjs) で9経路・7役割の順序、分類と送信先の切替、全角・大小文字を含む検索、該当なし、履歴移動、テーマ、キーボード操作、内部 ID と参照ファイルを検査した。工程8と実例から AI 検索と登録語検索の違いを確認できる。別資料の節への移動先を含め、リンク183件を検査した。PDF は全14ページで、概要5ページに続き3工程ずつを収録する。

macOS の PDFKit で確認した。印刷時の日本語フォントと太字の合成を調整した後、全27工程の見出しと「匿名候補」「公開」「ラダー」「Blazor」など20語をそれぞれ検索できた。冒頭5ページには資料内の移動先が45個ある。原本や端末の絶対パスは PDF に含めていない。

### 主要3経路の図

[編集元](ai-dataflow.json) から [職歴・相談・事例が届くまで](ai-dataflow.html) を生成した。相談と許可済みの抜粋を AI への入力として示し、アプリによる順位付けと表示前の権限確認を区別した。凡例と一致するよう矢印の色を修正し、最終版で再検証した。

| 項目 | 最終結果 |
|---|---|
| diagram_type | dataflow |
| output | docs/diagrams/ai-dataflow.html |
| specification_sha256 | b59b2e9e853742f2472566a2e52fa7da9efd2499755742c91b285eaad1aeb758 |
| specification_bytes | 4593 |
| artifact_sha256 | 2b5c38680bbd7fcdf74930ca2019d517ab55027a141f55d8c35f69c6b95ddff9 |
| artifact_bytes | 726753 |
| validation | 9/9 showcase、0 errors、0 warnings |
| browser_evidence | passed |
| visual_review | passed |
| correction_rounds | 1 |

Archify の `validate` と `deliver` に合格した。[ブラウザーの測定記録](ai-dataflow.visual-check.json) ではライトの 1440×900、1600×1000、1920×1080、2048×1320 ですべての表示が収まった。別途、[両端のサイズと両テーマの4枚](ai-dataflow.visual-check.html) を目視し、経路、矢印、説明、下段のカードに重なりや欠けがないことを確認した。測定時の `visualReview: pending` は書き換えていない。図の説明は日本語で、この補助図の固定操作と HTML の `lang` は英語。
