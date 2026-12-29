import { test, expect, type Page } from '@playwright/test';

// The local E2E host stays in Mock mode. Only the explicit semantic request
// is stubbed, so a navigation or a repeat click can never trigger a paid call.
async function room(page: Page) {
  await page.route('**/api/v1/workspace/capabilities', async route => {
    const response = await route.fetch();
    await route.fulfill({ response, json: { ...await response.json(), candidateSearchModel: 'gpt-6-luna' } });
  });
  await page.goto('/');
  await page.getByRole('link', { name: '課題・相談を投稿する', exact: true }).click();
  await page.getByLabel('課題のタイトル').fill('Blazorの使い方について');
  await page.getByLabel('困っていること・相談したいこと').fill('初めての案件での始め方を相談したい。');
  await page.getByRole('button', { name: '匿名名で投稿する（ローカル）' }).click();
  await page.getByText('匿名で協力を依頼する', { exact: true }).click();
  return page.locator('.room-invite');
}

test('候補へのリンクは小さい画面でもボタンまで開き、押すまで検索を開始しない', async ({ page }) => {
  await page.setViewportSize({ width: 375, height: 610 });
  let searches = 0;
  await page.route('**/api/v1/workspace/challenges/*/candidate-search', async route => {
    searches++;
    await route.fulfill({ json: { mode: 'openai', items: [
      { token: 'awt-' + '3'.repeat(32), aliasLabel: '協力候補1', matchingRoutes: ['technologyList'],
        match: { relevance: 'listed', role: 'unknown', periodBand: 'oneToTwoYears', topic: 'Blazor' } },
    ] } });
  });
  const panel = await room(page);
  const link = page.url() + '/candidates';
  await page.goto(link);
  await page.reload();
  const button = panel.getByRole('button', { name: 'AIで匿名の候補を確認' });
  await expect(button).toBeInViewport({ ratio: 1 });
  expect(searches).toBe(0);
  await button.click();
  await expect(panel.getByRole('article')).toBeInViewport({ ratio: 1 });
  expect(searches).toBe(1);
  await panel.locator('summary').click();
  await expect(button).toBeHidden();
});

test('匿名のAI検索は明示操作だけで実行し、役割・期間と技術のみの候補を区別する', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  let calls = 0, invitations = 0;
  let complete!: () => void;
  const pending = new Promise<void>(resolve => { complete = resolve; });
  page.on('request', req => { if (req.method() === 'POST' && req.url().endsWith('/invitations')) invitations++; });
  await page.route('**/api/v1/workspace/challenges/*/candidate-search', async route => {
    calls++;
    expect(route.request().method()).toEqual('POST');
    expect(route.request().postDataJSON()).toEqual({ useOpenAi: true });
    await pending;
    await route.fulfill({ json: { mode: 'openai', items: [
      { token: 'awt-' + '1'.repeat(32), aliasLabel: '協力候補1', matchingRoutes: ['semanticPractice'],
        match: { relevance: 'direct', role: 'lead', periodBand: 'twoYearsPlus', topic: 'Blazor' } },
      { token: 'awt-' + '2'.repeat(32), aliasLabel: '協力候補2', matchingRoutes: ['technologyList'],
        match: { relevance: 'listed', role: 'unknown', periodBand: 'oneToTwoYears', topic: 'Blazor' } },
    ] } });
  });
  const panel = await room(page);
  await expect(panel).toContainText('gpt-6-luna');
  await expect(panel).toContainText('有料');
  expect(calls).toBe(0);
  await panel.getByRole('button', { name: 'AIで匿名の候補を確認' }).click();
  try {
    await expect(panel.getByRole('status')).toContainText('この画面を開いたまま');
    await expect(panel.getByRole('button', { name: '候補を確認中…' })).toBeDisabled();
    await expect(panel.getByRole('button', { name: '登録語で検索' })).toBeDisabled();
  } finally { complete(); }
  const items = panel.getByRole('article');
  await expect(items).toHaveCount(2);
  await expect(panel.getByRole('status')).not.toContainText('この画面を開いたまま');
  await expect(items.first()).toContainText('主導・指導');
  await expect(items.first()).toContainText('2年以上');
  await expect(items.last()).toContainText('実務での使用は未確認');
  await expect(items.last()).toContainText('1年以上2年未満');
  await expect(items.last()).not.toContainText('担当');
  await expect(panel).not.toContainText('awt-');
  await expect(panel).not.toContainText('点満点');
  expect(await panel.evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true);
  expect(calls).toBe(1);
  expect(invitations).toBe(0);
});

