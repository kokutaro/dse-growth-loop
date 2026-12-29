// Run after scripts/render_ai_guide.py. Uses the project's existing Playwright install.
const assert = require('node:assert/strict');
const { createHash } = require('node:crypto');
const { mkdirSync, readFileSync, writeFileSync, copyFileSync, existsSync } = require('node:fs');
const path = require('node:path');
const { pathToFileURL } = require('node:url');
const { chromium } = require('../../web/node_modules/playwright');

const root = path.resolve(__dirname, '../..');
const doc = path.join(root, 'docs/diagrams');
const build = path.join(root, '.artifacts/ai-guide');
const filename = path.join(doc, 'ai-guide.html');
const url = pathToFileURL(filename).href;
const json = JSON.parse(readFileSync(path.join(doc,'ai-guide.json'), 'utf8'));
const hash = file => createHash('sha256').update(readFileSync(file)).digest('hex');
const sizes = [[320, 740], [375, 812], [390, 844], [430, 932], [700, 960], [768, 1024],
  [920, 960], [921, 960], [1024, 768], [1151, 900], [1280, 800], [1440, 900], [1600, 1000], [1920, 1080], [2048, 1320]];
const pages = ['map', 'example', 'roles', 'storage', 'history', 'steps'];
const errors = [];
mkdirSync(build, { recursive: true });

async function tab(page, name) {
  await page.evaluate(name => { location.hash = name; }, name);
  await page.waitForFunction(name => document.querySelector('nav [aria-current]').hash === '#' + name, name);
}

async function interact(page) {
  const visible = page.locator('.step:visible');
  const readIds = () => visible.evaluateAll(items => items.map(item => item.id).map(k => k.slice(5)));
  assert.equal(await page.locator('[data-path]').count(), json.overview.length + json.roles.length);
  for (const item of [...json.overview, ...json.roles]) {
    await tab(page, item.key ? 'map' : 'roles');
    const hash = (item.key ? 'path-' + item.key : 'who-' + item.id);
    await page.locator('[data-path="' + hash + '"]').click();
    await page.waitForFunction(n => document.querySelectorAll('#chain button').length === n, item.flow.length);
    assert.deepEqual(await page.locator('#chain button').evaluateAll(
      els => els.map(e => e.textContent.slice(3))), item.flow.map(k => json.routes.find(r => r.id === k).title));
    assert.deepEqual((await readIds()).sort(), [...item.flow].sort());
    const order = await visible.evaluateAll(els => els.sort((a,b) => a.offsetTop - b.offsetTop).map(e => e.id.slice(5)));
    assert.deepEqual(order, item.flow);
    await page.locator('#chain button').last().click();
    assert.equal(await page.evaluate(() => document.activeElement.id), 'step-' + item.flow.at(-1));
    await page.locator('#clear').click();
    await page.waitForFunction(n => document.querySelectorAll('.step:not([hidden])').length === n, json.routes.length);
  }
  for (const item of json.groups) {
    await page.locator('#group').selectOption(item.id);
    assert.deepEqual(await readIds(), json.routes.filter(r => r.group === item.id).map(r => r.id));
  }
  await page.locator('#clear').click();
  for (const mode of ['ai','local']) {
    await page.locator('#mode').selectOption(mode);
    assert.deepEqual(await readIds(), json.routes.filter(r => !!r.prompts.length === (mode === 'ai')).map(r => r.id));
  }
  await page.locator('#clear').click();
  await page.locator('#filter').fill('ＢＬＡＺＯＲ　ラダー');
  assert.deepEqual(await readIds(), ['invite']);
  await page.locator('#filter').fill('search-rerank-v3');
  assert.ok((await readIds()).includes('rerank'));
  await page.locator('#filter').fill('not-a-match-123');
  assert.equal(await visible.count(), 0);
  assert.ok(await page.locator('#empty').isVisible());
  await page.locator('#clear').click();
  await tab(page, 'example');
  await page.locator('.stage').last().click();
  await page.waitForFunction(() => !document.querySelector('#steps').hidden);
  assert.deepEqual(await readIds(), ['skills']);
  await page.goBack();
  await page.waitForFunction(() => !document.querySelector('#example').hidden);
  await page.locator('#theme').click();
  assert.equal(await page.locator('html').getAttribute('data-theme'), 'dark');
  await page.locator('#theme').click();
  assert.equal(await page.locator('html').getAttribute('data-theme'), 'light');
  await page.locator('nav a[href="#map"]').focus();
  await page.keyboard.press('Enter');
  await page.waitForFunction(() => !document.querySelector('#map').hidden);
}

