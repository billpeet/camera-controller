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
  const button=(page,name)=>page.getByRole('button',{name,exact:true});
  browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH, headless:true});
  const desktop=await browser.newPage({viewport:{width:1366,height:850}});
  const phone=await browser.newPage({viewport:{width:390,height:844},hasTouch:true,isMobile:true});
  await pair(desktop,true);
  await pair(phone,false);
  await desktop.reload();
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
  await button(desktop,'Standby').click();
  assert.equal(await phone.evaluate(()=>document.documentElement.scrollWidth),390);
  assert.deepEqual(errors,[]);
  console.log('PASS standby and sign-out');
} finally {
  await browser?.close();
  if (app.exitCode===null) app.kill();
}
