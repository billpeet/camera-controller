// No NPM dependencies. Requires a Node version with the WebSocket client.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { once } from 'node:events';
import { setTimeout as delay } from 'node:timers/promises';
import { resolve } from 'node:path';

const token = randomBytes(32).toString('hex');
const port = 52743;
const origin = 'http://127.0.0.1:' + port;
const app = spawn(resolve('artifacts/server-publish/CameraController.Server.exe'), ['--simulate', String(port)], {
  env: { ...process.env, CAMERA_TOKEN: token }, windowsHide: true, stdio: ['ignore', 'inherit', 'inherit']
});
const auth = { Authorization: 'Bearer ' + token };
async function request(path, body, status = 200, headers = auth) {
  const response = await fetch(origin + path, { headers: { ...headers, 'Content-Type': 'application/json' },
    method: body === undefined ? 'GET' : 'POST', body: JSON.stringify(body), signal: AbortSignal.timeout(3000) });
  assert.equal(response.status, status, path);
  return response.status === 200 ? response.json() : undefined;
}
const camera = () => request('/api/camera');
const preview = '/api/camera/preview';
async function openPreview() {
  const response = await fetch(origin + preview, { headers: auth, signal: AbortSignal.timeout(12000) });
  assert.equal(response.status, 200);
  assert.equal(response.headers.get('cache-control'), 'no-store');
  assert.equal(response.headers.get('content-type'), 'multipart/x-mixed-replace; boundary=rally-frame');
  const reader = response.body.getReader();
  let data = Buffer.alloc(0);
  async function more() {
    const {value, done} = await reader.read();
    assert(!done, 'Preview closed early');
    data = Buffer.concat([data, value]);
  }
  return {
    async frame() {
      while (!data.includes('\r\n\r\n')) await more();
      const start = data.indexOf('\r\n\r\n') + 4;
      const header = data.subarray(0, start).toString();
      assert.match(header, /^--rally-frame\r\nContent-Type: image\/jpeg\r\nContent-Length: \d+\r\n\r\n$/);
      const end = start + Number(header.match(/Length: (\d+)/)[1]);
      while (data.length < end + 2) await more();
      const frame = data.subarray(start, end);
      assert.equal(frame.readUInt16BE(), 0xffd8);
      assert.equal(frame.readUInt16BE(frame.length-2), 0xffd9);
      assert.equal(data.subarray(end,end+2).toString(), '\r\n');
      data = data.subarray(end+2);
      return frame;
    },
    cancel: () => reader.cancel(),
    async expectClosed() { while (!(await reader.read()).done) { /* drain in-flight bytes */ } }
  };
}
async function until(check, ms = 2000) {
  const end = Date.now() + ms;
  do {
    if (await check()) return;
    await delay(25);
  } while (Date.now() < end);
  throw Error('Timed out: ' + check);
}

async function connect() {
  const ws = new WebSocket(origin.replace('http:', 'ws:') + '/hubs/camera?access_token=' + token);
  const states = [];
  let next = 0;
  const messages = new Map();
  ws.addEventListener('message', event => {
    for (const part of event.data.split('\x1e').filter(Boolean)) {
      const data = JSON.parse(part);
      if (data.type === 1) states.push(data.arguments[0]);
      else if (data.type === 3) messages.set(data.invocationId, data);
      else if (!data.type) messages.set('handshake', data);
    }
  });
  await once(ws, 'open', { signal: AbortSignal.timeout(3000) });
  const send = message => ws.send(JSON.stringify(message) + '\x1e');
  send({ protocol: 'json', version: 1 });
  await until(() => messages.has('handshake'));
  assert.deepEqual(messages.get('handshake'), {});
  return {
    states, close: () => ws.close(),
    async invoke(target, ...args) {
      const invocationId = String(++next);
      send({ type: 1, invocationId, target, arguments: args });
      await until(() => messages.has(invocationId));
      const response = messages.get(invocationId);
      assert.equal(response.error, undefined);
      return response.result;
    }
  };
}

