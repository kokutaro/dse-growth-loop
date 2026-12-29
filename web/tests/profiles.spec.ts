import { test, expect } from "@playwright/test";
import path from "node:path";

test("根拠が100件を超えるXLSXは原文を保持して自動分割し、全件を構造化する", async ({ page, request }) => {
  test.setTimeout(60000);
  await page.goto("/validation.html");
  await page.getByLabel("文書名", { exact: true }).fill("全テキスト上限の架空プロフィール");
  await page.getByLabel("原本ファイル").setInputFiles(path.resolve("tests/fixtures/internal-resume.xlsx"));
  const accepted = page.waitForResponse(r => r.url().endsWith("/api/v1/documents") && r.request().method() === "POST");
  await page.getByRole("button", { name: "アップロード", exact: true }).click();
  const { documentId } = await (await accepted).json();
  await expect(page.locator(".documents")).toContainText("検索投影済み", { timeout: 45000 });
  await expect(page.locator(".documents")).toContainText("説明タブ専用スキル");
  await expect(page.locator(".documents")).toContainText("Postgre SQL 16");
  const pipeline = await (await request.get(`/api/v1/documents/${documentId}/pipeline`)).json();
  expect(pipeline.workbookCapture.sheets).toEqual(["説明専用", "02. スキル記入シート(例つき)", "説明補足"]);
  expect(pipeline.workbookCapture.spanCount).toBeGreaterThan(100);
  expect(pipeline.workbookCapture.maxEvidence).toBe(100);
  const { spanCount, maxEvidence, processedEvidenceCount, batchCount } = pipeline.workbookCapture;
  expect(pipeline.workbookCapture.structuredEvidenceCount).toBe(spanCount);
  expect(processedEvidenceCount).toBe(spanCount);
  expect(batchCount).toBeGreaterThanOrEqual(Math.ceil(spanCount / maxEvidence));
  const batches = pipeline.runs.filter((run: { operation: string }) => run.operation === "structureWorkbook");
  expect(batches).toHaveLength(batchCount);
  const ids = new Set<string>();
  for (const batch of batches) {
    expect(batch.status).toBe("succeeded");
    expect(batch.trace.promptVersion).toBe("workbook-batch-v3");
    expect(batch.trace.evidenceIds.length).toBeGreaterThan(0);
    expect(batch.trace.evidenceIds.length).toBeLessThanOrEqual(maxEvidence);
    for (const id of batch.trace.evidenceIds) {
      expect(ids.has(id)).toBe(false);
      ids.add(id);
    }
  }
  expect(ids.size).toBe(spanCount);
  await expect(page.locator(".documents")).toContainText(`Excelの根拠${spanCount}件を${batchCount}回で処理し、全${spanCount}件の照合が完了しました。`);
  await expect(page.locator(".documents .evidence-text")).toHaveCount(spanCount);
  await expect(page.getByRole("button", { name: "構造化・分類を再実行" })).toHaveCount(0);
  expect(pipeline.job.status).toBe("ready");
  expect(pipeline.job.lastErrorCode).toBeNull();
  await page.getByRole("button", { name: "プロフィールを更新", exact: true }).click();
  await expect(page.getByTestId(documentId).first()).toContainText("案件外の原文文脈");
});

