import { chromium } from 'playwright';
import { randomBytes } from 'node:crypto';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createConnection } from 'node:net';
import { setTimeout as sleep } from 'node:timers/promises';
import { resolve } from 'node:path';

const host = 'http://127.0.0.1:52745';
const token = randomBytes(32).toString('hex');
const exe = process.env.CONTROLLER_EXE || resolve('../../artifacts/server-publish/CameraController.Server.exe');
const app = spawn(exe, ['--simulate','52745'], { windowsHide:true, stdio:'inherit', env:{...process.env,CAMERA_TOKEN:token} });
const api = async (path, method = 'GET') => fetch(host + path, {method, headers:{Authorization: 'Bearer '+token}});
const state = async () => (await api('/api/camera')).json();
function approve(code) {
  return new Promise((resolve, reject) => {
    const pipe = createConnection('\\\\.\\pipe\\CameraController.Simulation.52745');
    pipe.once('connect', () => pipe.write(code));
    pipe.once('error', reject);
    pipe.setTimeout(4000, () => pipe.destroy(Error('Approval timeout')));
    pipe.once('data', data => { pipe.destroy(); resolve(data[0]); });
  });
}
async function until(f) {
  for(let n=0;n<80;n++) { if(await f()) return; await sleep(60); }
  throw Error('Timed out: '+f);
}
let browser;
const errors = [];
const button=(page,name)=>page.getByRole('button',{name,exact:true});

async function checkInstall(page) {
  const manifestUrl = await page.locator('link[rel=manifest]').getAttribute('href');
  const response = await fetch(new URL(manifestUrl, host));
  assert.equal(response.status,200);
  assert.match(response.headers.get('content-type'),/^application\/manifest\+json/);
  const manifest = await response.json();
  assert.equal(manifest.display,'standalone');
  assert.equal(manifest.start_url,'/');
  assert.equal(manifest.scope,'/');
  assert.equal(manifest.id,'/');
  const sizes = manifest.icons.filter(i=>!i.purpose || i.purpose==='any').map(i=>i.sizes);
  assert(sizes.includes('192x192') && sizes.includes('512x512'));
  assert(manifest.icons.some(i=>i.purpose==='maskable'));
  const apple = await page.locator('link[rel=apple-touch-icon]').getAttribute('href');
  for (const {src,sizes} of [...manifest.icons,{src:apple,sizes:'180x180'}]) {
    const image = await fetch(new URL(src,host));
    assert.equal(image.headers.get('content-type'),'image/png');
    const png = Buffer.from(await image.arrayBuffer());
    assert.equal(png.subarray(1,4).toString(),'PNG');
    assert.equal(png.readUInt32BE(16)+'x'+png.readUInt32BE(20),sizes);
  }
  await page.waitForFunction(async()=>!!(await navigator.serviceWorker.getRegistration())?.active);
  // Headless Chromium has no OS install dialog. Exercise the one-shot prompt and its fallback.
  await page.evaluate(()=>{
    const event = new Event('beforeinstallprompt',{cancelable:true});
    event.prompt = async()=>{document.body.dataset.prompted='yes'};
    window.dispatchEvent(event);
    if (!event.defaultPrevented) throw Error('Installation offer was not captured');
  });
  await button(page,'Install app').click();
  assert.equal(await page.locator('body').getAttribute('data-prompted'),'yes');
  await button(page,'Install app').click();
  await page.getByRole('dialog',{name:'Install Room Controller'}).waitFor();
  await button(page,'Close').click();
}

async function checkOffline(page) {
  // A second navigation loads the paired app under the newly installed worker.
  await page.reload();
  await button(page,'Activate').waitFor();
  assert(await page.evaluate(()=>!!navigator.serviceWorker.controller));
  await page.context().setOffline(true);
  try {
    assert.equal(await page.evaluate(()=>fetch('/api/zoom').then(()=>true,()=>false)),false);
    const fallback = await page.reload();
    assert(fallback.fromServiceWorker());
    await page.getByText('Room Controller is offline').waitFor();
    assert.deepEqual(await page.evaluate(()=>caches.keys()),[]);
  } finally {
    await page.context().setOffline(false);
  }
  await page.getByRole('link',{name:'Try again'}).click();
  await button(page,'Activate').waitFor();
  await button(page,'Device settings').click();
  await button(page,'Install app').waitFor();
  await page.evaluate(()=>window.dispatchEvent(new Event('appinstalled')));
  await button(page,'Install app').waitFor({state:'hidden'});
  await button(page,'Close').click();
  console.log('PASS manifest, launcher icons, installation, offline launch and paired recovery');
}

