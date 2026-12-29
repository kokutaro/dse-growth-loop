# Anonymous workspace server contract

`/api/v1/workspace` uses the existing authenticated `ActorAccess`/IdentityResolver and current server repository in both Demo and Azure modes. DTO allowlists are in `Dse.Domain/AnonymousWorkspace.cs`; server adapters and endpoints are `AnonymousWorkspaceService.cs`, `AnonymousWorkspaceKnowledge.cs`, and `AnonymousWorkspaceEndpoints.cs`. Register `AnonymousWorkspaceService` with the same repository, SourceGuard, AccessFence, ConversationService, KnowledgeService, IdentityResolver, configuration and clock as the existing app, then call `MapAnonymousWorkspace` on the authenticated v1 group.

## Capabilities and legacy isolation

`contractVersion=anonymous-workspace-v1`, `available`, `structuredIdentifiersRemoved`, `roomLocalAliases`, and `opaqueOperationIds` are true. `freeTextAnonymized=false`. `legacyApiIsolation=operator-or-development` is advertised only when `Workspace:LegacyApisRestricted=true`; otherwise it is `not-enforced`. This flag must be set only alongside enforced legacy API restrictions by the hosting app. Employee UI must require this isolation value and use only the workspace routes. The server service alone cannot isolate old routes, SignalR, jobs, person search or arbitrary record APIs. Legacy access must be limited to operators in production; development fixture tools remain outside the employee privacy boundary. Profile/document access must remain self-only. Processing mode `fixture` is not Azure or live AI evidence.

Structured employee/principal/tenant/participant/owner/source/scope/evaluator IDs and raw original citations are never fields in workspace responses. Public identifiers (`awc-`, `awr-`, `awi-`, `awm-`, `awk-`) and aliases (`awa-`) are random values persisted in private idempotency records, not hashes of a person or public IDs reused as internal session IDs. Alias IDs are independent for each room. Mapping indexes contain internal hashes only in storage and are not API resources. ETags are concurrency validators. Pagination is encrypted, principal/tenant/filter-bound and expires using the existing PageTokens implementation; raw repository continuation tokens are not returned.

## Read/write behavior

Challenge/invitation context (title and summary) is available to the owner and invited recipient before acceptance. Private room, chat, knowledge and identity-consent data require current membership and intersecting tenant/scope authorization; invitation or guessed opaque ID alone does not authorize access. Accept joins immediately without extra requester approval. Leave revokes room access. Every read re-resolves current authority; response building and serialization stay within the tenant durable AccessFence. Private room responses also hold ConversationLocks throughout serialization. New mutations acquire that fence before the existing conversation locks; Knowledge/participation services which already own the fence are called without a nested fence and their responses are separately revalidated before serialization. An interrupted or ambiguous consumer preserves the existing fail-closed fence/recovery behavior.

Declined/left lost acknowledgements can replay only the existing conversation receipt: tenant, actor, operation/key hash, exact input+ETag fingerprint, source participation and current recipient binding/scope are rechecked under fence and room lock. Replay returns status only and never restores room body access. A changed body/key is rejected rather than issuing a second departure.

Writes retain the original service's `Idempotency-Key` and `If-Match` contracts, with input allowlists rejecting unknown structured fields. Message `clientMessageId` must be a canonical UUID, and is returned only to its author for pending-send recovery; other participants receive null. Saved message IDs are stable opaque IDs across retries. The durable internal message outbox contains no body/name; employee hints/polling carry no body/name or raw subscription IDs. Internal worker messages may contain internal routing IDs and are not employee-visible. Chat read polling works without the old SignalR hub. After commit, the endpoint triggers the existing durable outbox delivery with a two-second limit and private routing IDs; failures are swallowed so the saved message remains saved. Saving a message is not evidence that AI processing or transport delivery completed.

Invitation candidates are derived from the challenge text through existing retrieval, SourceGuard and current profile availability. `awt-` tokens expire after ten minutes, are bound to the issuing owner and challenge version and cannot be replaced with a person ID. Invite revalidates the selected current source and freshly resolved target binding/scope/availability before creating the participation. Primary profile owner must exactly match the current binding principal. Existing alias bindings are also reread and fail closed after rebinding; old alias mappings never authorize the new principal. The internal identity-consent-only resolver preserves already stored peer aliases when a peer becomes ineligible so disclosure can permanently clear all old grants and report unavailable; it still rechecks the caller’s current principal, scopes and membership, never returns room/chat/knowledge body, and never creates a missing alias without the strict validation.

Known literal participant IDs/principal IDs/profile display names and obvious email/UUID shapes are rejected in new free-input requests. Existing unsafe text is replaced with a neutral display notice; unsafe published-case content fails closed. This is a bounded defense, not complete text anonymization: unknown names, indirect identification, context, pasted documents and model inventions may still identify someone. Explicit real-name disclosure is a separate consent endpoint; case-publication and analysis consent remain separate.