test("101シートの通常取込で100件を超える履歴、全出典、本人の全経験を確認できる", async ({ page, request }) => {
  test.setTimeout(120000);
  const source = Array.from({ length: 101 }, (_, i) => "架空の業務記録" + String(i + 1).padStart(3, "0"));
  const memberSkillReads: string[] = [];
  page.on("request", r => { if (r.url().endsWith("/skill-fragments")) memberSkillReads.push(r.url()); });
  await page.goto("/#profile");
  const documents = page.getByRole("region", { name: "文書を取り込む" });
  await documents.getByLabel("文書名", { exact: true }).fill("複数ページの架空職歴");
  await documents.getByLabel("原本ファイル").setInputFiles(path.resolve("tests/fixtures/many-sheets.xlsx"));
  const accepted = page.waitForResponse(r => r.url().endsWith("/api/v1/documents") && r.request().method() === "POST");
  await documents.getByRole("button", { name: "アップロード", exact: true }).click();
  const { documentId } = await (await accepted).json();
  await expect(documents.getByRole("status")).toContainText(/検索投影済み|確認待ち|保留|失敗|取り消し/, { timeout: 90000 });
  await expect(documents).toContainText("Excelの根拠101件を101回で処理し、全101件の照合が完了しました。");
  const result = await (await request.get(`/api/v1/documents/${documentId}/pipeline`)).json();
  expect(result.workbookCapture).toMatchObject({ spanCount: 101, structuredEvidenceCount: 101, processedEvidenceCount: 101, batchCount: 101 });
  expect(result.runs).toHaveLength(100);
  expect(result.moreRuns).toBe(true);
  await documents.getByText("各段階の成否・根拠・モデル版").click();
  await expect(documents.getByText("最初の100件を表示しています。")).toBeVisible();
  const preview = documents.locator(".evidence-text");
  await expect(preview).toHaveCount(source.length);
  expect((await preview.allTextContents()).sort()).toEqual(source);
  await expect(documents.getByRole("button", { name: "技能候補の元になる断片を確認" })).toHaveCount(0);
  expect(memberSkillReads).toEqual([]);
  await page.getByRole("button", { name: "プロフィールを更新", exact: true }).click();
  const descriptions = page.getByTestId(documentId).getByLabel("経験の説明");
  await expect(descriptions).toHaveCount(source.length, { timeout: 10000 });
  expect((await descriptions.evaluateAll(nodes => nodes.map(node => (node as HTMLTextAreaElement).value))).sort()).toEqual(source);
  await expect(page.locator(".profiles").getByRole("alert")).toHaveCount(0);
});

test("旧20件上限の資料を再実行し、全履歴の集計による進捗と管理者の技能確認を区別する", async ({ page }) => {
  let state = "needs_review", writes = 0, skillReads = 0;
  const previewReads: (string | null)[] = [];
  const doc = { id: "long-book", title: "大きな架空資料", sourceVersion: 1, activeVersion: 1, status: "ready" };
  await page.route("**/api/**", route => {
    const req = route.request(), url = new URL(req.url()).pathname;
    if (req.method() !== "GET") {
      expect(url).toBe("/api/v1/jobs/held/retry");
      writes++;
      state = "processing";
      return route.fulfill({ status: 202, json: { jobId: "retry-job", status: "queued" } });
    }
    if (url === "/api/config") return route.fulfill({ json: { mode: "Demo" } });
    if (url === "/api/v1/upload-context") return route.fulfill({ json: {
      personId: "demo-person-01", departmentId: "fixture", scopeIds: ["demo"], maxBytes: 1048576, canReviewSkills: true,
    } });
    if (url === "/api/v1/documents") return route.fulfill({ json: { items: [doc], continuationToken: null } });
    const held = state === "needs_review", ready = state === "ready", id = held ? "held" : "retry-job";
    if (url === "/api/v1/documents/long-book") return route.fulfill({ json: { ...doc, enrichmentJobId: id } });
    if (url.endsWith("/pipeline")) return route.fulfill({ json: {
      processingMode: "fixture", sourceVersion: 1, moreRuns: !held,
      job: { id, status: state, etag: '"job-etag"', lastErrorCode: held ? "PROFILE_FRAGMENT_LIMIT" : null },
      workbookCapture: { spanCount: 110, maxEvidence: 100, structuredEvidenceCount: held ? 0 : 110,
        processedEvidenceCount: ready ? 110 : 0, batchCount: ready ? 110 : 0 },
      runs: held ? [] : Array.from({ length: 100 }, (_, i) => ({
        id: "batch-" + i, operation: "structureWorkbook", status: "succeeded", trace: { evidenceIds: ["cell-" + i] },
      })),
    } });
    if (url.endsWith("/skill-fragments")) {
      skillReads++;
      return route.fulfill({ json: { items: Array.from({ length: 110 }, (_, i) => ({
        id: "fragment-" + i, description: "架空の技能確認 " + i, contentOnly: true, historyOnly: false,
      })) } });
    }
    if (ready && url.endsWith("/evidence")) {
      const cursor = new URL(req.url()).searchParams.get("continuationToken");
      previewReads.push(cursor);
      if (previewReads.length === 2) return route.fulfill({ status: 429, headers: { "Retry-After": "1" }, json: {} });
      return route.fulfill({ json: {
        items: Array.from({ length: cursor ? 10 : 100 }, (_, i) => ({
          id: "cell-" + (i + (cursor ? 100 : 0)), location: { label: "架空職歴" }, text: "架空の業務記録",
        })),
        continuationToken: cursor ? null : "next",
      } });
    }
    return route.fulfill({ json: { items: [], continuationToken: null } });
  });
  await page.goto("/#profile");
  const documents = page.getByRole("region", { name: "文書を取り込む" });
  await documents.getByRole("button", { name: "資料一覧を更新" }).click();
  await documents.getByRole("button", { name: /大きな架空資料/ }).click();
  await expect(documents).toContainText("以前の20件の上限");
  await documents.getByRole("button", { name: "構造化・分類を再実行" }).click();
  await expect(documents).toContainText("構造化済みの根拠 110 / 110件");
  await expect(documents.getByRole("progressbar")).toHaveAttribute("value", "110");
  await expect(documents).toContainText("分類と検索への反映が終わるまでお待ちください");
  await expect(documents).not.toContainText("表示中の履歴のみ");
  await expect(documents).not.toContainText("照合が完了");
  expect(skillReads).toBe(0);
  state = "ready";
  await documents.getByRole("button", { name: "進捗を更新" }).click();
  await expect(documents).toContainText("全110件の照合が完了しました");
  await expect(documents.getByRole("link", { name: "この断片の保存済み抽出を確認する" })).toHaveCount(110);
  await expect(documents.locator(".evidence-text")).toHaveCount(110);
  expect(previewReads).toEqual([null, "next", "next"]);
  await expect(documents.getByRole("alert")).toHaveCount(0);
  await expect(documents).not.toContainText("続きから再開します");
  expect(skillReads).toBe(1);
  expect(writes).toBe(1);
});

