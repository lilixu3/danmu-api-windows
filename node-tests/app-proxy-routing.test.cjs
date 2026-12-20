'use strict';
const test=require('node:test');
const assert=require('node:assert/strict');
const http=require('node:http');
const net=require('node:net');
const zlib=require('node:zlib');
const fs=require('node:fs');
const os=require('node:os');
const path=require('node:path');
const {once}=require('node:events');
const {AsyncLocalStorage}=require('node:async_hooks');
const routing=require('../runtime/node-host/app-proxy-routing.js');
const {installBridge}=require('../runtime/node-host/app-outbound-bridge.js');
async function read(socket,size){for(;;){const data=socket.read(size);if(data)return data;if(socket.destroyed||socket.readableEnded)throw new Error('closed');await once(socket,'readable');}}
async function listen(server){server.listen(0,'127.0.0.1');await once(server,'listening');return server.address().port;}
async function fixture(type,action,{reject=false,slow=false}={}) {
 const sockets=new Set(),seen=[],tunnels=[];
 const origin=http.createServer((req,res)=>{
  res.setHeader('X-Danmu-Outbound-Token','origin-spoof');
  const chunks=[];req.on('data',c=>chunks.push(c));req.on('end',()=>{
   seen.push({host:req.headers.host,path:req.url,method:req.method,headers:req.headers,body:Buffer.concat(chunks).toString()});
   if(req.url==='/redirect'){res.writeHead(302,{location:'http://other.test/final'});res.end();return;}
   if(req.url==='/redirect307'){res.writeHead(307,{location:'http://other.test/final'});res.end();return;}
   if(req.url==='/slow'){res.writeHead(200);res.write('start');return;}
   const data=Buffer.from(JSON.stringify(seen.at(-1)));
   res.setHeader('set-cookie',['one=1','two=2']);
   if(req.url==='/gzip'){res.setHeader('content-encoding','gzip');res.end(zlib.gzipSync(data));}else res.end(data);
  });
 });
 const originPort=await listen(origin);
 function track(s){sockets.add(s);s.on('error',()=>{});s.once('close',()=>sockets.delete(s));return s;}
 origin.on('connection',track);
 const server=net.createServer(socket=>{
  track(socket);
  (async()=>{
   if(slow){socket.resume();return;}
   let forwarded='';
   if(type==='socks5') {
    const greeting=await read(socket,2);await read(socket,greeting[1]);socket.write(Buffer.from([5,2]));
    const auth=await read(socket,2);const user=(await read(socket,auth[1])).toString();const length=(await read(socket,1))[0];const pass=(await read(socket,length)).toString();
    assert.equal(user,'user');assert.equal(pass,'pass');socket.write(Buffer.from([1,reject?1:0]));if(reject){socket.end();return;}
    const request=await read(socket,5);assert.equal(request[3],3);
    const host=(await read(socket,request[4])).toString();const port=await read(socket,2);tunnels.push({host,port:port.readUInt16BE()});
    socket.write(Buffer.from([5,0,0,1,127,0,0,1,0,80]));
   } else {
    let text='';while(!text.endsWith('\r\n\r\n'))text+=(await read(socket,1)).toString();
    assert.match(text,/Proxy-Authorization: Basic dXNlcjpwYXNz/);
    const [method,target]=text.split(' ');assert.notEqual(method,'CONNECT');
    const url=new URL(target);tunnels.push({host:url.hostname});
    forwarded=text.replace(target,url.pathname+url.search).replace(/^Proxy-Authorization:.*\r\n/im,'');
    if(reject){socket.end('HTTP/1.1 407 Proxy Authentication Required\r\n\r\n');return;}

   }
   const upstream=track(net.connect(originPort,'127.0.0.1'));
   socket.on('close',()=>upstream.destroy());upstream.on('close',()=>socket.destroy());
   if(forwarded)upstream.write(forwarded);
   socket.pipe(upstream);upstream.pipe(socket);
  })().catch(error=>socket.destroy(error));
 });
 const port=await listen(server);
 const config={schemaVersion:2,enabled:false,sources:['bahamut'],httpVersion:'auto',dohUrl:'',connectTimeoutMs:3000,proxy:{enabled:true,routeVersion:2,nodes:[{id:'fixture',name:'Fixture',type,host:'127.0.0.1',port,username:'user',password:'pass',tls:false,tlsServerName:'',skipCertVerify:false}],rules:{aiyifan:'node:fixture'},defaultRoute:'inherit'}};
 const bridge=installBridge({snapshot:{config}});
 try {await action({seen,tunnels,bridge,config});}
 finally {bridge.stop();for(const socket of sockets)socket.destroy();origin.closeAllConnections();await Promise.all([new Promise(r=>server.close(r)),new Promise(r=>origin.close(r))]);}
}
for(const type of ['http','socks5']) {
 test(type+' proxy auth, source rule, remote DNS, POST, cookies and decompression',()=>fixture(type,async({seen,tunnels})=>{
  const response=await routing.withSource('aiyifan',()=>fetch('http://source.test/gzip',{method:'POST',body:'exactly once',headers:{'Proxy-Authorization':'must-not-leak'}}));
  assert.equal(response.headers.has('x-danmu-outbound-token'),false);
  assert.equal(response.headers.getSetCookie().length,2);assert.equal(response.url,'http://source.test/gzip');
  const data=await response.json();assert.equal(data.body,'exactly once');assert.equal(data.headers['proxy-authorization'],undefined);
  assert.equal(seen.length,1);assert.equal(tunnels[0].host,'source.test');
  const result=await routing.withSource('aiyifan',()=>new Promise((resolve,reject)=>{
   const req=http.request('http://source.test/raw',{method:'POST'},res=>{let text='';res.on('data',c=>text+=c);res.on('end',()=>resolve(JSON.parse(text)));});req.on('error',reject);req.end('stream body');
  }));assert.equal(result.body,'stream body');
 }));
 test(type+' 307 retains one POST per hop and body cancellation closes the tunnel',()=>fixture(type,async({seen})=>{
  const response=await routing.withSource('aiyifan',()=>fetch('http://source.test/redirect307',{method:'POST',body:'same body'}));
  const cloned=response.clone();assert.equal(cloned.url,response.url);assert.equal((await cloned.json()).body,'same body');await response.text();
  assert.equal(seen.length,2);assert.deepEqual(seen.map(x=>[x.method,x.body]),[['POST','same body'],['POST','same body']]);
  const abort=new AbortController();
  const slow=await routing.withSource('aiyifan',()=>fetch('http://source.test/slow',{signal:abort.signal}));
  const reading=slow.text();abort.abort();await assert.rejects(reading);
 }));
 test(type+' redirect preserves source route and strips cross-origin secrets',()=>fixture(type,async({seen})=>{
  const response=await routing.withSource('aiyifan',()=>fetch('http://source.test/redirect',{headers:{Authorization:'token',Cookie:'cookie'}}));
  assert.equal(response.redirected,true);assert.equal(response.url,'http://other.test/final');await response.text();
  assert.equal(seen.length,2);assert.equal(seen[1].headers.authorization,undefined);assert.equal(seen[1].headers.cookie,undefined);
 }));
 test(type+' service stop closes an active proxy response',()=>fixture(type,async({bridge})=>{
  const response=await routing.withSource('aiyifan',()=>fetch('http://source.test/slow'));
  const reading=response.text();bridge.stop();await assert.rejects(reading);
 }));
 test(type+' rejection never falls back to the source',()=>fixture(type,async({seen})=>{
  await assert.rejects(routing.withSource('aiyifan',()=>fetch('http://source.test/no-direct')),/认证|密码错误/);assert.equal(seen.length,0);
 },{reject:true}));
 test(type+' cancels proxy handshake',()=>fixture(type,async()=>{
  await assert.rejects(routing.withSource('aiyifan',()=>fetch('http://source.test/slow',{signal:AbortSignal.timeout(60)})));
 },{slow:true}));
}
test('proxy route accepts the core pinned undici dispatcher without dropping the selected node',async()=>{
 const modules=process.env.DANMU_TEST_NODE_MODULES||path.resolve(__dirname,'../artifacts/bundled-runtime-node22.23.2-x64/nodejs-project/node_modules');
 const {pathToFileURL}=require('node:url');
 const undici=await import(pathToFileURL(path.join(modules,'undici','index.js')));
 const agent=new undici.Agent();
 await routing.bindCoreSourceContext(path.join(path.dirname(modules),'danmu_api_probe'));
 try {
  await fixture('http',async({seen,tunnels})=>{
   const response=await routing.withSource('aiyifan',()=>fetch('http://source.test/gzip',{method:'POST',body:'pinned-through-proxy',dispatcher:agent}));
   assert.equal(response.status,200);
   assert.equal((await response.json()).body,'pinned-through-proxy');
   assert.equal(seen.length,1);assert.equal(tunnels[0].host,'source.test');
  });
 } finally {agent.destroy();await routing.bindCoreSourceContext('');}
});
test('routing aliases, localhost exclusion, deleted binding, inherited legacy rule and concurrent source isolation',async()=>{
 const config={enabled:true,nodes:[],rules:{imgo:'direct',aiyifan:'node:deleted'},defaultRoute:'node:default'};
 assert.equal(routing.withSource('mango',()=>routing.routeFor(new URL('https://source.test'),config)).mode,'direct');
 assert.equal(routing.withSource('imgo',()=>routing.routeFor(new URL('https://source.test'),config)).mode,'direct');
 assert.equal(routing.routeFor(new URL('http://127.0.0.1'),config).mode,'inherit');
 assert.equal(routing.routeFor(new URL('https://api.tripdata.app'),config).node,undefined);
 assert.equal(routing.withRoute({mode:'direct'},()=>routing.routeFor(new URL('https://other.test'),config)).mode,'direct');
 const values=await Promise.all(['aiyifan','mango'].map(source=>routing.withSource(source,async()=>{await new Promise(r=>setTimeout(r,5));return routing.routeFor(new URL('https://source.test'),config).mode;})));
 assert.deepEqual(values,['proxy','direct']);
});
test('core proxy sources inherit core config over an App-wide default; direct remains per-source',()=>{
 const node={id:'one',name:'one',type:'http',host:'127.0.0.1',port:8080};
 const config={enabled:true,defaultRoute:'node:one',nodes:[node],rules:{}};
 for(const source of routing.coreProxySources)assert.equal(routing.withSource(source,()=>routing.routeFor(new URL('https://source.test'),config)).mode,'inherit');
 assert.equal(routing.withSource('douban',()=>routing.routeFor(new URL('https://source.test'),config)).mode,'proxy');
 config.rules.tmdb='direct';
 assert.equal(routing.withSource('tmdb',()=>routing.routeFor(new URL('https://api.tmdb.org'),config)).mode,'direct');
});
test('core source context works without editing core; explicit routes bypass legacy URL rewriting',async()=>{
 const directory=fs.mkdtempSync(path.join(os.tmpdir(),'app-proxy-core-'));
 try {
  fs.mkdirSync(path.join(directory,'utils'));fs.mkdirSync(path.join(directory,'configs'));
  fs.writeFileSync(path.join(directory,'package.json'),'{"type":"module"}');
  fs.writeFileSync(path.join(directory,'utils/http-util.js'),'import {AsyncLocalStorage} from "node:async_hooks";export const sourceLogContext=new AsyncLocalStorage();');
  fs.writeFileSync(path.join(directory,'configs/globals.js'),'export const Globals={makeProxyUrl(url){return "https://legacy.test/"+url}};export const globals=Globals;');
  await routing.bindCoreSourceContext(directory);
  let selected='node:one';
  routing.setProxySettingsReader(()=>({enabled:true,rules:{aiyifan:selected}}));
  const {pathToFileURL}=require('node:url');
  const {sourceLogContext}=await import(pathToFileURL(path.join(directory,'utils/http-util.js')));
  const {Globals}=await import(pathToFileURL(path.join(directory,'configs/globals.js')));
  assert.equal(sourceLogContext.run('aiyifan',()=>routing.sourceFor(new URL('https://new-host.test'))),'aiyifan');
  assert.equal(sourceLogContext.run('aiyifan',()=>Globals.makeProxyUrl('https://source.test')),'https://source.test');
  selected='inherit';
  assert.equal(sourceLogContext.run('aiyifan',()=>Globals.makeProxyUrl('https://source.test')),'https://legacy.test/https://source.test');
  selected='direct';
  assert.equal(sourceLogContext.run('aiyifan',()=>Globals.makeProxyUrl('https://source.test')),'https://source.test');
  assert.equal(sourceLogContext.run('douban',()=>Globals.makeProxyUrl('https://source.test')),'https://legacy.test/https://source.test');
 }finally{routing.setProxySettingsReader(()=>undefined);await routing.bindCoreSourceContext('');fs.rmSync(directory,{recursive:true,force:true});}
});

