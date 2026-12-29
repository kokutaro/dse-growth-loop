import { expect, test, type Page } from '@playwright/test';
import { resolve } from 'node:path';

const upload = '/api/v1/upload-context';
const workspace = '/api/v1/workspace/capabilities';

async function profileApi(page: Page, response: (path: string) => 'busy' | 'nonretryable' | 'ok') {
  const busy = new Map<string, number>();
  const completed: string[] = [];
  const writes: string[] = [];
  await page.route('**/api/**', route => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    if (request.method() !== 'GET') {
      writes.push(request.method() + ' ' + path);
      return route.abort();
    }
    if (path === '/api/config') return route.fulfill({ json: { mode: 'Demo' } });
    const state = response(path);
    if (state !== 'ok') {
      busy.set(path, (busy.get(path) ?? 0) + 1);
      return route.fulfill({ status: 503, json: { code: 'ACCESS_BUSY', retryable: state === 'busy' } });
    }
    completed.push(path);
    if (path === '/api/v1/people/demo-person-01') return route.fulfill({ json: {
      id: 'demo-person-01', displayName: '架空の相談者', available: true,
      sourceVersion: 1, activeVersion: 1, confirmationState: 'ai_unconfirmed',
    } });
    if (path === upload) return route.fulfill({ json: {
      personId: 'demo-person-01', departmentId: 'demo-department', scopeIds: ['demo'], maxBytes: 1048576,
    } });
    if (path === workspace) return route.fulfill({ json: {
      contractVersion: 'anonymous-workspace-v1', available: true, structuredIdentifiersRemoved: true,
      roomLocalAliases: true, opaqueOperationIds: true, freeTextAnonymized: false, legacyApiIsolation: 'operator-or-development',
    } });
    if (path === '/api/v1/business-analysis/capabilities') return route.fulfill({ json: { allowed: false } });
    return route.fulfill({ json: { items: [], continuationToken: null } });
  });
  return { busy, completed, writes };
}

