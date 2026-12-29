import { expect, test, type Page } from '@playwright/test';
import { resolve } from 'node:path';

const personId = 'demo-person-01';
const nextPage = 'fixture+page/2=';
const originalQuote = '使用データベースはポストグレスです。';
const development = 'Dockerを用いて、別の開発者も自分のPCでアプリを起動できるように環境を構築しました。';
const instructions = '右上の「共有」をクリックしてください。';

function skill(evidenceId: string, raw: string, normalizationCandidate: string | null, quote: string,
  state: 'content_only' | 'pending' | 'non_practice' | 'blocked' | 'eligible' = 'content_only') {
  const basis = state === 'eligible' ? 'experience' : state === 'pending' ? 'uncertain' : state === 'non_practice' ? 'not_experience' : 'knowledge';
  return {
    evidenceId, raw, normalizationCandidate, quote, basis, contextPolicy: 'skill-context-v1',
    contentKind: state === 'content_only' ? 'technology_list' : 'skill_statement',
    analysis: {
      version: 'skill-elements-v2', quoteState: state === 'blocked' ? 'invalid_quote' : 'quote_verified',
      semanticSupport: 'unreviewed', experienceState: state, subjectScope: 'person',
      kind: basis === 'knowledge' ? 'knowledge' : 'practice', reason: null, elements: [],
    },
  };
}

function experience(id: string, kind: 'project' | 'context', items: ReturnType<typeof skill>[],
  rejected: ReturnType<typeof skill>[] = []) {
  return {
    id, documentId: 'dummy-workbook', workbookSectionKind: kind,
    description: items.map(s => s.quote).join('\n'),
    period: { start: null, end: null, precision: 'unknown', months: null },
    confirmationState: 'ai_unconfirmed', correctionState: 'none',
    evidenceRefs: items.map(s => ({ id: s.evidenceId })),
    specificSkills: {
      version: 'specific-skills-v2', guardVersion: 'source-integrity-v1', state: 'extracted', items,
      rejectedItems: rejected.map(item => ({ item, reason: 'quote_not_in_source' })),
    },
  };
}

async function mockProfile(page: Page, extra: ReturnType<typeof experience>[] = []) {
  const first = [
    experience('project-one', 'project', [
      skill('cell-1', 'Ｇｉｔ', 'Git', '構成管理ツールはＧｉｔです。'),
      skill('cell-9', 'TypeScript', null, '使用言語はTypeScriptです。'),
      skill('cell-2', 'Scala', null, 'Scalaの利用状況は不明です。', 'pending'),
      skill('cell-3', 'Kotlin', null, 'Kotlinでの開発は未実施です。', 'non_practice'),
    ], [skill('cell-4', 'Redis', null, 'Redisを利用しました。', 'blocked')]),
    experience('example', 'context', [
      skill('cell-5', 'Ruby', null, '記入例の使用言語はRubyです。'),
      skill('cell-12', instructions, 'ファイル共有', instructions, 'eligible'),
      { ...skill('cell-13', '架空検定二級', null, '取得資格は架空検定二級です。', 'non_practice'), basis: 'qualification' },
    ]),
  ];
  const second = [
    ...extra,
    experience('project-two', 'project', [
      skill('cell-6', 'git', 'Git', '別案件のバージョン管理にはgitを使用しました。'),
      skill('cell-7', 'ポストグレス', 'PostgreSQL', originalQuote),
      skill('cell-8', 'Linux', null, '使用OSはLinuxです。'),
      skill('cell-10', 'DB設計', null, 'DB設計を担当しました。', 'eligible'),
      skill('cell-11', development, 'Docker開発環境構築', development, 'eligible'),
      skill('cell-14', 'データの受け渡しに用いる機能の設計から開発と試験まで対応しました。', null,
        'データの受け渡しに用いる機能の設計から開発と試験まで対応しました。', 'eligible'),
    ]),
  ];
  const writes: string[] = [];
  await page.route('**/api/**', route => {
    const request = route.request();
    const { pathname, searchParams } = new URL(request.url());
    if (request.method() !== 'GET') {
      writes.push(request.method() + ' ' + pathname);
      return route.abort();
    }
    if (pathname === '/api/config') return route.fulfill({ json: { mode: 'Demo' } });
    if (pathname === '/api/v1/workspace/capabilities') return route.fulfill({ json: {
      contractVersion: 'anonymous-workspace-v1', available: true, structuredIdentifiersRemoved: true,
      roomLocalAliases: true, opaqueOperationIds: true, freeTextAnonymized: false, legacyApiIsolation: 'operator-or-development',
    } });
    if (pathname === '/api/v1/business-analysis/capabilities') return route.fulfill({ json: { allowed: false } });
    if (pathname === '/api/v1/upload-context') return route.fulfill({ json: {
      personId, departmentId: 'demo-department', scopeIds: ['demo'], maxBytes: 1048576,
    } });
    if (pathname === `/api/v1/people/${personId}`) return route.fulfill({ headers: { ETag: '"profile"' }, json: {
      id: personId, displayName: '架空の相談者', available: true, publicationState: 'published',
      sourceVersion: 1, activeVersion: 1, confirmationState: 'ai_unconfirmed',
      experienceIds: [...first, ...second].map(row => row.id),
    } });
    if (pathname === `/api/v1/people/${personId}/experiences`) {
      const cursor = searchParams.get('continuationToken');
      if (cursor === null) return route.fulfill({ json: { items: first, continuationToken: nextPage } });
      if (cursor === nextPage) return route.fulfill({ json: { items: second, continuationToken: null } });
      return route.fulfill({ status: 400, json: { code: 'INVALID_CURSOR' } });
    }
    return route.fulfill({ json: { items: [], continuationToken: null } });
  });
  return writes;
}