const {defaultConfig,validateConfig,createAppOutboundRuntime}=require('../runtime/node-host/app-outbound-runtime.js');
const {temporary,writeConfig,waitFor}=require('./support.cjs');
const {createHash}=require('node:crypto');
function completeProxy(){return {enabled:true,routeVersion:2,defaultRoute:'inherit',nodes:[{id:'one',name:'One',type:'http',host:'proxy.test',port:8080,username:'user',password:'never-expose-password',tls:false,tlsServerName:'',skipCertVerify:false}],rules:{aiyifan:'node:one'}};}
test('schema 2 strict field validation and independent node snapshots',()=>{
 const input={...defaultConfig(),schemaVersion:2,proxy:completeProxy()};
 const saved=validateConfig(input);input.proxy.nodes[0].password='changed';assert.equal(saved.proxy.nodes[0].password,'never-expose-password');
 for(const mutate of [p=>delete p.enabled,p=>p.nodes[0].port=0,p=>p.nodes[0].tls='false',p=>p.nodes[0].host='host:8080',p=>p.nodes[0].id='one/evil',p=>p.rules.aiyifan='enhanced',p=>p.rules.local='direct',p=>p.rules.aiyifan='node:space id',p=>p.nodes.push({...p.nodes[0]}),p=>p.nodes[0].unknown=true,p=>p.nodes[0].username='',p=>p.nodes[0].password='x\nsecret']) {
  const proxy=completeProxy();mutate(proxy);assert.throws(()=>validateConfig({...defaultConfig(),schemaVersion:2,proxy}));
 }
 assert.throws(()=>validateConfig({...defaultConfig(),proxy:completeProxy()}));
 assert.throws(()=>validateConfig({...defaultConfig(),schemaVersion:2}));
});
test('Douban exact hosts, inheritance and explicit enhanced do not downgrade with engine off',async()=>{
 const {eligible}=require('../runtime/node-host/app-outbound-bridge.js');
 const config={...defaultConfig(),schemaVersion:2,proxy:{...completeProxy(),rules:{douban:'enhanced'}}};
 assert.equal(eligible(new URL('https://m.douban.com/x'),{config}, {PROXY_URL:'@https://legacy.test'}),true);
 for(const target of ['http://m.douban.com','https://m.douban.com.evil.test','https://api.douban.com:444'])assert.equal(eligible(new URL(target),{config},{}),false);
 const bridge=installBridge({snapshot:{config,status:'off'}});
 try {await assert.rejects(fetch('https://m.douban.com/x'),/增强直连/);} finally{bridge.stop();}
});
test('schema 2 credentials stay out of status and health; failed ACL/config blocks selected nodes',async()=>{
 const directory=temporary(),file=path.join(directory,'outbound','settings.json');let aclFailure=false;
 const config={...defaultConfig(),schemaVersion:2,proxy:completeProxy()};writeConfig(file,config);
 const runtime=createAppOutboundRuntime({configPath:file,helperPath:process.execPath,testOnly:{prepareSecureDirectory(){if(aclFailure)throw new Error('ACL denied');}}});
 try {
  await runtime.start();assert.equal(runtime.snapshot().status,'off');
  const publicText=JSON.stringify(runtime.safeSnapshot())+fs.readFileSync(path.join(path.dirname(file),'status.json'),'utf8');
  for(const secret of ['never-expose-password','proxy.test','"nodes"','"rules"'])assert.equal(publicText.includes(secret),false);
  const readStatus=()=>JSON.parse(fs.readFileSync(path.join(path.dirname(file),'status.json'),'utf8'));
  assert.equal(readStatus().configHash,createHash('sha256').update(fs.readFileSync(file)).digest('hex'));
  fs.writeFileSync(file,JSON.stringify(config,null,2));await runtime.refresh();
  assert.equal(readStatus().configHash,createHash('sha256').update(fs.readFileSync(file)).digest('hex'));
  aclFailure=true;await runtime.refresh();assert.equal(runtime.snapshot().selectionInvalid,true);
  await assert.rejects(routing.withSource('aiyifan',()=>fetch('https://source.test')),/OUTBOUND_CONFIG_INVALID|ACL denied/);
  aclFailure=false;writeConfig(file,config);await runtime.refresh();assert.equal(runtime.snapshot().selectionInvalid,false);
  // Duplicate credentials are rejected before JSON parsing collapses either value.
  fs.writeFileSync(file,JSON.stringify(config).replace('"password":"never-expose-password"','"password":"one","password":"two"'));
  await runtime.refresh();assert.equal(runtime.snapshot().selectionInvalid,true);
 }finally{await runtime.stop();fs.rmSync(directory,{recursive:true,force:true});}
});
test('deleted node bindings and unsupported custom transports fail before dispatch',async()=>{
 const config={...defaultConfig(),schemaVersion:2,proxy:completeProxy()};config.proxy.nodes=[];
 const bridge=installBridge({snapshot:{config}});
 try {
  await assert.rejects(routing.withSource('aiyifan',()=>fetch('https://source.test')),/失效/);
  assert.throws(()=>routing.withSource('aiyifan',()=>http.request('http://source.test')),/失效/);
  await assert.rejects(routing.withSource('aiyifan',()=>fetch('https://source.test',{integrity:'sha256-test'})),TypeError);
  await assert.rejects(routing.withSource('aiyifan',()=>fetch('https://source.test',{dispatcher:{dispatch(){throw new Error('must not run')}}})),TypeError);
 }finally{bridge.stop();}
 for(const target of ['http://localhost','http://a.localhost','http://127.4.5.6','http://[::1]','http://[::ffff:127.0.0.1]'])assert.equal(routing.withSource('aiyifan',()=>routing.routeFor(new URL(target),config.proxy)).mode,'inherit');
});

