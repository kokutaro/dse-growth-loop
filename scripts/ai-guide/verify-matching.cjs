// Bundle the verified UI captures and test the self-contained document before publishing it.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const {pathToFileURL} = require('node:url');
const {createHash} = require('node:crypto');
const {chromium} = require('../../web/node_modules/playwright');

const base = path.resolve(__dirname, '../..');
const docs = path.join(base, 'docs/diagrams');
const stem = 'anonymous-matching';
const out = path.join(base, '.artifacts', stem);
fs.mkdirSync(out, {recursive:true});
const template = path.join(__dirname, stem + '.html');
const captures = path.join(base, 'docs/validation-results/20261228-anonymous-matching');
const file = path.join(out, stem + '.html');
const html = fs.readFileSync(template,'utf8').replace(/\{\{(ladder|blazor|reversal)\}\}/g,
 (_,key)=>fs.readFileSync(path.join(captures,(key==='reversal'?'ranking':key)+'-v2.png')).toString('base64'));
fs.writeFileSync(file,html);
const url = pathToFileURL(file).href;
const errors = [];
const widths = [320, 360, 375, 390, 430, 580, 650, 780, 781, 960, 1024, 1280, 1440, 1920];
const modes = ['light','dark'];
const evidence = [path.basename(file)];
const save = (file) => {evidence.push(path.basename(file));return file;};
const digest = file => createHash('sha256').update(fs.readFileSync(file)).digest('hex');
async function check(page, w) {
 const issues = await page.evaluate(() => {
  const problems = [];
  if(document.documentElement.scrollWidth > innerWidth) problems.push('page');
  for(const element of document.querySelectorAll('button, input, select, nav a, p, .equation > div, .check, .line, .timeline, .panel, .rule dl, .rank-proof>div, .rank-proof span, h1, h2, h3')) {
   const box = element.getBoundingClientRect();
   if(!box.width || !box.height) continue;
   if(box.left < -.5 || box.right > innerWidth+.5 || element.scrollWidth > element.clientWidth + 2)
    problems.push(element.id || element.className || element.nodeName);
   if(element.matches('button,input,select,nav a') && box.height < 43.9) problems.push('target ' + element.id);
  }
  return problems;
 });
 assert.deepEqual(issues, [],'width '+w+' '+issues.join('/'));
}
async function main() {
 const browser = await chromium.launch({channel:'chromium'});
 try{
  for(const mode of modes) {
   const page = await browser.newPage({colorScheme:mode,locale:'ja-JP',reducedMotion:'reduce'});
   page.on('pageerror',e=>errors.push(e.message));
   page.on('request',r=>{if (r.url()!==url && !r.url().startsWith('data:image/png;')) errors.push('unexpected network request');});
   await page.goto(url);
   const set = async (id,value)=>page.locator('#'+id).selectOption(String(value));
   const read = async (selector)=>page.locator(selector).first().textContent();
   const slide = async (n)=>page.locator('#period').fill(String(n));
   for (const w of widths) {
    await page.setViewportSize({width:w,height:w<580?844:900});
    for (const i of [0,1]) {
     await page.evaluate(i=>document.querySelector('[data-example="'+i+'"]').click(),i);
     assert.equal(await read('#total'),i?'82':'86');
     assert.equal(await page.locator('#part').isDisabled(),false);
     assert.equal(await read('#board .score'),i?'90点':'86点');
     await page.evaluate(()=>document.querySelector('details.capture').open=true);
     const capture=page.locator('#examples .capture figure:visible img');
     await capture.evaluate(el=>el.decode());
     assert.equal(await capture.evaluate(el=>el.naturalWidth),358);
     assert.equal(await page.locator('.measured tbody tr').count(),8);
     await check(page,w);
     await page.evaluate(()=>document.querySelector('details.capture').open=false);
     if([390,1440].includes(w)){
      const file = path.join(out,stem+'.'+(i?'blazor':'ladder')+'.'+w+'.'+mode+'.png');
      if(i===0 ? mode==='light' : mode==='dark') save(file);
      await page.screenshot({path:file,fullPage:false});
     }
    }
   }
   await page.locator('#reversal summary').click();
   const rankedCapture = page.locator('#reversal img');
   await rankedCapture.evaluate(el=>el.decode());
   assert.equal(await rankedCapture.evaluate(el=>el.naturalWidth),950);
   assert.match(await read('#reversal'), /1位　82点[\s\S]*2位　66点/);
   for (const width of [320,390,1440]) {
    await page.setViewportSize({width,height:844});
    await check(page,width);
   }
   await page.locator('#reversal summary').click();
   await page.setViewportSize({width:390,height:844});
   await page.locator('[data-example="1"]').click();
   for(const [kind,total] of [[52,82],[44,74],[36,66],[20,24]]) {
    await set('type',kind);
    const a = page.locator('.entry').filter({hasText:'候補 A'});
    assert.equal(await a.locator('.score').textContent(),total+'点');
    assert.equal(await page.locator('#part').isDisabled(),kind===20);
   }
   await page.locator('[data-example="0"]').click();
   await page.locator('nav a[href="#ranking"]').click();
   await page.waitForSelector('nav a[aria-current][href="#ranking"]');
   await set('part',20);
   for(const [months,pts] of [[0,0],[1,4],[2,4],[3,8],[5,8],[6,12],[11,12],[12,16],[23,16],[24,20],[48,20]]){
    await slide(months);
    const a = page.locator('.entry').filter({hasText:'候補 A'});
    assert.equal(await a.locator('.score').textContent(),(80+pts)+'点');
   }
   await set('type',20);
   assert.equal(await page.locator('.entry').last().locator('.score').textContent(),'25点');
   await set('type',0);
   assert.equal(await page.locator('.entry').count(),2);
   await page.locator('#reset').click();
   await set('part',0);
   assert.equal(await page.locator('.entry').last().locator('.score').textContent(),'72点');
   await page.locator('#reset').click();
   await page.screenshot({path:save(path.join(out,stem+'.ranking.390.'+mode+'.png'))});
   for(const id of ['method','checks','examples']){
    await page.locator('nav a[href="#'+id+'"]').click();
    await page.waitForSelector('nav a[aria-current][href="#'+id+'"]');
   }
   if(mode==='light'){
    await page.setViewportSize({width:1440,height:900});
    await page.emulateMedia({media:'print'});
    const pdf=save(path.join(out,stem+'.pdf'));
    await page.pdf({path:pdf,format:'A4',preferCSSPageSize:true,printBackground:true,tagged:true});
    const count=(fs.readFileSync(pdf).toString('latin1').match(/\/Type\s*\/Page\b/g)||[]).length;
    console.log('PDF pages',count);
    assert.equal(count,4);
   }
   await page.close();
  }
  assert.deepEqual(errors,[]);
  const receipt = {templateSha256:digest(template),htmlSha256:digest(file),engine:'Playwright Chromium '+browser.version(),widths,modes,
   samples:['ラダー','Blazor'], checks:['viewport','touch target height','scenario changes','embedded UI captures','8 comparisons','verified two-person ranking','corroboration and score bands','excluded case','navigation','local resources only','4 PDF pages'],
   files:Object.fromEntries(evidence.map(name=>[name,digest(path.join(out,name))]))};
  const receiptFile=save(path.join(out,stem+'.check.json'));
  fs.writeFileSync(receiptFile,JSON.stringify(receipt,null,2)+'\n');
  if(process.argv.includes('--write')) for(const name of evidence)fs.copyFileSync(path.join(out,name),path.join(docs,name));
  console.log('OK',widths.length*modes.length*2,'layouts,',evidence.length,'artifacts');
 } finally { await browser.close(); }
}
main().catch(error=>{console.error(error);process.exitCode=1;});