for (const width of [1280, 390]) {
  test(`マイページで登録済みの技術を自動でまとめ、検索して原文を確認できる（幅${width}px）`, async ({ page }) => {
    await page.setViewportSize({ width, height: 844 });
    const writes = await mockProfile(page);
    await page.goto('/#profile');
    const skills = page.getByRole('region', { name: /登録されたスキル/ });
    await expect(skills.getByRole('heading', { name: /登録されたスキル/ })).toBeVisible();
    const database = skills.getByRole('button', { name: /PostgreSQL/ });
    const git = skills.getByRole('button', { name: /Git|Ｇｉｔ/i });
    await expect(skills.getByRole('button', { name: /TypeScript/ })).toBeVisible();
    await expect(database).toBeVisible();
    await expect(skills.getByRole('button', { name: /Linux/ })).toBeVisible();
    await expect(git).toHaveCount(1);
    await expect(git).toBeVisible();
    await expect(git).toContainText('Git');
    await expect(skills.getByRole('button', { name: /Scala|Redis|Ruby|Kotlin/ })).toHaveCount(0);
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);

    const search = skills.getByRole('searchbox', { name: 'スキルを検索' });
    await search.fill('ポストグレス');
    await expect(git).toHaveCount(0);
    await expect(database).toBeVisible();
    await database.click();
    const dialog = page.getByRole('dialog');
    await expect(dialog).toBeVisible();
    await expect(dialog).toContainText(originalQuote);
    expect(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth + 1)).toBe(true);
    await page.keyboard.press('Escape');
    await expect(dialog).toBeHidden();
    await search.fill('ｇｉｔ');
    await expect(git).toHaveCount(1);
    await git.click();
    await expect(dialog).toContainText('記載 2件');
    await expect(dialog).toContainText('構成管理ツールはＧｉｔです。');
    await expect(dialog).toContainText('別案件のバージョン管理にはgitを使用しました。');
    await dialog.getByRole('button', { name: '閉じる' }).click();
    await search.fill('Redis');
    await expect(skills.getByRole('status')).toContainText('一致するスキルはありません');
    await skills.getByRole('button', { name: '検索をクリア' }).click();
    await skills.getByRole('button', { name: /実務経験/ }).click();
    await expect(skills.getByRole('button', { name: /Scala|Redis|Ruby|Kotlin|Linux/ })).toHaveCount(0);
    await expect(skills.getByRole('button', { name: 'DB設計' })).toBeVisible();
    await expect(skills.getByRole('button', { name: /その他|構築しました|対応しました/ })).toHaveCount(0);
    await expect(skills.getByRole('button', { name: 'Docker開発環境構築' })).toBeVisible();
    for (const term of ['Ruby', '共有', 'Scala', 'Kotlin']) {
      await search.fill(term);
      await expect(skills.getByRole('status')).toContainText('一致するスキルはありません');
    }
    await search.fill('検定');
    await expect(skills.getByRole('button', { name: '架空検定二級' })).toBeVisible();
    await search.fill('別の開発者');
    await skills.getByRole('button', { name: 'Docker開発環境構築' }).click();
    await expect(dialog).toContainText(development);
    await dialog.getByRole('button', { name: 'この記載をプロフィールで確認' }).click();
    await expect(page.locator('#experience-project-two')).toBeFocused();
    await expect(page.locator('.specific-skills')).not.toContainText([instructions]);
    await expect(page.locator('#experience-example')).toHaveValue(/共有/);
    expect(writes).toEqual([]);
  });
}