test('実務の推定は確からしさと裏付けを匿名で表示し、スマートフォンでも最初の候補が見える', async ({ page }) => {
  await page.setViewportSize({ width: 375, height: 610 });
  const panel = await room(page);
  await page.route('**/api/v1/workspace/challenges/*/candidate-search', async route => {
    await route.fulfill({ json: { mode: 'openai', items: ['high', 'moderate'].map((confidence, i) => ({
      token: 'awt-' + String(i + 4).repeat(32), aliasLabel: '協力候補' + (i + 1),
      matchingRoutes: ['inferredPractice'],
      match: { relevance: 'inferred', topic: 'Blazor', role: 'contributor', activity: 'implementation',
        periodBand: 'oneToTwoYears', confidence,
        support: i ? ['projectWork'] : ['projectWork', 'acquiredSkill', 'multipleProjects'] },
    })) } });
  });
  await expect(panel).toContainText('習得スキルの抜粋');
  await panel.getByRole('button', { name: 'AIで匿名の候補を確認' }).click();
  const first = panel.getByRole('article').first(), second = panel.getByRole('article').last();
  await expect(first).toBeInViewport({ ratio: 1 });
  await expect(first).toContainText('実務で使った可能性が高い');
  await expect(first).toContainText('案件で実装を担当');
  await expect(first).toContainText('1年以上2年未満');
  await expect(first.getByLabel('推定の根拠')).toContainText('複数の案件');
  await expect(first.getByLabel('推定の根拠')).toContainText('習得スキル');
  await expect(second).toContainText('実務で使った可能性があります');
  await expect(second.getByLabel('推定の根拠')).not.toContainText('習得スキル');
  await expect(panel).not.toContainText('直接関係する実務');
  await expect(panel).not.toContainText('awt-');
  await expect(panel).not.toContainText('点');
  expect(await panel.evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true);
});

test('別のAI処理が終了確認待ちのときは再送せず登録語検索を案内する', async ({ page }) => {
  let attempts = 0;
  await page.route('**/api/v1/workspace/challenges/*/candidate-search', route => {
    attempts++;
    return route.fulfill({ status: 503, json: { code: 'CANDIDATE_AI_BUSY' } });
  });
  const panel = await room(page);
  await panel.getByRole('button', { name: 'AIで匿名の候補を確認' }).click();
  await expect(panel.getByRole('alert')).toContainText('終了の確認待ち');
  await expect(panel.getByRole('status')).toHaveCount(0);
  await expect(panel.getByRole('button', { name: '登録語で検索' })).toBeEnabled();
  await expect(panel.getByRole('article')).toHaveCount(0);
  expect(attempts).toBe(1);
});

test('AI検索の途中失敗では候補を残さず、登録語検索に手動で切り替えられる', async ({ page }) => {
  let paid = 0, lexical = 0;
  await page.route('**/api/v1/workspace/challenges/*/candidate-search', route => {
    paid++;
    return route.fulfill({ status: 503, json: { code: 'CANDIDATE_AI_FAILED' } });
  });
  await page.route('**/api/v1/workspace/challenges/*/candidates', route => {
    lexical++;
    return route.fulfill({ json: { items: [
      { token: 'awt-' + '1'.repeat(32), aliasLabel: '協力候補1', matchingRoutes: ['technologyList'] },
    ] } });
  });
  const panel = await room(page);
  await panel.getByRole('button', { name: 'AIで匿名の候補を確認' }).click();
  await expect(panel.getByRole('alert')).toContainText('AI検索を完了できませんでした');
  await expect(panel.getByRole('article')).toHaveCount(0);
  expect(lexical).toBe(0);
  await panel.getByRole('button', { name: '登録語で検索' }).click();
  await expect(panel.getByRole('status')).toContainText('登録語で検索しました');
  await expect(panel.getByRole('article')).toContainText('実務経験は未確認');
  expect(paid).toBe(1);
  expect(lexical).toBe(1);
});