### 匿名の協力候補とスキルの照合

機械設計と電子技術の架空協力者4人を使った[取込・検索・順位の検証記録](validation-results/20261229-engineering-matching/results.md)を参照。相談者画面の読み取りは、ルームや実名開示の同意状況も含めて、端末の切断後に開始済みの処理を最大1分の期限内に終える。認可と応答の書き出しは同じ権限確認の範囲内に置く。読取や更新の結果自体が不明な場合は自動でロックを解放しない。

相談者本人の操作で次の2経路を使う。候補の取得と参加依頼は別の操作である。通常の人物検索・自然文検索にはこの匿名候補の順位付けを適用しない。

#### AI を使う場合

Live で `candidateSearchModel` が有効なとき、`POST /api/v1/workspace/challenges/{id}/candidate-search` に `{"useOpenAi":true}` を送る。操作がないときに AI 検索は実行しない。ローカルのモデルは `gpt-6-luna`。検索時点で開いている自分のルーム、現在の所属範囲・協力可否・参加状況・原文の有効性を確認する。相談者本人やすでに依頼した人は除く。

1. 本人の実務を含む案件から、出典との照合が済んだ担当作業（`w`）、案件の技術（`t`）、同じ案件に記載された習得スキル（`k`）を取り出す。案件外の自己 PR や記入例、習得だけの記載は使わない。登録語一致での事前絞り込みはしない。入力の長さや根拠件数に応じて分割する。
2. `invitation-match-v2` が相談のタイトルと本文、案件・根拠の一時番号と抜粋を送信する。氏名欄、内部 ID、原本、会話、役割欄、期間欄は送らない。既知の識別情報を検査するが、自由記述が完全に匿名化される保証はない。
3. モデルは各案件の `match` に直接・関連・技術欄のいずれかと根拠番号、または該当なしを返す。対応する担当作業を `work`、習得スキルを `learning` に選ぶ。サーバーが種類と番号を検査し、分割した同一案件の根拠を合わせる。推論待ちの間はテナントのロックを保持しない。送信・結果表示・依頼の各段階で権限と出典を再確認する。
4. [根拠の照合](../src/Dse.Infrastructure/AnonymousWorkspaceService.Evidence.cs) では、担当作業に該当技術の使用が明記されている場合にその記載を優先する。技術欄とその技術に対応する作業が同じ案件にそろえば使用を推定する。技術名だけでは実務を推定しない。
5. [順位付け](../src/Dse.Domain/InvitationRanking.cs) の `invitation-ranking-v3` では直接一致60点、関連実務45点、使用の推定36点。推定には同じ案件の習得スキルと、同じ技術に対応する別案件での作業に各8点を1回ずつ加える。重複する引用や分割した案件を別案件の裏付けに数えない。
6. 該当作業の役割は主導20点、担当14点、補助7点、不明0点。重複を除いた案件参加月数に対し、1・3・6・12・24か月以上の各段階で4・8・12・16・20点を加える。技術欄だけなら20点に期間点の4分の1を加え、役割点は付けない。該当なしは除く。
7. 同一人物は直接の一致を優先する。それ以外は一致区分ごと、推定の場合はさらに同じ技術ごとに集計し、最も得点の高い組を使う。別の組から役割や期間を流用しない。得点の高い順に最大10人を返す。同点なら関連性、役割、月数、最後に内部 ID で順序を固定する。相談ごとに計算し、点数を返したり恒久的な人物評価として保存したりしない。[配点と逆転例](diagrams/anonymous-matching.html#ranking) を参照。

v3 では、訂正のない Excel 案件の役割が空欄のとき、[同一案件の検証済みセル](../src/Dse.Infrastructure/WorkbookBatches.cs) を使う。「チーム構成」の直上にある役割が同一シート・同一列で一意に定まる場合に限り、設計担当や評価補助などを読み取る。非表示のセルや数式、チームの構成人数、他の案件の記載からは推定しない。設計リーダーが測定に参加した場合も、測定の主導は作業記述で確認する。役割欄はサーバー内で計算に使い、モデルに渡す作業文に追加しない。

応答は `items` と `mode` を持つ。新規送信は `openai`、直近の判定の再利用は `cached`、両者の併用は `mixed`、送信対象がなければ `noSources`。同じ権限・版・入力に対する再利用は最長5分。失敗時は順位の一部や登録語検索の結果を AI の結果として返さない。実行は `aiRun`、10分間だけ有効な依頼用識別子と対象の対応は `catalog` の `idempotency` に保存する。

端末が検索中に切断された場合、送信済みの1回は提供元の期限内に受信・精算し、未送信の分割を中止する。次に利用者が明示的に検索すると、再度権限と版を検査し、有効な分割結果だけを再利用できる。通信結果が不明な場合は[復旧手順](ai-adapters.md#会計を使用しない通常運用)に従う。

実行枠が使用中・終了確認待ちで照合を進められないとき、HTTP 503 と `CANDIDATE_AI_BUSY` を返す。他の利用者の情報は返さず、UI は登録語検索を案内する。AI への再送や登録語検索への切り替えは自動では行わない。

各候補には `matchingRoutes` の `semanticPractice`、`inferredPractice`、`technologyList` のいずれか、`match` の関連性・役割・期間帯・任意の作業区分と相談中の語を返す。`match.relevance` が `inferred` の場合、`support` に `projectWork` と、該当する `acquiredSkill`・`multipleProjects` を含める。`confidence` は技術と作業だけで `moderate`、追加の裏付けが1種類以上あれば `high`。確率や熟練度を示す値ではない。自由なモデル出力や根拠の原文を返さない。[ダミーデータでの確認結果](validation-results/20261228-anonymous-matching/multi-evidence.md) を参照。

#### 登録語を使う場合

`GET /api/v1/workspace/challenges/{id}/candidates` は外部送信しない。相談のタイトルと本文から、既存の検索語に加えて英数字の技術名やカタカナ語を取り出す。全角と半角、大文字と小文字をそろえ、識別子の境界で照合する。たとえば「Blazorの使い方」は「Blazor WebAssembly」に一致し、「MyBlazor」には一致しない。

`matchingRoutes` の `specificSkills` は実務経験の記載への一致を示す。`technologyList` は、検索できる実務経験を含む同じ案件で、原文と照合済みの要素技術欄に一致したことを示す。要素技術の記載だけではその技術を本人が実務で使ったと判定しない。学習、資格、記入例だけではこの経路の候補に含めない。通常の人物検索にはこの経路を追加しない。複数の案件に一致しても候補は一人にまとめる。参加依頼は相談者が候補を選んでから送信する。

## Knowledge adapter

All draft/read/edit/review/consent/approve/withdraw/outcome/feedback/recovery actions go through the existing authoritative KnowledgeService. Participant/evaluator/consent keys are room aliases; self is labeled `あなた`. Scope references (`aws-`) and evidence references (`awe-`) are room-local random tokens resolved back to existing IDs only after current membership and allowed-source checks. Other-room tokens or raw IDs are rejected. Nested section objects allow only field/text/basis/evidenceIds. Numeric metadata validation remains strict. Editing increments the source version and resets publication/analysis consents through the existing service, while changed/withdrawn catalog sources fail SourceGuard validation.

`analysisMetadata.departmentId` is null or an `awd-` token for a previously stored department value; raw department IDs cannot be submitted or returned. The existing IdentityResolver does not provide an authoritative self-department catalogue, so anonymous UI cannot invent or infer a department from a scope or profile. Introducing new department metadata requires an independently authorized category/token provider; this remains an explicit limitation for distinct-department analysis.

Public case search/detail requires a current source projection AND approved conversations authority (`knowledge-v1`, current membership/version, all participant publication consent). Seed catalogue entries without that authority are excluded. Published DTO contains only opaque case ID, title, approved sections, derived summary, version and processing mode. It has no raw evidence references, case participant IDs, raw metadata, draft or conversation body. Withdrawal/edit/membership changes invalidate former public IDs via SourceGuard and the authority check.

## Evidence and pending work

`AnonymousWorkspaceTests` exercises in-memory repositories under both Demo and Azure-mode IdentityResolver bindings, invite-before-join rejection, immediate join/leave, tenant/scope isolation, unlinkable aliases, raw-ID/unknown-field rejection, message idempotency/self UUID, current source availability, response-consumer fence+room lock, knowledge token translation, edit consent invalidation and former-case denial. These are local server regression tests with fixture AI, not Azure authentication, transport, Cosmos RU, production concurrency or live model-quality certification. Root integration owns legacy restrictions, DI, browser E2E and actual transport verification. No deployment, paid resource startup or live AI call is part of this implementation.

## Local fixture preservation

Demo seeds are not an automatic migration. Existing local records may retain the earlier demo profile owner/principal mismatch; binding checks now reject those records instead of changing user corrections. The AppHost accepts `Data__LocalPath` for an explicitly chosen isolated fixture store while keeping its previous default. For this browser review use a new path, for example `Data__LocalPath="$PWD/.artifacts/workspace-contract-review" aspire run --apphost src/Dse.AppHost/Dse.AppHost.csproj`. Existing `.artifacts/local-ingestion` remains untouched. This is Demo/Mock startup and does not configure Azure authentication or resources.