test('検証用の技術者をマイページ上部から切り替えると、選んだ人の登録先に変わる', async ({ page }) => {
  await page.setViewportSize({ width: 375, height: 680 });
  const { writes } = await profileApi(page, () => 'ok');
  const demoEngineers = ['機械設計 M01', '機械設計 M02', '電子技術 E01', '電子技術 E02']
    .map((label, i) => ({ personId: 'demo-person-0' + (i + 4), label }));
  await page.route('**/api/config', route => route.fulfill({ json: { mode: 'Demo', demoEngineers } }));
  await page.route('**/api/v1/upload-context', route => route.fulfill({ json: {
    personId: route.request().headers()['x-demo-person'], departmentId: 'demo-department', scopeIds: ['demo'], maxBytes: 1048576,
  } }));
  await page.route(/\/api\/v1\/people\/demo-person-0\d$/, route => {
    const id = route.request().headers()['x-demo-person'];
    expect(route.request().url()).toContain('/people/' + id);
    return route.fulfill({ json: { id, displayName: id, available: true, sourceVersion: 1, activeVersion: 1, confirmationState: 'ai_unconfirmed' } });
  });
  await page.goto('/#profile');
  const selector = page.getByLabel('ローカル検証の役割');
  await expect(selector).toBeInViewport();
  await expect(selector.locator('option')).toHaveCount(7);
  for (const { personId, label } of demoEngineers) {
    await selector.selectOption({ label: label + '（架空）' });
    await expect(page.getByText('対象者：' + personId, { exact: false })).toBeVisible();
    await page.locator('.profile-editor > summary').click();
    await expect(page.getByLabel('表示名', { exact: true })).toHaveValue(personId);
    await expect(page).toHaveURL(/#profile$/);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  }
  expect(writes).toEqual([]);
});

test('マイページの初期読込中は入力を保持し、職歴の最終ページを取得するまでアップロードを送信しない', async ({ page }) => {
  const { writes } = await profileApi(page, () => 'ok');
  let finishWorkspace!: () => void, finishExperiences!: () => void;
  const workspaceReady = new Promise<void>(resolve => { finishWorkspace = resolve; });
  const experiencesReady = new Promise<void>(resolve => { finishExperiences = resolve; });
  await page.route('**/api/v1/workspace/knowledge', async route => {
    await workspaceReady;
    return route.fulfill({ json: { items: [] } });
  });
  await page.route('**/api/v1/people/demo-person-01/experiences?*', async route => {
    const cursor = new URL(route.request().url()).searchParams.get('continuationToken');
    if (!cursor) return route.fulfill({ json: { items: [], continuationToken: 'last' } });
    await experiencesReady;
    return route.fulfill({ json: { items: [], continuationToken: null } });
  });
  const finalPage = page.waitForRequest(r => new URL(r.url()).searchParams.get('continuationToken') === 'last');
  const knowledge = page.waitForRequest('**/api/v1/workspace/knowledge');
  await page.goto('/#profile');
  await Promise.all([finalPage, knowledge]);
  const documents = page.getByRole('region', { name: '文書を取り込む' });
  const submit = documents.getByRole('button', { name: 'アップロード', exact: true });
  const title = documents.getByLabel('文書名', { exact: true });
  await title.fill('読込中の架空職歴');
  await documents.getByLabel('原本ファイル').setInputFiles(resolve(import.meta.dirname, 'fixtures/profile.xlsx'));
  await expect(submit).toBeDisabled();
  finishWorkspace();
  await expect(page.getByRole('button', { name: '最新の状態を読み込む' })).toBeEnabled();
  await expect(submit).toBeDisabled();
  await title.press('Enter');
  finishExperiences();
  await expect(submit).toBeEnabled();
  await expect(title).toHaveValue('読込中の架空職歴');
  await expect(documents.getByLabel('原本ファイル')).toHaveValue(/profile\.xlsx$/);
  expect(writes).toEqual([]);
});

test('マイページ初期表示の混雑が解消すると入力を保持したまま登録先と匿名ワークスペースを読み込む', async ({ page }) => {
  const firstRead = new Map<string, number>();
  const { busy, completed, writes } = await profileApi(page, path => {
    if (path !== upload && path !== workspace) return 'ok';
    const now = performance.now();
    if (!firstRead.has(path)) firstRead.set(path, now);
    return now - firstRead.get(path)! < 1800 ? 'busy' : 'ok';
  });

  await page.goto('/#profile');
  const main = page.getByRole('main');
  const documents = main.getByRole('region', { name: '文書を取り込む' });
  const title = documents.getByLabel('文書名', { exact: true });
  const type = documents.getByLabel('文書種別');
  const file = documents.getByLabel('原本ファイル', { exact: true });
  const submit = documents.getByRole('button', { name: 'アップロード', exact: true });
  await expect(main.getByRole('heading', { name: 'マイページ', exact: true })).toBeVisible();
  await expect(submit).toBeDisabled();
  await title.fill('架空の引き継ぎ事例');
  await type.selectOption('case');
  await file.setInputFiles(resolve(import.meta.dirname, 'fixtures/profile.xlsx'));

  await expect.soft(documents).toContainText('対象者：demo-person-01 ／ 部署：demo-department', { timeout: 10000 });
  await expect(main.getByRole('button', { name: '最新の状態を読み込む' })).toBeEnabled({ timeout: 10000 });
  await expect(main.getByRole('alert')).toHaveCount(0);
  await expect(submit).toBeEnabled();
  await expect(title).toHaveValue('架空の引き継ぎ事例');
  await expect(type).toHaveValue('case');
  await expect(file).toHaveValue(/profile\.xlsx$/);
  for (const path of [upload, workspace]) {
    expect(busy.get(path)).toBeGreaterThan(1);
    expect(completed.filter(url => url === path)).toHaveLength(1);
  }
  expect(completed).toContain('/api/v1/workspace/knowledge');
  expect(writes).toEqual([]);
});

async function openWhileBusy(page: Page) {
  await page.clock.install({ time: new Date('2026-10-11T12:00:00Z') });
  await page.clock.pauseAt(new Date('2026-10-11T12:00:10Z'));
  const first = page.waitForResponse(r => r.url().endsWith(upload) && r.request().method() === 'GET');
  await page.goto('/#profile');
  expect((await first).status()).toBe(503);
}

test('マイページを離れると待機中の登録先の再取得を中止する', async ({ page }) => {
  const { busy } = await profileApi(page, path => path === upload ? 'busy' : 'ok');
  await openWhileBusy(page);
  await expect(page.getByText('登録先を確認しています…')).toBeVisible();
  await page.getByRole('link', { name: 'ホーム', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'ホーム', exact: true })).toBeVisible();
  await expect(page.getByRole('region', { name: '文書を取り込む' })).toHaveCount(0);
  await page.clock.fastForward(65000);
  await page.evaluate(() => Promise.resolve());
  expect(busy.get(upload)).toBe(1);
});

test('登録先が自動再試行不可の場合はすぐエラーを表示し、手動で再確認できる', async ({ page }) => {
  let allow = false;
  const { busy, completed } = await profileApi(page, path => path === upload && !allow ? 'nonretryable' : 'ok');
  await openWhileBusy(page);
  const documents = page.getByRole('region', { name: '文書を取り込む' });
  await expect(documents.getByRole('alert')).toBeVisible();
  await page.clock.fastForward(65000);
  expect(busy.get(upload)).toBe(1);
  allow = true;
  await documents.getByRole('button', { name: '登録先を確認する' }).click();
  await expect(documents).toContainText('対象者：demo-person-01');
  await expect(documents.getByRole('alert')).toHaveCount(0);
  expect(completed.filter(path => path === upload)).toHaveLength(1);
});
