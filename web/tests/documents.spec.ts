import { test, expect } from "@playwright/test";
import path from "node:path";

for (const extension of ["docx", "xlsx"]) {
  test(`${extension}をアップロードして機械抽出結果と出典を確認できる`, async ({ page }) => {
    await page.goto("/validation.html");
    await page.getByLabel("文書名", { exact: true }).fill(`架空資料 ${extension}`);
    await page.getByLabel("原本ファイル").setInputFiles(path.resolve(`../evaluation/documents/tuning.${extension}`));
    await page.getByRole("button", { name: "アップロード", exact: true }).click();
    await expect(page.getByRole("status")).toContainText("機械抽出済み", { timeout: 20000 });
    await expect(page.getByRole("status")).toContainText("AI構造化：");
    await expect(page.getByRole("heading", { name: "出典プレビュー", exact: true })).toBeVisible();
    await expect(page.locator(".evidence-text").first()).not.toBeEmpty();
    const download = page.waitForEvent("download");
    await page.getByRole("button", { name: "原本を取得", exact: true }).click();
    expect((await download).suggestedFilename()).toMatch(new RegExp(`\\.${extension}$`));
    await page.screenshot({ path: `test-results/ingestion-${extension}.png`, fullPage: true });
  });
}
test("偽装Officeファイルは拒否して入力を保持する", async ({ page }) => {
  await page.goto("/validation.html"); await page.getByLabel("文書名", { exact: true }).fill("壊れたダミー");
  await page.getByLabel("原本ファイル").setInputFiles({ name: "bad.docx", mimeType: "application/vnd.openxmlformats-officedocument.wordprocessingml.document", buffer: Buffer.from("invalid") });
  await page.getByRole("button", { name: "アップロード", exact: true }).click();
  await expect(page.getByRole("alert")).toContainText("INVALID_PACKAGE");
  await expect(page.getByLabel("文書名", { exact: true })).toHaveValue("壊れたダミー");
});

test("アップロード時に混雑したら入力を保持し、手動の再送に同じ冪等キーを使う", async ({ page }) => {
  const keys: string[] = [];
  await page.route("**/api/v1/documents", route => {
    keys.push(route.request().headers()["idempotency-key"]);
    if (keys.length === 1) return route.fulfill({ status: 503, json: { code: "ACCESS_BUSY", retryable: true } });
    return route.fulfill({ status: 202, json: { documentId: "accepted-book", jobId: "accepted-job", version: 1 } });
  });
  await page.route("**/api/v1/jobs/accepted-job", route => route.fulfill({ json: { status: "ready" } }));
  await page.route("**/api/v1/documents/accepted-book", route => route.fulfill({ json: { activeVersion: null } }));
  await page.goto("/#profile");
  const documents = page.getByRole("region", { name: "文書を取り込む" });
  const title = documents.getByLabel("文書名", { exact: true });
  const file = documents.getByLabel("原本ファイル", { exact: true });
  const upload = documents.getByRole("button", { name: "アップロード", exact: true });
  await title.fill("架空職歴");
  await file.setInputFiles(path.resolve("tests/fixtures/profile.xlsx"));
  await upload.click();
  await expect(documents.getByRole("alert")).toContainText("少し待ってから「アップロード」を押してください");
  expect(keys).toHaveLength(1);
  expect(keys[0]).toBeTruthy();
  await expect(title).toHaveValue("架空職歴");
  await expect(file).toHaveValue(/profile\.xlsx$/);
  await upload.click();
  await expect(documents).toContainText("文書ID：accepted-book");
  await expect(documents.getByRole("alert")).toHaveCount(0);
  expect(keys).toEqual([keys[0], keys[0]]);
});