try {
  await until(async () => {
    if (app.exitCode != null) throw Error('Simulation stopped unexpectedly');
    try { return (await request('/health')).connected; } catch { return false; }
  }, 10000);
  const health = await request('/health');
  assert.equal(health.simulation, true);
  assert.equal(health.updateReady, false);
  await request('/internal/update/prepare', {}, 401, {});
  await request('/internal/update/prepare', {}, 409);
  if (process.argv[2]) assert.equal(health.version, process.argv[2]);
  await request('/health', undefined, 401, {});
  await request('/api/updates', undefined, 401, {});
  await request('/api/updates', {}, 405);
  assert.deepEqual(await request('/api/updates'), {
    installed: health.version, latest: null, checkedUtc: null, quarantined: null, automatic: false, status: 'Simulation'
  });
  await request('/api/pairing-code', {}, 404);
  await request('/api/pair', {code:'123456'}, 401, {Origin:origin});
  await request('/api/pair/start', {}, 401, {});
  await request('/api/pair/start', {}, 403, {Origin:'https://example.org'});
  const challenge = await request('/api/pair/start', {}, 200, {Origin:origin});
  assert.match(challenge.code, /^\d{6}$/);
  assert.match(challenge.ticket, /^[A-F0-9]{64}$/);
  await request('/api/pair/poll', {ticket:challenge.ticket, remember:false}, 202, {Origin:origin});
  await request('/api/pair/poll', {ticket:challenge.code, remember:false}, 410, {Origin:origin});
  await request('/api/camera?access_token=' + token, undefined, 401, {});
  await request('/api/camera/stop', {}, 403, { ...auth, Origin: 'https://example.org' });
  await request('/hubs/camera/negotiate?negotiateVersion=1', {}, 401, {});
  console.log('PASS authentication, browser origin and health');
  const zoom = '/api/zoom';
  await request(zoom, undefined, 401, {});
  await request(zoom, {action:'agenda'}, 401, {});
  await request(zoom, {action:'agenda'}, 403, {...auth, Origin:'https://example.org'});
  await request(zoom, {action:'run'}, 400);
  await request(zoom, {action:'mute'}, 400);
  const home = await request(zoom);
  assert.equal(home.state,'desktop');
  await request(zoom, {action:'startInstant',target:home.session}, 400);
  const agenda = await request(zoom, {action:'agenda'});
  assert.deepEqual(agenda.meetings.map(m=>m.button),['Start','Join']);
  const start = {action:'startScheduled', target:agenda.meetings[0].key};
  await request(zoom, start, 400);
  await request(zoom, {...start,target:home.session,confirm:true}, 409);
  const waiting = await request(zoom, {...start,confirm:true});
  assert.equal(waiting.state,'preview');
  const enter = {action:'confirmStart',target:waiting.session};
  await request(zoom, enter, 400);
  const meeting = await request(zoom, {...enter,confirm:true});
  assert.equal(meeting.state,'meeting');
  assert.equal(meeting.mic,'muted');
  assert.equal(meeting.video,'off');
  const target = meeting.session;
  const act = action => request(zoom, {action,target});
  assert.equal((await act('singing')).profile,'Singing');
  assert.equal((await act('singing')).profile,'Singing');
  assert.equal((await act('readMode')).profile,'Singing');
  assert.equal((await act('speaking')).profile,'Speaking');
  assert.equal((await act('unmute')).mic,'live');
  assert.equal((await act('videoOn')).video,'on');
  assert.equal((await act('mute')).mic,'muted');
  assert.equal((await act('videoOff')).video,'off');
  await request(zoom,{action:'end',target},400);
  const end = {action:'end',target,confirm:true};
  const back = await request(zoom,end);
  assert.equal(back.state,'desktop');
  await request(zoom,{action:'startInstant',target:home.session,confirm:true},409);
  const instant = await request(zoom,{action:'startInstant',target:back.session,confirm:true});
  const freshMeeting = await request(zoom,{...enter,target:instant.session,confirm:true});
  await request(zoom,end,409);
  await request(zoom,{action:'unmute',target},409);
  assert.equal((await request(zoom)).mic,'muted');
  await request(zoom,{...end,target:freshMeeting.session});
  assert.equal((await camera()).active,false);
  console.log('PASS Zoom permissions, agenda, confirmation, media, modes and stale targets');
  await request('/api/camera/nudge', {pan:0, tilt:0}, 400);
  await request('/api/camera/nudge', {pan:2, tilt:0}, 400);
  await request('/api/camera/zoom', {value:99}, 400);
  await request('/api/camera/zoom', {value:401}, 409);
  await request(preview, undefined, 409);
  await request('/api/camera/activate', {});
  await request(preview, undefined, 401, {});
  await request(preview + '?access_token=' + token, undefined, 401, {});
  await request(preview, undefined, 403, { ...auth, Origin: 'https://example.org' });
  const [first, second] = await Promise.all([openPreview(), openPreview()]);
  await first.frame();
  const other = await second.frame();
  await first.cancel();
  assert.notDeepEqual(await second.frame(), other);
  console.log('PASS authenticated MJPEG, two viewers, moving frames and disconnect');
  assert.equal((await camera()).active, true);
  await request('/api/camera/zoom', {value:401});
  await until(async () => (await camera()).position.zoom === 401);
  await request('/api/camera/presets/1/save', {}, 400);
  await request('/api/camera/presets/1/save', {confirmSlot:2}, 400);
  await request('/api/camera/presets/9/recall', {}, 400);
  await request('/api/camera/presets/1/save', {confirmSlot:1});
  await request('/api/camera/home', {});
  await until(async () => (await camera()).position.zoom === 100);
  await request('/api/camera/presets/1/recall', {});
  await until(async () => (await camera()).position.zoom === 401);
  const then = Date.now();
  await request('/api/camera/nudge', {pan:1,tilt:-1});
  assert(Date.now() - then >= 90);
  await until(async () => (await camera()).position.tilt === -1);
  console.log('PASS REST validation, preset confirmation, zoom, home, recall and diagonal pulse');
  const a = await connect();
  const b = await connect();
  assert.equal((await a.invoke('GetState')).connected, true);
  const badOffer = {ufrag:'bad\\r\\n',password:'x'.repeat(25),fingerprint:'00:'.repeat(31)+'00',payload:96};
  assert.equal(await a.invoke('StartPreview', badOffer), null);
  assert.equal((await a.invoke('StartMove', 1, 0)).status, 200);
  assert.equal((await b.invoke('StartMove', 0, 1)).status, 409);
  assert.equal(await b.invoke('KeepAlive'), false);
  await request('/api/camera/home', {}, 409);
  for (let i = 0; i < 4; i++) {
    await delay(125);
    assert.equal(await a.invoke('KeepAlive'), true);
  }
  assert.equal((await camera()).moving, true);
  await until(async () => !(await camera()).moving, 900);
  assert.equal(await a.invoke('KeepAlive'), false);
  assert(b.states.some(s => s.moving));
  console.log('PASS SignalR ownership, broadcast and 500 ms watchdog');
  assert.equal((await a.invoke('StartMove', -1, 1)).status, 200);
  a.close();
  await until(async () => !(await camera()).moving, 400);
  assert.equal((await b.invoke('StartMove', 1, 1)).status, 200);
  await request('/api/camera/stop', {});
  assert.equal((await camera()).moving, false);
  assert.equal((await b.invoke('SavePreset', 1, 0)).status, 400);
  assert.equal((await b.invoke('Release')).status, 200);
  assert.equal((await camera()).active, false);
  assert.equal(await b.invoke('StartPreview', {...badOffer,ufrag:'valid'}), null);
  await second.expectClosed();
  await request(preview, undefined, 409);
  assert.equal((await b.invoke('Activate')).status, 200);
  const fresh = await openPreview();
  await fresh.frame();
  assert.equal((await b.invoke('Release')).status, 200);
  await fresh.expectClosed();
  b.close();
  console.log('PASS immediate disconnect stop, REST override and hub validation');
} finally {
  if (app.exitCode == null) app.kill();
}
