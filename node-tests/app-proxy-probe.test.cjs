'use strict';
const test=require('node:test'),assert=require('node:assert/strict');
const tls=require('node:tls'),net=require('node:net'),https=require('node:https'),fs=require('node:fs'),path=require('node:path');
const {once}=require('node:events');
const {probeNode}=require('../runtime/node-host/app-proxy-routing.js');
const cert=fs.readFileSync(path.join(__dirname,'fixtures/proxy-test-cert.pem'),'utf8'),key=fs.readFileSync(path.join(__dirname,'fixtures/proxy-test-key.pem'));
async function read(s,n){for(;;){const b=s.read(n);if(b)return b;if(s.destroyed||s.readableEnded)throw new Error('closed');await once(s,'readable');}}
async function listen(server){server.listen(0,'127.0.0.1');await once(server,'listening');return server.address().port;}
async function fixture(type,secure,action,{reject=false,stall=false,status=204}={}){
 const sockets=new Set(),seen=[],tunnels=[],sni=[];
 const track=s=>{sockets.add(s);s.on('error',()=>{});s.on('close',()=>sockets.delete(s));return s;};
 const origin=https.createServer({cert,key},(req,res)=>{seen.push({headers:req.headers,sni:req.socket.servername});res.writeHead(status,status===302?{location:'https://must-not-follow.test/'}:{});res.end();});
 origin.on('connection',track);origin.on('tlsClientError',()=>{});const originPort=await listen(origin);
 function handle(socket){track(socket);sni.push(socket.servername);(async()=>{
  if(stall){socket.resume();return;}
  if(type==='socks5'){
   const greeting=await read(socket,2);await read(socket,greeting[1]);socket.write(Buffer.from([5,2]));
   const auth=await read(socket,2);assert.equal((await read(socket,auth[1])).toString(),'user');const n=(await read(socket,1))[0];assert.equal((await read(socket,n)).toString(),'pass');socket.write(Buffer.from([1,reject?1:0]));if(reject)return;
   const request=await read(socket,5);assert.equal(request[3],3);const host=(await read(socket,request[4])).toString();const port=(await read(socket,2)).readUInt16BE();tunnels.push({host,port});socket.write(Buffer.from([5,0,0,1,127,0,0,1,0,80]));
  }else{
   let headers='';while(!headers.endsWith('\r\n\r\n'))headers+=(await read(socket,1)).toString();
   assert.match(headers,/^CONNECT [a-z]+\.test:443 /);assert.match(headers,/Proxy-Authorization: Basic dXNlcjpwYXNz/);tunnels.push({host:headers.split(' ')[1]});
   if(reject){socket.end('HTTP/1.1 407 Proxy Authentication Required\r\n\r\n');return;}
   socket.write('HTTP/1.1 200 Connection Established\r\n\r\n');
  }
  const upstream=track(net.connect(originPort,'127.0.0.1'));socket.on('close',()=>upstream.destroy());upstream.on('close',()=>socket.destroy());socket.pipe(upstream);upstream.pipe(socket);
 })().catch(e=>socket.destroy(e));}
 const proxy=secure?tls.createServer({cert,key},handle):net.createServer(handle);proxy.on('tlsClientError',()=>{});proxy.on('connection',track);const port=await listen(proxy);
 const node={id:'one',name:'Fixture',type,host:'127.0.0.1',port,username:'user',password:'pass',tls:secure,tlsServerName:secure?'proxy.test':'',skipCertVerify:false};
 const previous=tls.getCACertificates();tls.setDefaultCACertificates([...previous,cert]);
 try{await action({seen,tunnels,node,sni,check:(options={})=>probeNode(node,{target:new URL('https://source.test/generate_204'),timeoutMs:800,...options})});}
 finally{tls.setDefaultCACertificates(previous);for(const s of sockets)s.destroy();await Promise.all([new Promise(r=>origin.close(r)),new Promise(r=>proxy.close(r))]);}
}
for(const [type,secure] of [['http',false],['https',true],['socks5',false],['socks5',true]]){
 test('manual check '+type+(secure?' TLS':'')+' authenticates and verifies HTTPS; remote DNS; fresh connection',()=>fixture(type,secure,async({seen,tunnels,sni,check})=>{
  const result=await check();assert.equal(result.ok,true);assert.equal(result.code,'ok');assert.equal(result.status,204);assert.ok(result.durationMs>0);
  assert.equal(seen.length,1);assert.equal(seen[0].sni,'source.test');assert.equal(seen[0].headers['proxy-authorization'],undefined);assert.ok(tunnels[0].host.startsWith('source.test'));
  if(secure)assert.equal(sni[0],'proxy.test');
  await check();assert.equal(tunnels.length,2);
 }));
 test('manual check '+type+(secure?' TLS':'')+' auth rejection is sanitized and fails closed',()=>fixture(type,secure,async({seen,check})=>{
  const result=await check();assert.equal(result.ok,false);assert.equal(result.code,'auth');assert.equal(seen.length,0);
  assert.doesNotMatch(JSON.stringify(result),/user|pass|Basic|127\.0\.0\.1/);
 },{reject:true}));
}
for(const status of [200,302,403,500])test('manual check HTTP '+status+' is not a success and never redirects',()=>fixture('http',false,async({seen,check})=>{
 const result=await check();assert.equal(result.ok,false);assert.equal(result.code,'http');assert.equal(result.status,status);assert.equal(seen.length,1);
},{status}));
test('manual check timeout closes hanging tunnel',()=>fixture('http',false,async({check})=>{
 const result=await check({timeoutMs:40});assert.equal(result.ok,false);assert.equal(result.code,'timeout');assert.ok(result.durationMs<1000);
},{stall:true}));
test('manual check cancellation closes hanging tunnel',()=>fixture('socks5',false,async({check})=>{
 const stop=new AbortController();const work=check({signal:stop.signal});setTimeout(()=>stop.abort(),30);const result=await work;assert.equal(result.ok,false);assert.equal(result.code,'cancelled');
},{stall:true}));
test('manual check proxy TLS skip never disables origin identity checks',()=>fixture('https',true,async({node,seen,check})=>{
 node.tlsServerName='wrong-proxy.test';assert.equal((await check()).code,'tls');assert.equal(seen.length,0);
 node.skipCertVerify=true;assert.equal((await check()).ok,true);assert.equal(seen.length,1);
 // Source target changes only in this loopback fixture, never in UI/IPC.
 const result=await check({target:new URL('https://wrong.test/')});assert.equal(result.ok,false);assert.equal(result.code,'tls');assert.equal(seen.length,1);
}));
test('manual check pre-cancel never contacts proxy',()=>fixture('http',false,async({tunnels,check})=>{
 const stop=new AbortController();stop.abort();assert.equal((await check({signal:stop.signal})).code,'cancelled');assert.equal(tunnels.length,0);
}));
