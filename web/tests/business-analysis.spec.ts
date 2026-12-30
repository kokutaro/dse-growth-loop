import { test, expect } from '@playwright/test';

test('OpenAI の送信と課金を事前に案内し、利用制限時には再送しない', async ({ page }) => {
  let submitted = 0;
  await page.route('**/api/v1/business-analysis/capabilities', async route => {
    const capabilities = await (await route.fetch()).json();
    await route.fulfill({ json: { ...capabilities, mode: 'live', configVersion: 'business-analysis-live-v1', enabled: true } });
  });
  await page.route('**/api/v1/business-analysis', async route => {
    submitted++;
    const request = route.request().postDataJSON();
    expect(request.configVersion).toBe('business-analysis-live-v1');
    await route.fulfill({ json: {
      runId: request.runId, status: 'partial_failure', processingMode: 'live', sourceCount: 3,
      groups: [], exclusions: [{ reason: 'RateLimited' }], etag: '"fixture"',
    } });
  });
  await page.goto('/#profile');
  await page.getByText('許可済み課題の分析', { exact: true }).click();
  await expect(page.getByText(/OpenAI API に送信し、利用料が発生します/)).toBeVisible();
  expect(submitted).toBe(0);
  await page.getByRole('button', { name: '今すぐ分析', exact: true }).click();
  await expect(page.getByText(/OpenAI API の利用制限に達しました/)).toBeVisible();
  expect(submitted).toBe(1);
});

test('許可済みダミー課題を手動分析し、人の判断を保存する', async ({ page, request }) => {
  await page.goto('/#profile');
  await page.getByText('許可済み課題の分析（ローカル検証）', { exact: true }).click();
  await page.getByRole('button', { name: '今すぐ分析（ローカル）' }).click();
  await expect(page.getByRole('heading', { name: '共通課題の候補' })).toBeVisible();
  await expect(page.getByText('独立した課題：3 件', { exact: false })).toBeVisible();
  await expect(page.getByText('申告工数：12 時間', { exact: false })).toBeVisible();
  await page.getByRole('button', { name: '候補1の公開要約1を確認', exact: true }).click();
  await expect(page.getByRole('region', { name: '候補1の公開要約1を確認の本文', exact: true })).toContainText('架空の星灯台点検');
  await page.getByLabel('事業仮説の判断').selectOption('investigating');
  await expect(page.getByLabel('事業仮説の判断')).toHaveValue('investigating');
  await page.getByRole('button', { name: '許可と最新の結果を確認' }).click();
  await expect(page.getByLabel('事業仮説の判断')).toHaveValue('investigating');
  const denied = await request.post('/api/v1/business-analysis', { headers: { 'X-Demo-Person': 'demo-person-02', 'Idempotency-Key': 'analysis-unauthorized' }, data: { runId: 'analysis-unauthorized', cutoff: new Date().toISOString(), configVersion: 'business-analysis-demo-v1' } });
  expect(denied.status()).toBe(403);
});

test('分析後に許可確認が失敗すると候補と集計を閉じる', async ({ page }) => {
  await page.goto('/#profile');
  await page.getByText('許可済み課題の分析（ローカル検証）', { exact: true }).click();
  await page.getByRole('button', { name: '今すぐ分析（ローカル）' }).click();
  await expect(page.getByRole('heading', { name: '共通課題の候補' })).toBeVisible();
  await page.route('**/api/v1/business-analysis/*', route => route.fulfill({ status: 503, json: { code: 'DEPENDENCY_UNAVAILABLE' } }));
  await page.getByRole('button', { name: '許可と最新の結果を確認' }).click();
  await expect(page.getByRole('heading', { name: '共通課題の候補' })).not.toBeVisible();
  await expect(page.getByText('独立した課題：3 件', { exact: false })).not.toBeVisible();
  await expect(page.getByRole('alert')).toBeVisible();
});