async function layout(page) {
  const screenshots = [];
  for (const colorScheme of ['light', 'dark']) {
    await page.emulateMedia({colorScheme});
    await page.reload();
    await page.waitForFunction(s => document.documentElement.dataset.theme === s, colorScheme);
    for (const [width, height] of sizes) {
      await page.setViewportSize({width, height});
      for (const name of pages) {
        await tab(page, name);
        const bad = await page.evaluate(() => {
          const seen = [...document.querySelectorAll('html, body, nav, .page:not([hidden]), .page:not([hidden]) *')];
          return seen.filter(n => n.clientWidth && n.tagName !== 'INPUT' && n.scrollWidth > n.clientWidth + 2)
            .map(n => [n.tagName,n.className.toString().slice(0,40),n.scrollWidth-n.clientWidth]).slice(0,4);
        });
        if (bad.length) errors.push({colorScheme,width,name,bad});
        if ((width === 1440 || width === 390) && ['map','example'].includes(name)) {
          const label = 'ai-guide.' + name + '.' + width + '.' + colorScheme + '.png';
          await page.screenshot({ path: path.join(build, label), fullPage:true });
          screenshots.push(label);
        }
        if ([1440,390].includes(width) && name !== 'steps') {
          await page.screenshot({ path: path.join(build,name+'-'+width+'-'+colorScheme+'.png'), fullPage:true });
        }
      }
    }
  }
  return screenshots;
}

async function print(browser) {
  // Static document with no JS. All pages print, even after the interactive guide is filtered.
  const page = await browser.newPage({javaScriptEnabled:false,offline:true,viewport:{width:710,height:1028}});
  await page.goto(url);
  const links = await page.locator('a').evaluateAll(nodes => nodes.map(n => n.getAttribute('href')));
  for (const link of links) {
    if (link.startsWith('#')) assert.equal(await page.locator(link).count(), 1, link);
    else {
      const [file, anchor] = link.split('#');
      const target = path.resolve(doc, file);
      assert.ok(existsSync(target), 'missing ' + link);
      if (anchor) {
        const linkedPage = await browser.newPage({javaScriptEnabled: false, offline: true});
        try {
          await linkedPage.goto(pathToFileURL(target).href);
          assert.equal(await linkedPage.locator('#' + anchor).count(), 1, link);
        } finally {
          await linkedPage.close();
        }
      }
    }
  }
  await page.emulateMedia({media:'print'});
  const heights = await page.evaluate(() => [...document.querySelectorAll('.page:not(#steps),.sheet')].map(p => p.offsetHeight));
  console.log('Print blocks in CSS pixels', heights);
  // Avoid computer-specific absolute file links in the shared PDF.
  await page.evaluate(() => {
    for (const a of document.querySelectorAll('a:not([href^="#"])')) a.removeAttribute('href');
  });
  const pdf = await page.pdf({path:path.join(build,'ai-guide.pdf'),printBackground:true,preferCSSPageSize:true,
    tagged:true,outline:true,displayHeaderFooter:true,headerTemplate:'<div></div>',
    footerTemplate:'<div style="display:flex;justify-content:space-between;width:100%;font-size:9px;margin:0 11mm;color:#526780"><span>DSE Growth Loop　/　AIとデータの流れ　·　'+json.asOf+'</span><span><span class="pageNumber"></span> / <span class="totalPages"></span></span></div>'});
  const count = pdf.toString('latin1').match(/\/Type\s*\/Page\b/g)?.length;
  if (count !== heights.length) errors.push({pdfCount:count,expected:heights.length});
  await page.close();
  return {count, links:links.length};
}

(async () => {
  const browser = await chromium.launch({channel:'chromium'});
  try {
    const page = await browser.newPage({offline:true, colorScheme:'light'});
    page.on('pageerror', error => errors.push(error.message));
    page.on('request', request => {
      if (!request.url().startsWith('file:')) errors.push('External request ' + request.url());
    });
    await page.goto(url);
    await page.waitForSelector('html.js');
    for (const width of [1440, 390]) {
      await page.setViewportSize({width,height:880});
      await interact(page);
    }
    const shots = await layout(page);
    const {count, links} = await print(browser);
    console.log('Checks', sizes.length*2*pages.length, 'views. PDF', count, 'pages.', links, 'links.');
    assert.deepEqual(errors, []);
    const files = [...shots,'ai-guide.pdf'];
    const receipt = {browser:browser.version(),widths:sizes,schemes:['light','dark'],pages,
      workflows:json.overview.length,roles:json.roles.length,steps:json.routes.length,checkedLinks:links,
      pdfPages:count, specification:hash(path.join(doc,'ai-guide.json')), html:hash(filename),
      files:Object.fromEntries(files.map(name => [name,hash(path.join(build,name))]))};
    writeFileSync(path.join(build,'ai-guide.check.json'),JSON.stringify(receipt,null,2)+'\n');
    if (process.argv.includes('--write')) {
      for(const name of [...files,'ai-guide.check.json']) copyFileSync(path.join(build,name),path.join(doc,name));
    }
  } finally {await browser.close();}
})().catch(err => {console.error(err); process.exitCode = 1;});