test("旧上限で保留中のExcelを再アップロードせず再実行し、5分経過後も353件の完了を確認する", async ({ page }) => {
  let state = "needs_review";
  let polls = 0, busyOnce = true;
  const writes: string[] = [];
  const doc = { id: "fixture-book", title: "保留中の架空職歴表", sourceVersion: 1, activeVersion: 1, status: "ready" };
  await page.route("**/api/**", route => {
    const req = route.request();
    const url = new URL(req.url()).pathname;
    if (req.method() !== "GET") {
      writes.push(req.method() + " " + url);
      expect(req.headers()["if-match"]).toBe('"old-etag"');
      expect(req.headers()["idempotency-key"]).toBeTruthy();
      state = "processing";
      return route.fulfill({ status: 202, json: { jobId: "retry-job", status: "queued" } });
    }
    if (url === "/api/config") return route.fulfill({ json: { mode: "Demo" } });
    if (url === "/api/v1/upload-context") return route.fulfill({ json: {
      personId: "demo-person-01", departmentId: "fixture", scopeIds: ["demo"], maxBytes: 1048576,
    } });
    if (url === "/api/v1/documents") return route.fulfill({ json: { items: [doc], continuationToken: null } });
    const held = state === "needs_review";
    const id = held ? "old-job" : "retry-job";
    if (url === "/api/v1/documents/fixture-book") return route.fulfill({ json: { ...doc, enrichmentJobId: id } });
    if (url === "/api/v1/documents/fixture-book/pipeline") {
      polls++;
      if (state === "processing" && busyOnce) {
        busyOnce = false;
        return route.fulfill({ status: 503, json: { code: "ACCESS_BUSY", retryable: true } });
      }
      const first = Array.from({ length: 100 }, (_, i) => "cell-" + i);
      return route.fulfill({ json: {
        processingMode: "fixture", sourceVersion: 1,
        job: { id, status: state, etag: '"old-etag"', lastErrorCode: held ? "WORKBOOK_AI_EVIDENCE_LIMIT" : null },
        workbookCapture: { spanCount: 353, maxEvidence: 100, ...(state === "ready" ? { processedEvidenceCount: 353, batchCount: 5 } : {}) },
        runs: held ? [] : [
          { id: "batch-1", operation: "structureWorkbook", status: "succeeded", trace: { evidenceIds: first } },
          { id: "batch-2", operation: "structureWorkbook", status: "failed", trace: { evidenceIds: ["cell-100"] } },
          { id: "classify", operation: "decide", status: "succeeded", trace: { evidenceIds: ["cell-101"] } },
        ],
      } });
    }
    return route.fulfill({ json: { items: [], continuationToken: null } });
  });
  await page.clock.install({ time: new Date("2026-10-11T12:00:00Z") });
  await page.clock.pauseAt(new Date("2026-10-11T12:00:10Z"));
  await page.goto("/#profile");
  const documents = page.getByRole("region", { name: "文書を取り込む" });
  await documents.getByRole("button", { name: "資料一覧を更新" }).click();
  await documents.getByRole("button", { name: /保留中の架空職歴表/ }).click();
  await expect(documents).toContainText("再アップロードは不要です");
  expect(writes).toEqual([]);
  const retry = documents.getByRole("button", { name: "構造化・分類を再実行" });
  const contended = page.waitForResponse(r => r.url().endsWith("/fixture-book/pipeline") && r.status() === 503);
  await retry.click();
  await contended;
  await expect(documents.getByRole("status")).toContainText("進捗を自動で確認");
  await expect(retry).toHaveCount(0);
  await page.clock.fastForward(5000);
  await expect(documents).toContainText("構造化済みの根拠 100 / 353件");
  await expect(documents).toContainText("1回あたり最大100件に自動分割");
  await expect(documents).not.toContainText("WORKBOOK_AI_EVIDENCE_LIMIT");
  await expect(retry).toHaveCount(0);
  state = "ready";
  await page.clock.fastForward(360000);
  await expect(documents).toContainText("Excelの根拠353件を5回で処理し、全353件の照合が完了しました。");
  await expect(documents).toContainText("検索投影済み");
  await expect(documents.getByRole("alert")).toHaveCount(0);
  const done = polls;
  await page.clock.fastForward(60000);
  expect(polls).toBe(done);
  expect(writes).toEqual(["POST /api/v1/jobs/old-job/retry"]);
});