for (const committed of [true, false]) {
  test(`分析の応答が失われても画面移動と再読み込み後に同じ要求を確認する (${committed ? '保存済み' : '未保存'})`, async ({ page }) => {
    const bodies: string[] = [], keys: string[] = [];
    await page.route('**/api/v1/business-analysis', async route => {
      if (route.request().method() !== 'POST') return route.continue();
      bodies.push(route.request().postData()!);
      keys.push(route.request().headers()['idempotency-key']);
      if (bodies.length === 1) {
        if (committed) { const response = await route.fetch(); expect(response.status()).toBe(200); }
        return route.abort('failed');
      }
      await route.continue();
    });
    await page.goto('/#profile');
    await page.getByText('許可済み課題の分析（ローカル検証）', { exact: true }).click();
    await page.getByRole('button', { name: '今すぐ分析（ローカル）' }).click();
    await expect(page.getByRole('alert')).toBeVisible();
    // Finish the initial source/capability reads before intentionally navigating.
    // Cancelling an owned server fence tests unknown-result recovery, not this saved-request case.
    await page.waitForLoadState('networkidle');
    await page.getByRole('link', { name: 'ホーム', exact: true }).first().click();
    await page.goto('/#profile');
    await page.route('**/api/v1/business-analysis/capabilities', async route => {
      const response = await route.fetch(); const value = await response.json();
      await route.fulfill({ json: { ...value, enabled: false, reason: 'AI_BUDGET_STOPPED' } });
    });
    await page.waitForLoadState('networkidle');await page.reload();
    await page.getByText('許可済み課題の分析（ローカル検証）', { exact: true }).click();
    await page.getByRole('button', { name: '同じ分析の結果を確認する', exact: true }).click();
    expect(bodies).toHaveLength(1); // A stopped executor permits GET confirmation, never POST.
    if (!committed) {
      await expect(page.getByRole('alert')).toBeVisible();
      expect(bodies).toHaveLength(1);
      await page.unroute('**/api/v1/business-analysis/capabilities'); await page.reload();
      await page.getByText('許可済み課題の分析（ローカル検証）', { exact: true }).click();
      await page.getByRole('button', { name: '同じ分析の結果を確認する', exact: true }).click();
    }
    await expect(page.getByRole('heading', { name: '共通課題の候補' })).toBeVisible();
    expect(bodies).toHaveLength(committed ? 1 : 2);
    expect(keys.every(key => key === JSON.parse(bodies[0]).runId)).toBe(true);
    expect(bodies.every(body => body === bodies[0])).toBe(true);
    expect(await page.evaluate(() => Object.keys(sessionStorage).filter(key => key.startsWith('dse-business-analysis-request:')).length)).toBe(0);
  });
}

for (const invalid of ['stale-config', 'future-clock']) test(`${invalid}: 未受理の分析要求は同じIDをサーバーの日時・現在の設定で手動再確認する`, async ({ page }) => {
  if (invalid === 'future-clock') await page.clock.setSystemTime(new Date(Date.now() + 86400000));
  let first = true; const bodies: { runId: string; cutoff: string; configVersion: string }[] = [], keys: string[] = [], statuses: number[] = [];
  await page.route('**/api/v1/business-analysis/capabilities', async route => {
    const response = await route.fetch(), value = await response.json();
    if (first && invalid === 'stale-config') { first = false; value.configVersion = 'obsolete-fixture-config'; }
    await route.fulfill({ json: value });
  });
  await page.route('**/api/v1/business-analysis', async route => {
    if (route.request().method() !== 'POST') return route.continue();
    bodies.push(route.request().postDataJSON()); keys.push(route.request().headers()['idempotency-key']);
    const response = await route.fetch(); statuses.push(response.status()); await route.fulfill({ response });
  });
  await page.goto('/#profile'); await page.getByText('許可済み課題の分析（ローカル検証）', { exact: true }).click();
  await page.getByRole('button', { name: '今すぐ分析（ローカル）' }).click();
  await expect(page.getByRole('alert')).toContainText('同じ分析IDを現在の日時・設定で再確認できます');
  expect(statuses).toEqual([400]);
  await page.getByRole('button', { name: '同じ分析の結果を確認する', exact: true }).click();
  await expect(page.getByRole('heading', { name: '共通課題の候補' })).toBeVisible();
  expect(statuses).toEqual([400,200]); expect(new Set(keys).size).toBe(1); expect(new Set(bodies.map(body => body.runId)).size).toBe(1);
  expect(bodies[0].configVersion).toBe(invalid === 'stale-config' ? 'obsolete-fixture-config' : 'business-analysis-demo-v1');
  expect(bodies[1].configVersion).toBe('business-analysis-demo-v1'); expect(Date.parse(bodies[1].cutoff)).toBeLessThanOrEqual(Date.now() + 5000);
});