test("処理待ちと失敗を区別して手動再実行できる（状態API fixture）", async ({ page }) => {
  let state = "queued";
  await page.route("**/api/v1/documents", route => route.fulfill({ status: 202, json: { documentId: "fixture-doc", jobId: "fixture-job", version: 1 } }));
  await page.route("**/api/v1/documents/fixture-doc", route => route.fulfill({ json: { warnings: [] } }));
  await page.route("**/api/v1/jobs/fixture-job", route => route.fulfill({ headers: { ETag: '"fixture"' }, json: { status: state, lastErrorCode: state === "failed" ? "RETRY_EXHAUSTED" : null } }));
  await page.route("**/api/v1/jobs/fixture-job/retry", async route => { state = "queued"; await route.fulfill({ status: 202, json: { jobId: "fixture-job" } }); });
  await page.goto("/validation.html"); await page.getByLabel("文書名", { exact: true }).fill("状態試験");
  await page.getByLabel("原本ファイル").setInputFiles(path.resolve("../evaluation/documents/tuning.docx"));
  await page.getByRole("button", { name: "アップロード", exact: true }).click();
  await expect(page.getByRole("status")).toContainText("処理待ち");
  state = "failed"; await page.getByRole("button", { name: "進捗を更新", exact: true }).click();
  await expect(page.getByRole("status")).toContainText("失敗");
  await expect(page.getByText("詳細：RETRY_EXHAUSTED")).toBeVisible();
  await page.getByRole("button", { name: "再実行・再通知", exact: true }).click();
  await expect(page.getByRole("status")).toContainText("処理待ち");
});

test("Azureの取込再開・アップロード・再実行はサーバーの本人IDで分離する（認証・API fixture）", async ({ page }) => {
  let person = "account-a";
  const requestedJobs: string[] = [];
  const storageKey = (owner: string) => `dse-upload-job:v2:Azure:fixture-tenant:${owner}`;
  // No Entra or paid service is contacted. Exercise the actual workspace, whose
  // client-side person remains demo-person-01 even when the Azure account changes.
  await page.route("**/src/auth.ts*", route => route.fulfill({ contentType: "application/javascript", body: 'let controller = new AbortController(); export function authSessionSignal() { return controller.signal; } export async function initializeAuth() { controller.abort(); controller = new AbortController(); } export async function getToken() { return "fixture-token"; } export async function endAuth() { controller.abort(); }' }));
  await page.route("**/api/config", route => route.fulfill({ json: { mode: "Azure", tenantId: "fixture-tenant", clientId: "fixture", scope: "fixture" } }));
  await page.route("**/api/v1/workspace/**", route => route.fulfill({ json: { available: false, items: [] } }));
  await page.route("**/api/v1/upload-context", route => route.fulfill({ json: { personId: person, departmentId: "fixture", scopeIds: [], maxBytes: 1000000 } }));
  await page.route("**/api/v1/people/**", route => {
    const path = new URL(route.request().url()).pathname;
    if (path === `/api/v1/people/${person}/experiences`) return route.fulfill({ json: { items: [], continuationToken: null } });
    if (path !== `/api/v1/people/${person}`) return route.fulfill({ status: 404, json: { code: "NOT_FOUND" } });
    return route.fulfill({ headers: { ETag: '"profile"' }, json: {
      id: person, displayName: person, available: true, experienceIds: [], sourceVersion: 1, activeVersion: 1,
    } });
  });
  await page.route("**/api/v1/documents/**", route => route.fulfill({ json: { warnings: [] } }));
  await page.route("**/api/v1/documents", route => route.fulfill({ status: 202, json: { documentId: `doc-${person}-new`, jobId: `job-${person}-new`, version: 1 } }));
  await page.route("**/api/v1/jobs/**", async route => {
    const id = new URL(route.request().url()).pathname.split('/')[4]; requestedJobs.push(id);
    if (route.request().method() === "POST") await route.fulfill({ status: 202, json: { jobId: `job-${person}-retry` } });
    else await route.fulfill({ headers: { ETag: '"fixture"' }, json: { status: "failed", lastErrorCode: "FIXTURE", resultId: null } });
  });
  // The profile page discovers its owner automatically. Seed before the first
  // read, without overwriting the new job when we reload as the other account.
  await page.addInitScript(({ a, b }) => {
    if (sessionStorage.getItem(a)) return;
    sessionStorage.setItem("dse-upload-job", JSON.stringify({ documentId: "legacy-doc", jobId: "legacy-job", version: 1 }));
    sessionStorage.setItem("dse-upload-job:fixture-tenant:demo-person-01", JSON.stringify({ documentId: "shared-doc", jobId: "shared-job", version: 1 }));
    sessionStorage.setItem(a, JSON.stringify({ documentId: "doc-account-a", jobId: "job-account-a", version: 1 }));
    sessionStorage.setItem(b, JSON.stringify({ documentId: "doc-account-b", jobId: "job-account-b", version: 1 }));
  }, { a: storageKey("account-a"), b: storageKey("account-b") });
  await page.goto("/#profile");
  await expect(page.locator(".documents")).toContainText("対象者：account-a");
  await expect(page.locator(".documents")).toContainText("文書ID：doc-account-a ／");
  await page.getByLabel("文書名", { exact: true }).fill("アカウントAのダミー");
  await page.getByLabel("原本ファイル").setInputFiles(path.resolve("../evaluation/documents/tuning.docx"));
  await page.getByRole("button", { name: "アップロード", exact: true }).click();
  await expect(page.locator(".documents")).toContainText("文書ID：doc-account-a-new ／");
  await page.getByRole("button", { name: "再実行・再通知", exact: true }).click();
  await expect.poll(() => page.evaluate(key => JSON.parse(sessionStorage.getItem(key)!).jobId, storageKey("account-a"))).toBe("job-account-a-retry");
  person = "account-b"; requestedJobs.length = 0;
  await page.reload();
  await expect(page.locator(".documents")).toContainText("対象者：account-b");
  await expect(page.locator(".documents")).toContainText("文書ID：doc-account-b ／");
  await expect(page.locator(".documents")).not.toContainText("doc-account-a");
  expect(requestedJobs).toEqual(["job-account-b"]);
  expect(await page.evaluate(() => sessionStorage.getItem("dse-upload-job:fixture-tenant:demo-person-01"))).toBeNull();
  expect(await page.evaluate(key => JSON.parse(sessionStorage.getItem(key)!).jobId, storageKey("account-a"))).toBe("job-account-a-retry");
});

