const started = Date.now();
const { chromium } = require('playwright-core');
const { PNG } = require('pngjs');
const jsQR = require('jsqr');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const { resolve } = require('node:path');
const artifacts = resolve(__dirname, '../../artifacts');
const remaining = () => Math.max(100, 32500 - (Date.now() - started));
const progress = message => console.log(`Edge ${Date.now() - started} ms ${message}`);
const mobile = { ignoreHTTPSErrors: true, viewport: {width:390,height:844}, isMobile:true, hasTouch:true, deviceScaleFactor:2 };

async function status(page, value) {
  await page.waitForFunction(expected => document.getElementById('status').textContent === expected,
    value, { timeout: Math.min(4500, remaining()) });
}

async function checkControls(page) {
  for (const [width, height] of [[320, 568], [568, 320], [360, 640], [844, 390], [390, 844]]) {
    await page.setViewportSize({width, height});
    const visible = await page.evaluate(() => {
      const rect = document.getElementById('action').getBoundingClientRect();
      return document.documentElement.scrollWidth <= innerWidth && rect.height >= 44 &&
        rect.left >= 0 && rect.right <= innerWidth && rect.top >= 0 && rect.bottom <= innerHeight;
    });
    assert.ok(visible, `phone controls clipped at ${width}x${height}`);
  }
}

(async () => {
  const [image, pairingCode] = fs.readFileSync(0, 'utf8').trim().split(/\r?\n/);
  const png = PNG.sync.read(Buffer.from(image, 'base64'));
  const qr = jsQR(new Uint8ClampedArray(png.data), png.width, png.height);
  assert.ok(qr && /^https:\/\/127\.0\.0\.1:\d+\/#[A-F0-9]{64}$/i.test(qr.data));
  if (pairingCode) assert.match(pairingCode, /^\d{8}$/);
  const address = new URL('/', qr.data);
  const sample = fs.existsSync(resolve(__dirname, 'tone.wav')) ? resolve(__dirname, 'tone.wav')
    : resolve(artifacts, '测试音频/低频/02-正弦纯音-80Hz.wav');
  assert.ok(fs.existsSync(sample));
  const browser = await chromium.launch({
    channel: 'msedge', headless: true, timeout: 6000, args: ['--use-fake-device-for-media-stream', '--use-fake-ui-for-media-stream',
      '--mute-audio', `--use-file-for-fake-audio-capture=${sample}`]
  });
  let context;
  try {
    context = await browser.newContext(mobile);
    progress('started');
    const errors = [];
    const page = await context.newPage();
    page.setDefaultTimeout(4500);
    const uploads = [];
    const requests = [];
    const origins = new Map();
    page.on('pageerror', error => errors.push(error.message));
    page.on('request', request => {
      if (request.method() !== 'POST') return;
      const url = new URL(request.url());
      requests.push({ path: url.pathname, headers: request.headers(), params: url.searchParams });
    });
    page.on('response', response => {
      const path = new URL(response.url()).pathname;
      if (path === '/audio') uploads.push(response.status());
      if (response.request().method() === 'POST' && !origins.has(path)) {
        origins.set(path, response.request().allHeaders());
      }
    });
    await page.goto(pairingCode ? address.href : qr.data);
    assert.equal(new URL(page.url()).hash, '');
    assert.equal(await page.locator('#code').isVisible(), !!pairingCode);
    assert.equal(await page.locator('#action').isDisabled(), !!pairingCode);
    assert.equal(await page.evaluate(() => document.querySelector('meta[name=referrer]').content), 'same-origin');
    await checkControls(page);
    await page.screenshot({path: resolve(artifacts, 'AudioDSP-phone.png'), fullPage:true});
    if (pairingCode) await page.locator('#code').fill(pairingCode);
    await page.reload();
    assert.equal(requests.length, 0);
    if (pairingCode) assert.ok(await page.locator('#code').inputValue() === pairingCode);
    assert.equal(await page.locator('#action').isEnabled(), true);
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
    progress('ready for permission');
    await page.locator('#action').click();
    await status(page, '实时传输中');
    assert.match(await page.locator('#title').textContent(), /正在传输实时音频/);
    await status(page, '测量中');
    assert.match(await page.locator('#title').textContent(), /底噪/);
    assert.equal(await page.locator('#code').inputValue(), '');
    await checkControls(page);
    const blocks = requests.filter(request => request.path === '/live');
    assert.ok(blocks.length >= 12);
    let previous = -1;
    for (const block of blocks) {
      const seq = Number(block.params.get('seq'));
      assert.ok(previous < 0 ? seq === 0 : seq > previous);
      previous = seq;
      assert.equal(block.headers['content-type'], 'application/octet-stream');
    }
    await page.waitForTimeout(600);
    await page.screenshot({path: resolve(artifacts, 'AudioDSP-phone-simulated.png'), fullPage:true});
    while (uploads.length < 3 && remaining() > 2500) await page.waitForTimeout(100);
    assert.deepEqual(uploads, [200,200,200]);
    progress('three uploads complete');
    assert.equal(requests.filter(request => request.path === '/live').length, blocks.length);
    const session = requests.find(request => request.path === '/poll').headers['x-pair'];
    assert.ok(session && session !== requests[0].headers['x-pair']);
    await page.reload();
    await status(page, '已暂停');
    await checkControls(page);
    assert.equal(requests.some(request => request.path === '/resume' || request.path === '/leave'), false);
    const paused = await page.evaluate(async key => {
      const response = await fetch('/poll?peak=0', {
        method: 'POST', headers: { 'X-Pair': key }, mode: 'same-origin', referrerPolicy: 'same-origin',
        redirect: 'error', credentials: 'omit', cache: 'no-store'
      });
      return response.status;
    }, session);
    assert.equal(paused, 409, 'server must be paused before authorization');
    progress('server confirmed pause on reload');
    await page.locator('#action').click();
    await status(page, '已连接');
    assert.equal(requests.filter(request => request.path === '/resume').length, 1);
    assert.equal(requests.filter(request => request.path === '/join').length, 1);
    assert.ok(requests[0].headers['x-pair'] === (pairingCode || new URL(qr.data).hash.slice(1)));
    await page.locator('#action').click();
    await page.waitForTimeout(150);
    assert.equal(requests.at(-1).path, '/leave');
    for (const path of ['/join', '/poll', '/live', '/ready', '/audio', '/resume']) assert.ok(origins.has(path), path);
    for (const [path, headers] of origins) assert.equal((await headers).origin, address.origin, path);
    for (const request of requests) {
      if (request.path !== '/join') assert.ok(request.headers['x-pair'] === session, request.path);
    }
    assert.equal(await page.evaluate(() => sessionStorage.length), 0);
    assert.equal(await page.locator('#action').isDisabled(), true);
    assert.deepEqual(errors, []);
    progress(`PASS ${pairingCode ? 'missing fragment and PIN' : 'QR'}, same-origin POST, live, calibration, pause, resume and leave`);
  } catch (error) {
    console.error(error);
    process.exitCode = 1;
  } finally {
    try {
      await context?.close();
    } finally {
      await browser.close();
    }
  }
  progress('closed');
  assert.ok(Date.now() - started < 35000, 'Edge protocol check exceeded 35 seconds');
})().catch(error => { console.error(error); process.exitCode=1; });