test("副業務を原文付きの検索断片として追加し経験月数を重複加算しない", async ({ page }) => {
  await page.goto("/validation.html");
  await page.getByLabel("文書名", { exact: true }).fill("副業務を含む架空プロフィール");
  await page.getByLabel("原本ファイル").setInputFiles(path.resolve("tests/fixtures/secondary-work.docx"));
  const accepted = page.waitForResponse(r => r.url().endsWith("/api/v1/documents") && r.request().method() === "POST");
  await page.getByRole("button", { name: "アップロード", exact: true }).click();
  const { documentId } = await (await accepted).json();
  await expect.poll(async () => {
    await page.getByRole("button", { name: "プロフィールを更新", exact: true }).click();
    return await page.getByTestId(documentId).count();
  }, { timeout: 30000 }).toBe(1);
  await expect(page.getByTestId(documentId).getByLabel("経験の説明")).toHaveCount(1);
  await expect(page.locator(".profiles")).toContainText("日付から算出した経験月数（重複除外）：48");
  await page.getByLabel("検索語", { exact: true }).fill("副業務として次の対応を共同実施した");
  const searchResponse = page.waitForResponse(r => r.url().includes("/api/") && r.request().method() === "POST" && r.url().includes("search"));
  await page.getByRole("button", { name: "相談候補を探す", exact: true }).click();
  const response = await (await searchResponse).json();
  const candidates = (response.primary ?? response).candidates;
  const secondary = candidates.flatMap((candidate: { units: { summary: string; sourceRefs: { text: string }[] }[] }) => candidate.units)
    .find((unit: { summary: string }) => unit.summary.startsWith("副業務として"));
  expect(secondary).toBeDefined();
  expect(secondary.summary).toContain("共同実施した");
  expect(secondary.sourceRefs.some((source: { text: string }) => source.text.includes(secondary.summary))).toBe(true);
  await expect(page.getByRole("region", { name: "相談候補と参考事例" })).toContainText("共同実施した");
});

