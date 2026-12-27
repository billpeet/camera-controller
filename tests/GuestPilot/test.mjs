import {chromium} from '../../src/web/node_modules/playwright/index.mjs';
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {generateKeyPairSync, randomBytes, sign} from 'node:crypto';
import {once} from 'node:events';
import {setTimeout as sleep} from 'node:timers/promises';
import {fileURLToPath} from 'node:url';
import {createServer,request} from 'node:http';

const cwd = fileURLToPath(new URL('.',import.meta.url));
const port = 52749;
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
  app = spawn('bin/Debug/net11.0-windows10.0.22621.0/win-x64/GuestPilot.exe',[external?'--test-turn':'--test'],{
    cwd, windowsHide:true, stdio:'inherit', env:{...process.env,PILOT_LOCAL_PASSWORD:password,
      PILOT_LOCAL_PORT:relayPort,PILOT_LOCAL_JWKS:JSON.stringify(jwks)}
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
  await check('/',header(jwt()),200);
  await check('/',{...header(jwt()),Origin:'https://other.example.test'},403);
  // A raw WebSocket client must pass the same checks as the HTML page.
  for (const [auth,site,expected] of [[{},origin,401],[header(jwt()),'https://other.example.test',403],
      [header(jwt({email:'other@example.test'})),origin,403]]) {
    await new Promise((resolve,reject)=>{
      const req=request({hostname:'127.0.0.1',port,path:'/pilot',headers:{
        ...auth,Origin:site,Connection:'Upgrade',Upgrade:'websocket',
        'Sec-WebSocket-Key':randomBytes(16).toString('base64'),'Sec-WebSocket-Version':'13'
      }},res=>{res.resume(); if(res.statusCode===expected) resolve(); else reject(Error('Unexpected upgrade status '+res.statusCode));});
      req.on('upgrade',(_,socket)=>{socket.destroy();reject(Error('Unauthorized WebSocket accepted'));});
      req.on('error',reject);
      req.end();
    });
  }
  for (const path of ['/api/zoom','/api/camera/preview','/api/pair/start','/internal','/hubs/camera','/health'])
    await check(path,header(jwt()),404);
  console.log('PASS signed assertion, denied identities, cross-origin and private routes');
  // Model the Access edge inserting a signed assertion on the WebSocket upgrade.
  // Chromium does not send Playwright extra HTTP headers on the upgrade.
  let lifetime=90;
  proxy=createServer((req,res)=>{
    if (req.headers.host!=='127.0.0.1:'+proxy.address().port) return res.destroy();
    const upstream=request({hostname:'127.0.0.1',port,path:req.url,
      headers:{...header(jwt()),host:'127.0.0.1:'+port}},response=>{
      const headers=response.headers;
      headers['content-security-policy']=headers['content-security-policy'].replace(':'+port,':'+proxy.address().port);
      res.writeHead(response.statusCode,headers);
      response.pipe(res);
    });
    upstream.on('error',()=>res.destroy());
    upstream.end();
  });
  proxy.on('upgrade',(req,socket,head)=>{
    if (req.headers.origin!==base || req.url!=='/pilot') return socket.destroy();
    const upstream=request({hostname:'127.0.0.1',port,path:req.url,
      headers:{...req.headers,host:'127.0.0.1:'+port,origin,...header(jwt({exp:seconds()+lifetime}))}});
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
  browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH});
  async function open() {
    const page=await browser.newPage();
    page.on('pageerror',e=>console.log('page error',e.message));
    page.on('console',m=>console.log(m.type(),m.text()));
    page.on('websocket',ws=>ws.on('framereceived',({payload})=>{
      if(String(payload).includes('"error"')) console.log(String(payload).slice(0,160));
    }));
    await page.goto(base);
    await page.locator('#join').click();
    try {
      await page.waitForFunction(()=>document.querySelector('video').getVideoPlaybackQuality().totalVideoFrames>=10 &&
        document.querySelector('[role=status]').textContent.includes('TURN verified'),null,{timeout:18000});
    } catch(e) { throw Error(await page.locator('[role=status]').innerText()+' '+e.message); }
    return page;
  }
  const pages=await Promise.all([open(),sleep(350).then(open),sleep(750).then(open)]);
  console.log('PASS three simultaneous VP8 receivers, relay ↔ relay and at least 10 frames each');
  const first=pages[0];
  const fourth=await browser.newPage();
  await fourth.goto(base);
  await fourth.locator('#join').click();
  await fourth.waitForFunction(()=>!document.querySelector('#join').disabled,null,{timeout:5000});
  assert.equal(await fourth.locator('video').evaluate(v=>v.srcObject),null);
  await fourth.close();
  console.log('PASS fourth connection denied');
  await first.locator('#zoom').click();
  await first.getByText('Unmute simulated mic',{exact:true}).click();
  await first.getByText('Mute simulated mic',{exact:true}).waitFor();
  console.log('PASS simulated Zoom join and microphone command');
  for (const page of pages) await page.locator('#leave').click();
  await sleep(500);
  const rejected=await first.evaluate(async()=>{
    const hub=new signalR.HubConnectionBuilder().withUrl('/pilot',{
      transport:signalR.HttpTransportType.WebSockets,skipNegotiation:true
    }).configureLogging(signalR.LogLevel.None).build();
    await hub.start();
    try {
      await hub.invoke('Begin');
      const offer={ufrag:'abcd',password:'a'.repeat(24),payload:96,fingerprint:Array(32).fill('AA').join(':')};
      await hub.invoke('Watch',offer,'192.168.1.1',5000);
      return false;
    } catch(e) { return e.message.includes('Invalid relay offer'); }
    finally { await hub.stop(); }
  });
  assert(rejected);
  console.log('PASS private address rejected by relay negotiation');
  lifetime=external?16:7;
  const short=await open();
  await short.getByText(/Session ended/).waitFor({timeout:20000});
  assert.equal(await short.locator('video').evaluate(v=>v.srcObject),null);
  console.log('PASS assertion expiry disconnected active stream');
} finally {
  await browser?.close();
  proxy?.close();
  app?.kill();
  relay?.stdin.end();
}