test('句点のない旧原文はスキル名にせず、短い名詞と正規化候補を優先して詳細に原文を残す', async ({ page }) => {
  const sentences = [
    '右上の「共有」をクリック', '名前を入力', '保存ボタンを押す', '項目を選択してください',
    '手順書を作成しました', '案件を確認します', 'テストを実施した', 'ツールを起動する',
  ];
  const raw = '音声の認識処理を開発しました';
  const legacy = experience('legacy', 'project', [
    ...sentences.map((text, i) => skill('legacy-' + i, text, null, text, 'eligible')),
    skill('legacy-label', raw, '音声認識', raw, 'eligible'),
    skill('legacy-noun', '音声入力', '名前を入力してください', '音声入力を担当しました', 'eligible'),
  ]);
  const writes = await mockProfile(page, [legacy]);
  await page.goto('/#profile');
  const skills = page.getByRole('region', { name: '登録されたスキル' });
  await skills.getByRole('button', { name: /実務経験/ }).click();
  await expect(skills.getByRole('button', { name: '音声入力', exact: true })).toBeVisible();
  await expect(skills.getByRole('button', { name: 'DB設計', exact: true })).toBeVisible();
  for (const text of [...sentences, raw, '名前を入力してください']) {
    await expect(skills.getByRole('button', { name: text, exact: true })).toHaveCount(0);
  }
  await skills.getByRole('button', { name: '音声認識', exact: true }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog).toContainText(raw);
  await dialog.getByRole('button', { name: 'この記載をプロフィールで確認' }).click();
  await expect(page.locator('#experience-legacy')).toHaveValue(legacy.description);
  expect(writes).toEqual([]);
});

test('一覧の続きにある技術も、展開前から全件検索できる', async ({ page }) => {
  const projects = Array.from({ length: 4 }, (_, i) => experience('large-' + i, 'project',
    Array.from({ length: 30 }, (_, j) => {
      const name = '架空ツール' + (i * 30 + j + 1);
      return skill('tool-' + i + '-' + j, name, null, '使用ツールは' + name + 'です。');
    })));
  const writes = await mockProfile(page, projects);
  await page.goto('/#profile');
  const skills = page.getByRole('region', { name: '登録されたスキル' });
  const last = skills.getByRole('button', { name: '架空ツール120', exact: true });
  const more = skills.getByRole('button', { name: /さらに表示/ });
  await expect(more).toBeVisible();
  await expect(last).toHaveCount(0);
  await skills.getByRole('searchbox').fill('架空ツール120');
  await expect(last).toBeVisible();
  await skills.getByRole('button', { name: '検索をクリア' }).click();
  await more.click();
  await more.click();
  await expect(more).toHaveCount(0);
  await expect(skills.getByRole('button', { name: /架空ツール/ })).toHaveCount(120);
  expect(writes).toEqual([]);
});

test('職歴の取り込み完了でスキルが自動更新され、編集中は入力を保持する', async ({ page }) => {
  test.setTimeout(60000);
  await page.goto('/#profile');
  const skills = page.getByRole('region', { name: '登録されたスキル' });
  const documents = page.getByRole('region', { name: '文書を取り込む' });
  const openSkills = documents.getByRole('button', { name: '登録されたスキルを見る' });
  await expect(page.locator('.profile-editor')).toBeVisible();
  await expect(skills.getByRole('button', { name: 'C#', exact: true })).toHaveCount(0);
  await page.getByRole('button', { name: '文書を取り込む', exact: true }).click();
  await expect(documents.getByRole('heading', { name: '文書を取り込む' })).toBeFocused();
  async function upload(title: string, file: string) {
    await documents.getByLabel('文書名', { exact: true }).fill(title);
    await documents.getByLabel('原本ファイル').setInputFiles(resolve(import.meta.dirname, 'fixtures', file));
    const accepted = page.waitForResponse(r => r.request().method() === 'POST' && r.url().endsWith('/api/v1/documents'));
    await documents.getByRole('button', { name: 'アップロード', exact: true }).click();
    const { documentId } = await (await accepted).json();
    await expect(documents).toContainText(documentId);
    await expect(openSkills).toBeVisible({ timeout: 24000 });
  }
  await upload('架空の開発職歴', 'specific-skills.docx');
  await openSkills.click();
  await expect(skills.getByRole('heading', { name: '登録されたスキル' })).toBeFocused();
  await expect(skills.getByRole('button', { name: 'C#', exact: true })).toBeVisible();
  await page.locator('.profile-editor > summary').click();
  const name = page.getByLabel('表示名', { exact: true });
  await name.fill('未保存の架空表示名');
  await upload('別の架空職歴', 'profile.xlsx');
  await expect(skills).toContainText('登録資料が更新されました');
  await expect(name).toHaveValue('未保存の架空表示名');
  page.once('dialog', dialog => dialog.dismiss());
  await skills.getByRole('button', { name: 'プロフィールを更新' }).click();
  await expect(name).toHaveValue('未保存の架空表示名');
});