test('a core without source context cannot silently ignore explicit routes, including later hot updates',async()=>{
 const directory=temporary();const config={...defaultConfig(),schemaVersion:2,proxy:completeProxy()};
 const bridge=installBridge({snapshot:{config}});
 try {
  await assert.rejects(routing.bindCoreSourceContext(directory),/OUTBOUND_SOURCE_CONTEXT_UNAVAILABLE/);
  await assert.rejects(fetch('https://unidentified.test/'),/OUTBOUND_SOURCE_CONTEXT_UNAVAILABLE/);
  bridge.update({config:{...defaultConfig()}});await routing.bindCoreSourceContext(directory);
  bridge.update({config});await assert.rejects(fetch('https://unidentified.test/'),/OUTBOUND_SOURCE_CONTEXT_UNAVAILABLE/);
 }finally{bridge.stop();await routing.bindCoreSourceContext('');fs.rmSync(directory,{recursive:true,force:true});}
});

test('node-fetch and stock HTTP pooling Agents use selected proxy transport',()=>fixture('http',async({seen})=>{
 const {pathToFileURL}=require('node:url');
 const {default:nodeFetch}=await import(pathToFileURL(path.join(process.env.DANMU_TEST_NODE_MODULES,'node-fetch/src/index.js')));
 const agent=new http.Agent({keepAlive:true});
 try {
  const response=await routing.withSource('aiyifan',()=>nodeFetch('http://source.test/gzip',{method:'POST',body:'node-fetch-proxy',agent}));
  assert.equal(response.headers.has('x-danmu-outbound-token'),false);
  assert.equal(response.headers.raw()['set-cookie'].length,2);assert.equal((await response.json()).body,'node-fetch-proxy');
  assert.equal(seen.length,1);
 }finally{agent.destroy();}
}));
test('explicit enhanced routes reject unsupported transports and targets without native dispatch',async()=>{
 const originalFetch=globalThis.fetch;let nativeCalls=0;globalThis.fetch=async()=>{nativeCalls++;throw new Error('native dispatch forbidden');};
 const config={...defaultConfig(),schemaVersion:2,enabled:true,proxy:{...completeProxy(),rules:{bahamut:'enhanced'}}};
 const bridge=installBridge({snapshot:{config,status:'ready',endpoint:'http://127.0.0.1:1',token:'unused'}});
 try {
  await assert.rejects(fetch('https://api.gamer.com.tw/',{dispatcher:{}}),/OUTBOUND_UNSUPPORTED_REQUEST/);
  await assert.rejects(fetch('https://api.gamer.com.tw/',{headers:{Host:'override.test'}}),/OUTBOUND_UNSUPPORTED_REQUEST/);
  await assert.rejects(routing.withSource('bahamut',()=>fetch('https://unsupported.test/')),/OUTBOUND_UNSUPPORTED_REQUEST/);
  assert.throws(()=>require('node:https').request('https://api.gamer.com.tw/',{headers:{Host:'override.test'}}),/OUTBOUND_UNSUPPORTED_REQUEST/);
  assert.equal(nativeCalls,0);
 }finally{bridge.stop();globalThis.fetch=originalFetch;}
});