for (const extension of ["docx", "xlsx"]) {
  test(`${extension}の原文・本人訂正を保ち、mockの案件外文脈を検索経験へ昇格しない`, async ({ page }) => {
    await page.goto("/validation.html");
    await page.getByLabel("文書名", { exact: true }).fill(`プロフィール統合 ${extension}`);
    await page.getByLabel("原本ファイル").setInputFiles(path.resolve(`tests/fixtures/profile.${extension}`));
    const acceptedResponse = page.waitForResponse(r => r.url().endsWith("/api/v1/documents") && r.request().method() === "POST");
    await page.getByRole("button", { name: "アップロード", exact: true }).click();
    const { documentId } = await (await acceptedResponse).json();
    await expect(page.locator(".documents")).toContainText("検索投影済み", { timeout: 30000 });
    await expect(page.locator(".documents")).toContainText("fixture（fake AI）");
    await page.getByRole("button", { name: "プロフィールを更新", exact: true }).click();
    await expect(page.getByTestId(documentId).getByLabel("経験の説明").first()).toBeVisible();
    await expect(page.locator(".profiles")).toContainText(`日付から算出した経験月数（重複除外）：${extension === "xlsx" ? "不明" : "84"}`);
    await page.getByTestId(documentId).getByLabel("経験の説明").first().fill(`本人訂正${extension} ソフトウェア`);
    await page.getByRole("button", { name: "訂正を保存", exact: true }).click();
    await expect(page.locator(".profiles")).toContainText("保存しました");
    await expect.poll(async () => {
      await page.getByRole("button", { name: "プロフィールを更新", exact: true }).click();
      return await page.locator(".profiles").innerText();
    }).toContain("有効版：");
    await page.getByLabel("検索語", { exact: true }).fill(`本人訂正${extension}`);
    await page.getByRole("button", { name: "相談候補を探す", exact: true }).click();
    if (extension === "docx") await expect(page.getByRole("region", { name: "相談候補と参考事例" })).toContainText(`本人訂正${extension}`, { timeout: 15000 });
    else {
      // The canned workbook mock selects context; editing text does not turn it into a project.
      await expect(page.getByRole("region", { name: "相談候補と参考事例" })).not.toContainText(`本人訂正${extension}`);
      await expect(page.locator(".profiles")).toContainText("案件外の原文文脈（自己PR・記入例・補足等）。案件経験や具体技能の検索には公開しません。");
    }
    await page.screenshot({ path: `test-results/profile-${extension}.png`, fullPage: true });
  });
}

test("公開撤回を検索に反映し、明示再公開で復旧する", async ({ page }) => {
  await page.goto("/validation.html");
  await page.getByLabel("文書名", { exact: true }).fill("公開撤回用の架空プロフィール");
  await page.getByLabel("原本ファイル").setInputFiles(path.resolve("tests/fixtures/profile.docx"));
  await page.getByRole("button", { name: "アップロード", exact: true }).click();
  await expect(page.locator(".documents")).toContainText("検索投影済み", { timeout: 20000 });
  await page.getByRole("button", { name: "プロフィールを更新", exact: true }).click();
  const name = await page.getByLabel("表示名", { exact: true }).inputValue();
  await page.getByRole("button", { name: "公開を撤回", exact: true }).click();
  await expect(page.locator(".profiles")).toContainText("公開を撤回しました");
  await page.getByLabel("検索語", { exact: true }).fill("ソフトウェア");
  await page.getByRole("button", { name: "相談候補を探す", exact: true }).click();
  await expect(page.getByRole("region", { name: "相談候補と参考事例" }).getByRole("heading", { name, exact: true })).toHaveCount(0);
  await page.getByRole("button", { name: "再公開する", exact: true }).click();
  await expect(page.locator(".profiles")).toContainText("保存しました");
  await expect.poll(async () => {
    await page.getByRole("button", { name: "プロフィールを更新", exact: true }).click();
    return await page.locator(".profiles").innerText();
  }).toContain("有効版：");
});