async function pair(page, remember) {
  page.setDefaultTimeout(6000);
  page.on('pageerror', e => {console.log(e.message);errors.push(e.message)});
  page.on('console', msg => {if(msg.type()==='error')console.log('Browser:',msg.text())});
  page.on('requestfailed', r=> console.log('Failed:', r.url(), r.failure()));
  await page.goto(host);
  const digits = page.getByLabel('Pairing code');
  await digits.waitFor();
  const code = await digits.textContent();
  assert.match(code,/^\d{6}$/);
  if(remember) {
    await checkInstall(page);
    await page.screenshot({path:'../../artifacts/pair.png'});
    await page.getByRole('checkbox').check();
  }
  assert.equal((await page.request.get(host+'/health')).status(),401);
  assert.equal((await page.request.post(host+'/api/pair/poll',{data:{ticket:code,remember},headers:{Origin:host}})).status(),410);
  assert.equal(await approve(code),1);
  await page.getByRole('button',{name:'Activate'}).waitFor();
  assert.equal(await approve(code),0);
  const cookie=(await page.context().cookies()).find(c=>c.name==='CameraSimulation');
  assert(cookie?.httpOnly);
  assert.equal(cookie.expires > 0,remember);
  assert.equal((await page.request.post(host+'/internal/update/prepare',{headers:{Origin:host}})).status(),401);
  assert.equal((await page.request.post(host+'/api/pair',{data:{code,remember},headers:{Origin:host}})).status(),404);
}