test("AI処理中に進捗を読めない場合も再送せず、Excel構造化の完了まで自動更新する", async ({ page }) => {
  let posts = 0, reads = 0;
  await page.route("**/api/v1/documents", route => {
    posts++;
    return route.fulfill({ status: 202, json: { documentId: "fixture-book", version: 1, jobId: "fixture-job" } });
  });
  await page.route("**/api/v1/jobs/fixture-job", route => route.fulfill({ json: { status: "ready" } }));
  await page.route("**/api/v1/documents/fixture-book", route => route.fulfill({
    json: { id: "fixture-book", sourceVersion: 1, activeVersion: 1, enrichmentJobId: "enrichment", warnings: [] },
  }));
  await page.route("**/api/v1/documents/fixture-book/evidence?*", route => route.fulfill({ json: { items: [] } }));
  await page.route("**/api/v1/documents/fixture-book/pipeline", route => {
    if (++reads === 1) return route.fulfill({ status: 503, json: { code: "ACCESS_BUSY", retryable: true } });
    return route.fulfill({ json: {
      processingMode: "live", sourceVersion: 1, job: { id: "enrichment", status: "ready" },
      runs: [{ id: "fixture-run", operation: "structureWorkbook", status: "succeeded", trace: { evidenceIds: ["cell"] } }],
    } });
  });
  await page.goto("/validation.html");
  await page.getByLabel("文書名", { exact: true }).fill("架空の職歴表");
  await page.getByLabel("原本ファイル").setInputFiles(path.resolve("tests/fixtures/profile.xlsx"));
  await page.getByRole("button", { name: "アップロード", exact: true }).click();
  const documents = page.locator(".documents");
  await expect(documents.getByRole("status")).toContainText("進捗を自動で確認");
  await expect(documents.getByRole("alert")).toHaveCount(0);
  await expect(documents.getByText("再実行・再通知", { exact: true })).toHaveCount(0);
  await expect(documents.getByRole("status")).toContainText("検索投影済み", { timeout: 10000 });
  await documents.getByText("各段階の成否・根拠・モデル版").click();
  await expect(documents).toContainText("Excel構造化：succeeded");
  expect(posts).toBe(1);
  expect(reads).toBe(2);
});