test("再公開のACCESS_BUSYだけを同じ冪等キーで再試行し、412は本人確認に戻す", async ({ page }) => {
  let state = "withdrawn", attempts = 0, conflict = false;
  const writes: { key: string | undefined; etag: string | undefined; body: unknown }[] = [];
  await page.route("**/api/v1/upload-context", route => route.fulfill({ json: { personId: "fixture-person", departmentId: "fixture", scopeIds: [], maxBytes: 1000000 } }));
  await page.route("**/api/v1/people/fixture-person/experiences*", route => route.fulfill({ json: { items: [], continuationToken: null } }));
  await page.route("**/api/v1/people/fixture-person", async route => {
    const request = route.request();
    if (request.method() === "PATCH") {
      attempts++;
      writes.push({ key: request.headers()['idempotency-key'], etag: request.headers()['if-match'], body: request.postDataJSON() });
      if (conflict) { await route.fulfill({ status: 412, json: { code: "ETAG_MISMATCH" } }); return; }
      if (attempts <= 2) { await route.fulfill({ status: 503, json: { code: "ACCESS_BUSY", retryable: true } }); return; }
      state = "published";
    }
    await route.fulfill({ headers: { ETag: '"fixture-etag"' }, json: { id: "fixture-person", displayName: "ダミー", available: true, publicationState: state, sourceVersion: 3, activeVersion: state === "published" ? 3 : null, confirmationState: "self_corrected" } });
  });
  await page.goto("/validation.html");
  await page.getByRole("button", { name: "プロフィールを更新", exact: true }).click();
  await expect(page.locator(".profiles")).toContainText("撤回済み");
  await page.getByRole("button", { name: "再公開する", exact: true }).click();
  await expect(page.locator(".profiles")).toContainText("有効版：3");
  expect(attempts).toBe(3);
  expect(writes[0].key).toBeTruthy(); expect(writes[0].etag).toBeTruthy();
  expect(writes[1]).toEqual(writes[0]); expect(writes[2]).toEqual(writes[0]);
  conflict = true;
  await page.getByRole("button", { name: "公開を撤回", exact: true }).click();
  await expect(page.locator(".profiles").getByRole("alert")).toContainText("別の更新があります");
  expect(attempts).toBe(4);
  await expect(page.locator(".profiles")).toContainText("公開状態：公開");
});