try {
  await until(async()=>{try{return (await api('/health')).ok}catch{return false}});
  assert.equal((await fetch(host+'/health')).status,401);
  browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH, headless:true});
  const desktop=await browser.newPage({viewport:{width:1366,height:850}});
  const phone=await browser.newPage({viewport:{width:390,height:844},hasTouch:true,isMobile:true});
  await phone.addInitScript(()=>Object.defineProperty(navigator,'standalone',{value:true}));
  await pair(desktop,true);
  await checkOffline(desktop);
  await pair(phone,false);
  await button(phone,'Device settings').tap();
  assert.equal(await button(phone,'Install app').count(),0);
  await button(phone,'Close').tap();
  // Exercise the real paired API first, then display representative scheduler reports.
  await button(desktop,'Device settings').click();
  await button(desktop,'Updates').click();
  const dialog = desktop.getByRole('dialog',{name:'Updates'});
  await dialog.getByText('Simulator',{exact:true}).waitFor();
  await dialog.getByText('Off',{exact:true}).waitFor();
  await button(desktop,'Back to device settings').click();
  assert(await button(desktop,'Updates').evaluate(el=>el===document.activeElement));
  await button(desktop,'Close').click();

  for (const [page, mode] of [[desktop,'desktop'],[phone,'phone']]) {
    let report = {installed:'1.2.0',latest:'1.3.0',checkedUtc:'2026-09-12T13:45:00Z',automatic:true,
      status:'WaitingForIdle',quarantined:null};
    await page.route('**/api/updates', route => report ? route.fulfill({json:report}) : route.fulfill({status:503}));
    await button(page,'Device settings').click();
    await button(page,'Updates').click();
    const panel = page.getByRole('dialog',{name:'Updates'});
    await panel.getByText('Waiting for standby').waitFor();
    await panel.getByText('v1.2.0',{exact:true}).waitFor();
    await panel.getByText('v1.3.0',{exact:true}).waitFor();
    assert.equal(await panel.locator('time').getAttribute('datetime'),report.checkedUtc);
    assert(await panel.evaluate(d=>d.scrollWidth<=d.clientWidth && d.scrollHeight<=d.clientHeight));
    await page.screenshot({path:'../../artifacts/updates-'+mode+'.png'});
    report = {...report,status:'RolledBack',quarantined:'1.3.0'};
    await button(page,'Refresh status').click();
    await panel.getByText('Previous version restored').waitFor();
    report = {...report,status:'Current',latest:'1.2.0',quarantined:null};
    await button(page,'Refresh status').click();
    await panel.getByText('Up to date').waitFor();
    report = null;
    await button(page,'Refresh status').click();
    await panel.getByText('Can’t reach the controller').waitFor();
    await page.unroute('**/api/updates');
    await button(page,'Refresh status').click();
    await panel.getByText('Simulator',{exact:true}).waitFor();
    await page.keyboard.press('Escape');
    await panel.waitFor({state:'hidden'});
  }
  assert.equal((await state()).active,false);
  console.log('PASS paired update status, mobile and desktop layout, refresh, rollback and reconnect');
  await button(phone,'Zoom').tap();
  await button(phone,'Load meetings').tap();
  await phone.getByText('Choir rehearsal').waitFor();
  await phone.screenshot({path:'../../artifacts/zoom-agenda.png'});
  await button(phone,'Join').tap();
  await phone.getByText(/cloud recording/).waitFor();
  await button(phone,'Cancel').tap();
  await button(phone,'Start').tap();
  await button(phone,'Start meeting').tap();
  await button(phone,'Continue muted').tap();
  await button(phone.getByRole('dialog'),'Continue muted').tap();
  await phone.getByText('Microphone · Muted').waitFor();
  await button(desktop,'Zoom').click();
  await desktop.getByText('Video · Off').waitFor();
  const mode = (page,name) => page.getByRole('button',{name:new RegExp(name)});
  await mode(phone,'Singing').tap();
  await mode(phone,'Unmute').tap();
  await mode(phone,'Start video').tap();
  await desktop.getByText('Video · On').waitFor();
  assert.equal(await mode(desktop,'Singing').getAttribute('aria-pressed'),'true');
  await desktop.getByText('Microphone · Live').waitFor();
  for (const [page,layout] of [[desktop,'desktop'],[phone,'phone']]) {
    assert(await page.evaluate(()=>document.documentElement.scrollWidth <= innerWidth));
    await page.screenshot({path:'../../artifacts/zoom-'+layout+'.png',fullPage:true});
  }
  await mode(desktop,'Speaking').click();
  await mode(desktop,'Stop video').click();
  await mode(desktop,'Live.*Mute').click();
  await phone.getByText('Microphone · Muted').waitFor();
  await button(phone,'End').tap();
  await button(phone,'Cancel').tap();
  await button(phone,'End').tap();
  await button(desktop,'End').click();
  await button(desktop,'End for everyone').click();
  await phone.getByRole('dialog').waitFor({state:'hidden'});
  await button(phone,'Load meetings').waitFor();
  await button(phone,'Camera').tap();
  let helperState = 'locked';
  await phone.route('**/api/zoom', route => route.fulfill({json:{state:helperState}}));
  await button(phone,'Zoom').tap();
  await phone.getByText('Desktop locked').waitFor();
  helperState = 'disabled';
  await phone.getByText('Zoom controls are off').waitFor();
  await phone.unroute('**/api/zoom');
  assert.equal((await state()).active,false);
  await button(phone,'Camera').tap();
  await desktop.reload();
  console.log('PASS shared Zoom meeting controls, calendar, modes and confirmations');
  await button(desktop,'Activate').waitFor();
  await sleep(250);
  await desktop.screenshot({path:'../../artifacts/standby.png'});
  const standbyHeight = (await desktop.locator('.monitor').boundingBox()).height;
  await button(desktop,'Activate').click();
  await button(phone,'Standby').waitFor();
  const preview = page => page.locator('.monitor.live video.show');
  const waitLive = async page => {
    await preview(page).waitFor({timeout:9000});
    assert.deepEqual(await preview(page).evaluate(v => [v.videoWidth,v.videoHeight]), [640,360]);
    assert.match(await page.locator('.dimensions').textContent(), /WebRTC/);
  };
  await Promise.all([waitLive(desktop), waitLive(phone)]);
  await button(phone,'Zoom').tap();
  await phone.waitForFunction(() => document.querySelector('video').srcObject === null);
  await waitLive(desktop);
  await button(phone,'Camera').tap();
  await waitLive(phone);
  const count = () => preview(phone).evaluate(v => v.getVideoPlaybackQuality().totalVideoFrames);
  const before = await count();
  await until(async () => await count() > before + 5);
  const colour = await preview(phone).evaluate(video => {
    const c = document.createElement('canvas').getContext('2d');
    c.drawImage(video,0,0);
    return [...c.getImageData(120,80,1,1).data];
  });
  assert(colour[0] > 200 && colour[1] > 170 && colour[2] < 130, 'VP8 colour bars');
  assert.equal((await desktop.locator('.monitor').boundingBox()).height,standbyHeight);
  await desktop.screenshot({path:'../../artifacts/remote.png'});
  await phone.screenshot({path:'../../artifacts/mobile.png',fullPage:true});
  assert.equal(await phone.evaluate(()=>document.documentElement.scrollWidth),390);
  await button(phone,'Hide preview').tap();
  await phone.getByText('Preview hidden').waitFor();
  assert.equal(await phone.locator('canvas').evaluate(c=>c.width), 0);
  await waitLive(desktop);
  assert(await phone.locator('video').evaluate(v => v.srcObject === null));
  await phone.evaluate(() => { window.RTCPeerConnection = undefined; });
  let attempts = 0;
  await phone.route('**/api/camera/preview', route => ++attempts === 1 ? route.abort() : route.continue());
  await button(phone,'Show preview').tap();
  await phone.getByText('Reconnecting preview…').waitFor();
  await phone.locator('.monitor.live canvas.show').waitFor();
  assert.match(await phone.locator('.dimensions').textContent(), /MJPEG/);
  assert.equal(attempts,2);
  await waitLive(desktop);
  console.log('PASS two WebRTC viewers, colour bars, local hide, mixed MJPEG fallback and stream recovery');
  await button(phone,'Pan right').tap();
  await until(async()=>(await state()).position.pan===1);
  const up = await button(desktop,'Tilt up').boundingBox();
  await desktop.mouse.move(up.x+up.width/2, up.y+up.height/2);
  await desktop.mouse.down();
  await until(async()=>(await state()).moving);
  await desktop.evaluate(()=>window.dispatchEvent(new Event('blur')));
  await until(async()=>!(await state()).moving);
  await desktop.mouse.up();
  await desktop.keyboard.down('ArrowLeft');
  await until(async()=>(await state()).moving);
  await sleep(700);
  assert.equal((await state()).moving,true);
  await desktop.keyboard.up('ArrowLeft');
  await until(async()=>!(await state()).moving && (await state()).position.pan===0);
  await button(phone,'Zoom in').tap();
  await until(async()=>(await state()).position.zoom>100);
  await button(desktop,'Edit').click();
  await button(desktop,'Edit Preset 1').click();
  await desktop.getByLabel('Preset name').fill('Lectern');
  await button(desktop,'Save name').click();
  await button(phone,'Recall Lectern').waitFor();
  await button(desktop,'Edit Lectern').click();
  await desktop.getByText('Save current camera position…').click();
  await button(desktop,'Overwrite preset').click();
  await button(desktop,'Done').click();
  await button(desktop,'Home').click();
  await until(async()=>(await state()).position.zoom===100);
  await button(phone,'Recall Lectern').tap();
  await until(async()=>(await state()).position.zoom>100);
  console.log('PASS touch, keyboard heartbeat, zoom, shared names, save confirmation, recall and Home');
  await button(desktop,'Standby').click();
  await button(phone,'Activate').waitFor();
  await phone.getByText('Activate to see live video').waitFor();
  assert.equal(await phone.locator('canvas').evaluate(c=>c.width),0);
  await desktop.waitForFunction(() => document.querySelector('video').srcObject === null);
  await button(desktop,'Activate').click();
  await waitLive(desktop);
  await phone.locator('.monitor.live canvas.show').waitFor();
  await button(phone,'Device settings').tap();
  await button(phone,'Unpair this device').tap();
  await button(phone,'Unpair').tap();
  await phone.getByLabel('Pairing code').waitFor();
  assert.equal((await phone.request.get(host+'/health')).status(),401);
  assert.equal((await phone.request.get(host+'/api/camera/preview')).status(),401);
  assert.equal((await phone.request.get(host+'/api/zoom')).status(),401);
  await button(desktop,'Standby').click();
  assert.equal(await phone.evaluate(()=>document.documentElement.scrollWidth),390);
  assert.deepEqual(errors,[]);
  console.log('PASS standby and sign-out');
} finally {
  await browser?.close();
  if (app.exitCode===null) app.kill();
}
