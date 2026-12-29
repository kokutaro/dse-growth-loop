# OpenAI による一次検索の分類評価

新規の分類と再順位付けは OpenAI の [Chat Completions](https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create) を使う。以前のリンクやスクリプト参照を維持するため、文書名と `scripts/jev_evaluation.py` には旧名が残っている。保存済みの Jev 応答はオフライン比較専用とし、その承認や測定結果を OpenAI に引き継がない。

## 無料で送信計画を確認する

次のコマンドは承認済みの合成データから計画を作り、全リクエストの形式と大きさを検査する。API キーを読み込まず、外部推論も実行しない。既存の計画は上書きできないため、再作成時は新しい出力先を指定する。

```sh
mkdir -p .artifacts
dotnet run --project src/Dse.Evaluation -- --write-openai-plan .artifacts/openai-plan.json
python3 scripts/jev_evaluation.py .artifacts/openai-plan.json --out .artifacts/openai-capture
```

`openai-evaluation-v1` の計画にはデータセット、分類体系、正規化辞書のハッシュ、固定モデル、プロンプト版、本文と質問、断片・人物・質問への対応を記録する。同じ分割・同じ種別・同じ入力の重複を除く。判定ラベル、正解 ID、合成の分類結果は送信しない。参照権限のない文書、撤回済み・旧版の文書、参加不可の人物は対象外とする。

`state` と `questions` をモデルに渡し、厳密な JSON Schema で `answers` を要求する。各選択肢の確率、確率最大の選択肢、分布全体に対する確信度、指定の経験を裏付ける確率を個別に検査する。根拠不足で評価しなかった経験の確率は未評価のままにする。評価器は既存の比較条件に従い、確率合計と 1 の差が 0.000001 以下の分布だけを採用する。アプリの丸め誤差許容範囲は `ChoiceProbabilityRules` で別に定義している。

## 費用と送信条件

評価用の固定モデルは `gpt-6-luna`。100 万トークン当たり入力 0.75 USD、出力 4.50 USD として計算する。[OpenAI のモデル情報](https://developers.openai.com/api/docs/models/gpt-5.4-mini)

1 試行の予約枠は入力 16,000、出力 2,000 トークンで 0.021 USD。既定の集合は 330 件で 6.93 USD、手動診断を含む絶対上限は 350 試行で 7.35 USD。これは全試行で上限まで使用した場合の試算であり、実請求額は未確認。旧 Jev の 1 USD 枠では実行できない。

実送信する場合は計画、試行数、費用上限の承認を別途取得する。上の Python コマンドに `--execute-openai`、`--credit-budget-usd` と承認額、`--approval-reference` と承認記録の識別子を追加する。API キーは環境変数または Git 管理外のルート `.env` の `OPENAI_API_KEY` を使う。キーを引数に渡さない。宛先は `https://api.openai.com/v1/chat/completions` に固定し、`store=false` で送信する。HTTP リダイレクト、自動再送、別モデルへの切り替えは行わない。

送信直前に `responses.jsonl` へ予約を保存する。完了済みの試行は再送せず、未確定・失敗の試行は停止して入力と出力の最大額を予約したままにする。手動診断後の `--recovery-response` は元の入力と一致する記録に限って取り込み、診断分も回数と費用に加える。

## 保存済み分布で一次検索を比較する

```sh
dotnet run --project src/Dse.Evaluation -- --openai-plan .artifacts/openai-plan.json \
  --openai-capture .artifacts/openai-capture/responses.json --large --out .artifacts/openai-tuning
```

この採点では追加の推論を行わない。確認集合を採点する場合は `--split final --gates` と、承認済み計画の SHA-256 を `openAiPlanSha256` に記録したゲートファイルを指定する。旧版の `jevPlanSha256` は Jev の記録だけに使う。

L は原本文と質問から `ProfileExtraction.Terms` で抽出した語の一致だけを使う。A〜E は保存済みの分類分布を使い、人物と事例を分けて一次 Recall、HitRate、経験条件による増分、候補上限で失った正解数を記録する。最終順位と検索全体の応答時間を測定するには[再順位付けと検索比較](retrieval-experiments.md)が必要になる。

## 2026-10-03 の Jev 測定記録

[実JEV比較結果・記録・Todo照合](validation-results/20261003-issue-14-jev/results.md)。330件を完了、手動追加4回、合計334試行。確認集合の人物RecallはL=80%、D/E=100%だが、調整集合ではL/E=100%、D=80%。確認集合の改善を一般化せず、本番採用・LLM再順位付けは保留する。

### 当時の質問数の拡張と再評価

[拡張案v2](../evaluation/expansion-v2/README.md)に、調整/確認それぞれ正解あり20問＋正解なし4問、計48問と原本120資料を追加した。ユーザーが追加ラベルを承認した後、新計画・選定手順を固定して168件を実分類した。調整で選定した条件を確認前に再固定し、確認20問のEは人物Recall95%／事例90%／一次HitRate19/20。[追加集合の結果](validation-results/20261003-issue-14-jev-v2/results.md)を参照。旧結果と別runとして保存し、実LLM順位と本番採用は未完了。