for (const boundary of ['logout', 'navigation', 'account'] as const) {
  test(`プロフィールPATCHのACCESS_BUSY再送を${boundary}後に中止する`, async ({ page }) => {
    let attempts = 0;
    if (boundary === 'logout') {
      // Keep the real auth module so its synchronous session abort is exercised.
      // Only MSAL is a fixture; no Entra request or real token is used.
      await page.route('**/*msal-browser*', route => route.fulfill({ contentType: 'application/javascript', body: `
        export class InteractionRequiredAuthError extends Error {}
        export class PublicClientApplication {
          async initialize() {} getAllAccounts() { return [{ homeAccountId: 'fixture' }]; }
          async acquireTokenSilent() { return { accessToken: 'fixture-token' }; }
          async logoutPopup() { throw new Error('fixture popup blocked'); } async clearCache() {}
        }` }));
      await page.route('https://login.microsoftonline.com/**', route => route.abort());
      await page.route('**/api/config', route => route.fulfill({ json: { mode: 'Azure', tenantId: 'fixture-tenant', clientId: 'fixture', scope: 'fixture' } }));
    }
    await page.route('**/api/v1/upload-context', route => route.fulfill({ json: { personId: 'fixture-person', departmentId: 'fixture', scopeIds: [], maxBytes: 1000000 } }));
    await page.route('**/api/v1/people/fixture-person/experiences*', route => route.fulfill({ json: { items: [], continuationToken: null } }));
    await page.route('**/api/v1/people/fixture-person', async route => {
      if (route.request().method() === 'PATCH') {
        attempts++;
        if (boundary === 'logout') expect(route.request().headers().authorization).toBe('Bearer fixture-token');
        return route.fulfill({ status: 503, json: { code: 'ACCESS_BUSY', retryable: true } });
      }
      return route.fulfill({ headers: { ETag: '"fixture-etag"' }, json: { id: 'fixture-person', displayName: 'ダミー', available: true, publicationState: 'withdrawn', sourceVersion: 3, activeVersion: null, confirmationState: 'self_corrected' } });
    });
    await page.goto('/#profile');
    await page.getByRole('button', { name: 'プロフィールを更新', exact: true }).click();
    await expect(page.locator('.profiles')).toContainText('撤回済み');
    await page.clock.install({ time: new Date('2026-10-11T12:00:00Z') });
    await page.clock.pauseAt(new Date('2026-10-11T12:00:01Z'));
    const first = page.waitForResponse(r => r.request().method() === 'PATCH' && r.url().endsWith('/api/v1/people/fixture-person'));
    await page.getByRole('button', { name: '再公開する', exact: true }).click();
    expect((await first).status()).toBe(503);
    if (boundary === 'logout') {
      await page.getByRole('button', { name: 'ログアウト', exact: true }).click();
      await expect(page.getByRole('heading', { name: '接続を終了しました' })).toBeVisible();
    } else if (boundary === 'navigation') {
      await page.getByRole('link', { name: 'ホーム', exact: true }).click();
      await expect(page.locator('.profiles')).toHaveCount(0);
    } else {
      await page.getByLabel('ローカル検証の役割').selectOption('demo-person-02');
      await expect(page.locator('.profiles')).toHaveCount(0);
      await page.getByRole('link', { name: 'マイページを開く', exact: true }).click();
      await expect(page.getByRole('button', { name: 'プロフィールを更新', exact: true })).toBeEnabled();
      await expect(page.getByRole('button', { name: '再公開する', exact: true })).toHaveCount(0);
    }
    // Advance through the entire bounded backoff without wall-clock timing races.
    await page.clock.fastForward(10000);
    await page.evaluate(() => Promise.resolve());
    expect(attempts).toBe(1);
  });
}


test("月精度と継続中・期間確認警告を日精度に見せず表示する", async ({ page }) => {
  await page.route('**/api/v1/upload-context', route => route.fulfill({ json: { personId: 'period-fixture', departmentId: 'fixture', scopeIds: [] } }));
  await page.route('**/api/v1/people/period-fixture', route => route.fulfill({ headers: { ETag: '"period-etag"' }, json: { id: 'period-fixture', displayName: '架空期間', available: true, publicationState: 'published', sourceVersion: 1, activeVersion: 1, confirmationState: 'ai_unconfirmed' } }));
  await page.route('**/api/v1/people/period-fixture/experiences*', route => route.fulfill({ json: { items: [{ id: 'period-1', documentId: 'period-doc', description: '原文を保持', period: { start: '2024-01', end: null, precision: 'month', months: null }, periodEndState: 'ongoing', periodWarnings: ['WORKBOOK_PRECISION_FROM_SOURCE'], confirmationState: 'ai_unconfirmed', correctionState: 'none', evidenceRefs: [{ id: 'date-source' }] }], continuationToken: null } }));
  await page.goto('/#profile');
  await page.getByRole('button', { name: 'プロフィールを更新', exact: true }).click();
  const row=page.getByTestId('period-doc');
  await expect(row.getByLabel('開始月', {exact: true})).toHaveAttribute('type','month');
  await expect(row.getByLabel('終了月（この月を含む）', {exact: true})).toHaveValue('');
  await expect(row).toContainText('継続中（終了日・月数は未確定）');
  await expect(row).toContainText('期間は原文確認が必要：WORKBOOK_PRECISION_FROM_SOURCE');
  await expect(row).toContainText('月数：不明');
});
