import {chromium} from '../../src/web/node_modules/playwright/index.mjs';
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {generateKeyPairSync, randomBytes, sign} from 'node:crypto';
import {once} from 'node:events';
import {setTimeout as sleep} from 'node:timers/promises';
import {fileURLToPath} from 'node:url';
import {createServer,request} from 'node:http';

import {createConnection} from 'node:net';
import {resolve} from 'node:path';
const cwd = fileURLToPath(new URL('.',import.meta.url));
const port = 52747;
const privateHost='http://127.0.0.1:52746';
const origin = 'http://127.0.0.1:' + port;
const {publicKey,privateKey} = generateKeyPairSync('rsa',{modulusLength:2048});
const jwks = {keys:[{...publicKey.export({format:'jwk'}), kid:'test',alg:'RS256',use:'sig'}]};
const seconds = () => Math.floor(Date.now()/1000);
function jwt(overrides={}) {
  const encode = o=>Buffer.from(JSON.stringify(o)).toString('base64url');
  const body = encode({alg:'RS256',kid:'test'})+'.'+encode({
    iss:'https://local-test.cloudflareaccess.com', aud:['guest-test'], email:'operator@example.test',
    exp:seconds()+90, sub:'operator', ...overrides
  });
  return body+'.'+sign('sha256',Buffer.from(body),privateKey).toString('base64url');
}
const password = randomBytes(24).toString('hex');
const external = process.argv.includes('--cloudflare-turn');
const relay = external ? null : spawn('bin/relay.exe',[],{cwd,windowsHide:true,env:{...process.env,PILOT_LOCAL_PASSWORD:password}});
let app,browser,proxy;
try {
  const addr = relay && (await once(relay.stdout,'data'))[0].toString().trim();
  const relayPort = addr && /^127\.0\.0\.1:(\d+)$/.exec(addr)[1];
  const exe=process.env.CONTROLLER_EXE || resolve(cwd,'../../artifacts/server-publish/CameraController.Server.exe');
  app = spawn(exe,['--simulate','52746'],{
    cwd,windowsHide:true,stdio:'inherit',env:{...process.env,CAMERA_TOKEN:randomBytes(32).toString('hex'),
      GUEST_TEST_PORT:String(port),GUEST_TEST_JWKS:JSON.stringify(jwks),
      ...(external?{GUEST_TURN_ID:process.env.PILOT_TURN_ID,GUEST_TURN_SECRET:process.env.PILOT_TURN_SECRET}:
        {GUEST_TEST_PASSWORD:password,GUEST_TEST_RELAY:relayPort})}
  });
  for(let i=0;i<80;i++) {
    if (app.exitCode!==null) throw Error('Simulator failed to start');
    if (await fetch(origin).catch(()=>null)) break;
    await sleep(100);
  }
  const header = token=>({'Cf-Access-Jwt-Assertion':token});
  async function check(path,headers,expected) {
    const response = await fetch(origin+path,{headers});
    assert.equal(response.status,expected,path+' returned '+response.status);
  }
  await check('/',{},401);
  await check('/',{'Cf-Access-Authenticated-User-Email':'operator@example.test',Authorization:'Bearer '+jwt()},401);
  for (const value of [jwt({exp:seconds()-1}),jwt({nbf:seconds()+60}),jwt({aud:'other'}),jwt({iss:'other'}),
      jwt({email:'other@example.test'}),jwt({sub:''}),jwt()+'x','nonsense']) await check('/',header(value),403);
  await check('/',header(jwt()),403);
  browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH});
  const button=(p,name)=>p.getByRole('button',{name,exact:true});
  async function pair(owner) {
    const p=await browser.newPage();
    p.setDefaultTimeout(10000);
    await p.goto(privateHost);
    const code=await p.getByLabel('Pairing code').textContent();
    const client=createConnection('\\\\.\\pipe\\CameraController.Simulation.52746');
    client.write((owner?'!':'')+code);
    assert.equal((await once(client,'data'))[0][0],1);
    client.end();
    await button(p,'Activate').waitFor();
    return p;
  }
  const ordinary=await pair(false);
  assert.equal((await ordinary.request.get(privateHost+'/api/guests')).status(),403);
  const owner=await pair(true);
  await button(owner,'Device settings').click();
  await button(owner,'Guest access').click();
  await button(owner,'Invite guest').click();
  await owner.getByLabel('Email address').fill('operator@example.test');
  await owner.getByLabel('Role').selectOption({label:'Room operator'});
  await owner.getByLabel('Start instant meetings').check();
  await button(owner,'Save invitation').click();
  await owner.getByText('operator@example.test',{exact:true}).waitFor();
  await check('/',header(jwt()),200);
  await check('/',{...header(jwt()),Origin:'https://other.example.test'},403);
  // A raw WebSocket client must pass the same checks as the HTML page.
  for (const [auth,site,expected] of [[{},origin,401],[header(jwt()),'https://other.example.test',403],
      [header(jwt({email:'other@example.test'})),origin,403]]) {
    await new Promise((resolve,reject)=>{
      const req=request({hostname:'127.0.0.1',port,path:'/hubs/guest',headers:{
        ...auth,Origin:site,Connection:'Upgrade',Upgrade:'websocket',
        'Sec-WebSocket-Key':randomBytes(16).toString('base64'),'Sec-WebSocket-Version':'13'
      }},res=>{res.resume(); if(res.statusCode===expected) resolve(); else reject(Error('Unexpected upgrade status '+res.statusCode));});
      req.on('upgrade',(_,socket)=>{socket.destroy();reject(Error('Unauthorized WebSocket accepted'));});
      req.on('error',reject);
      req.end();
    });
  }
  for (const path of ['/api/zoom','/api/camera/preview','/api/pair/start','/internal','/hubs/camera','/api/guests','/api/updates'])
    await check(path,header(jwt()),404);
  console.log('PASS signed assertion, denied identities, cross-origin and private routes');
  // Model the Access edge inserting a signed assertion on the WebSocket upgrade.
  // Chromium does not send Playwright extra HTTP headers on the upgrade.
  let lifetime=90;
  let guestEmail='operator@example.test';
  proxy=createServer((req,res)=>{
    if (req.headers.host!=='127.0.0.1:'+proxy.address().port) return res.destroy();
    const upstream=request({hostname:'127.0.0.1',port,path:req.url,
      headers:{...header(jwt({email:guestEmail})),host:'127.0.0.1:'+port}},response=>{
      const headers=response.headers;
      headers['content-security-policy']=headers['content-security-policy'].replace(':'+port,':'+proxy.address().port);
      res.writeHead(response.statusCode,headers);
      response.pipe(res);
    });
    upstream.on('error',()=>res.destroy());
    upstream.end();
  });
  proxy.on('upgrade',(req,socket,head)=>{
    if (req.headers.origin!==base || req.url!=='/hubs/guest') return socket.destroy();
    const upstream=request({hostname:'127.0.0.1',port,path:req.url,
      headers:{...req.headers,host:'127.0.0.1:'+port,origin,...header(jwt({exp:seconds()+lifetime,email:guestEmail}))}});
    upstream.on('upgrade',(res,back,first)=>{
      socket.write('HTTP/1.1 101 Switching Protocols\r\n'+Object.entries(res.headers).map(([k,v])=>k+': '+v).join('\r\n')+'\r\n\r\n');
      socket.write(first);back.write(head);
      socket.pipe(back).pipe(socket);
      socket.on('error',()=>back.destroy()); back.on('error',()=>socket.destroy());
      socket.on('close',()=>back.destroy()); back.on('close',()=>socket.destroy());
    });
    upstream.on('response',()=>socket.destroy());
    upstream.on('error',()=>socket.destroy());
    upstream.end();
  });
  proxy.listen(0,'127.0.0.1');
  await once(proxy,'listening');
  const base='http://127.0.0.1:'+proxy.address().port;
  async function open(email) {
    guestEmail=email;
    const page=await browser.newPage({viewport:{width:390,height:840}});
    page.setDefaultTimeout(16000);
    page.on('pageerror',e=>console.log(e.message));
    await page.goto(base);
    await page.locator('.visit').waitFor();
    return page;
  }
  const first=await open('operator@example.test');
  await button(first,'Take control').click();
  await button(first,'Activate').click();
  const second=await open('operator@example.test');
  await button(second,'Controls in use').waitFor();
  assert.equal(await button(first,'Edit').count(),0);
  assert.equal(await button(first,'Standby').count(),0);
  const admin=async(path,body)=>owner.request.post(privateHost+'/api/guests'+path,{
    headers:{Origin:privateHost},...(body?{data:body}:{})
  });
  const invite={email:'viewer@example.test',operator:false,start:new Date(Date.now()-1000).toISOString(),end:null};
  assert.equal((await admin('',{...invite,operator:false,agenda:true})).status(),400);
  assert.equal((await admin('',invite)).status(),204);
  const viewer=await open(invite.email);
  assert.equal(await button(viewer,'Zoom').count(),0);
  assert.equal(await button(viewer,'Take control').count(),0);
  const live=page=>page.waitForFunction(()=>document.querySelector('video')?.getVideoPlaybackQuality().totalVideoFrames>=10 &&
      document.querySelector('.dimensions')?.textContent.includes('TURN'),null,{timeout:28000});
  await Promise.all([first,second,viewer].map(live));
  console.log('PASS private owner pairing, invitation, three TURN streams, viewer and exclusive operator');
  await button(first,'Zoom').click();
  await button(first,'New meeting').click();
  await button(first,'Start meeting').click();
  await button(first,'Continue muted').click();
  await first.getByRole('dialog').getByText('Continue muted',{exact:true}).click();
  await first.getByText(/Microphone · Muted/i).waitFor();
  assert.equal(await button(first,'End').count(),0);
  await button(owner,'Lock guest controls').click();
  await button(first,'Owner locked controls').waitFor();
  await button(owner,'Unlock guest controls').click();
  await button(second,'Take control').click();
  await button(second,'Give up control').waitFor();
  await owner.locator('article').filter({hasText:'operator@example.test'}).getByText('Revoke').click();
  for (const p of [first,second]) await p.getByText('Guest session ended').waitFor();
  await check('/',header(jwt()),403);
  await live(viewer);
  console.log('PASS Zoom, owner override, transfer, revoke and reconnect denial');
  await viewer.route('**/signalr-test.js',route=>route.fulfill({contentType:'text/javascript',
    path:resolve(cwd,'../../src/web/node_modules/@microsoft/signalr/dist/browser/signalr.min.js')}));
  await viewer.addScriptTag({url:base+'/signalr-test.js'});
  const forbidden=await viewer.evaluate(async()=>{
    const {HubConnectionBuilder,HttpTransportType}=window.signalR;
    const hub=new HubConnectionBuilder().withUrl('/hubs/guest',{transport:HttpTransportType.WebSockets,skipNegotiation:true}).build();
    await hub.start();
    try {
      const results=await Promise.allSettled([hub.invoke('Activate'),hub.invoke('Meeting',{action:'status'}),hub.invoke('SavePreset',1,1),
        hub.invoke('Watch',{ufrag:'abcd',password:'a'.repeat(24),payload:96,fingerprint:Array(32).fill('AA').join(':')},'192.168.1.1',5000)]);
      return results.every(r=>r.status==='rejected');
    } finally { await hub.stop(); }
  });
  assert(forbidden);
  assert.equal((await admin('/stop')).status(),204);
  await viewer.getByText('Guest session ended').waitFor();
  await check('/',header(jwt({email:invite.email})),403);
  console.log('PASS raw hub permission enforcement, private address rejection and emergency stop');
  const start=Date.now()+2000;
  assert.equal((await admin('',{...invite,start:new Date(start).toISOString(),end:new Date(start+7000).toISOString()})).status(),204);
  await check('/',header(jwt({email:invite.email})),403);
  await sleep(2200);
  const timed=await open(invite.email);
  await timed.getByText('Guest session ended').waitFor();
  await check('/',header(jwt({email:invite.email})),403);
  console.log('PASS scheduled access and active expiry');
} finally {
  await browser?.close();
  proxy?.close();
  app?.kill();
  relay?.stdin.end();
}
