'use strict';
// Certificates and keys in fixtures are for this isolated loopback test only.
const test=require('node:test'),assert=require('node:assert/strict');
const tls=require('node:tls'),net=require('node:net'),https=require('node:https'),fs=require('node:fs'),path=require('node:path');
const {once}=require('node:events');
const routing=require('../runtime/node-host/app-proxy-routing.js');
const {installBridge}=require('../runtime/node-host/app-outbound-bridge.js');
const cert=fs.readFileSync(path.join(__dirname,'fixtures/proxy-test-cert.pem'),'utf8'),key=fs.readFileSync(path.join(__dirname,'fixtures/proxy-test-key.pem'));
async function read(s,n){for(;;){const b=s.read(n);if(b)return b;if(s.destroyed||s.readableEnded)throw new Error('closed');await once(s,'readable');}}
async function listen(server){server.listen(0,'127.0.0.1');await once(server,'listening');return server.address().port;}
async function fixture(type,overTls,action){
 const sockets=new Set(),seen=[],tunnels=[],sni=[];const track=s=>{sockets.add(s);s.on('error',()=>{});s.on('close',()=>sockets.delete(s));return s;};
 const origin=https.createServer({cert,key},(req,res)=>{seen.push({headers:req.headers,sni:req.socket.servername});res.end('verified target');});
 origin.on('connection',track);origin.on('tlsClientError',()=>{});const originPort=await listen(origin);
 function handle(socket){track(socket);sni.push(socket.servername);(async()=>{
  if(type==='socks5'){
   const greeting=await read(socket,2);await read(socket,greeting[1]);socket.write(Buffer.from([5,2]));
   const auth=await read(socket,2);assert.equal((await read(socket,auth[1])).toString(),'user');const n=(await read(socket,1))[0];assert.equal((await read(socket,n)).toString(),'pass');socket.write(Buffer.from([1,0]));
   const request=await read(socket,5);assert.equal(request[3],3);const host=(await read(socket,request[4])).toString();const port=(await read(socket,2)).readUInt16BE();tunnels.push({host,port});socket.write(Buffer.from([5,0,0,1,127,0,0,1,0,80]));
  }else{
   let headers='';while(!headers.endsWith('\r\n\r\n'))headers+=(await read(socket,1)).toString();
   assert.match(headers,/^CONNECT /);assert.match(headers,/Proxy-Authorization: Basic dXNlcjpwYXNz/);tunnels.push({host:headers.split(' ')[1]});socket.write('HTTP/1.1 200 Connection Established\r\n\r\n');
  }
  const upstream=track(net.connect(originPort,'127.0.0.1'));socket.on('close',()=>upstream.destroy());upstream.on('close',()=>socket.destroy());socket.pipe(upstream);upstream.pipe(socket);
 })().catch(e=>socket.destroy(e));}
 const proxy=overTls?tls.createServer({cert,key},handle):net.createServer(handle);proxy.on('tlsClientError',()=>{});const port=await listen(proxy);
 const node={id:'one',name:'Fixture',type,host:'127.0.0.1',port,username:'user',password:'pass',tls:overTls,tlsServerName:'proxy.test',skipCertVerify:false};
 const config={enabled:false,proxy:{enabled:true,routeVersion:2,defaultRoute:'inherit',nodes:[node],rules:{aiyifan:'node:one'}}};
 const bridge=installBridge({snapshot:{config}});const previous=tls.getCACertificates();tls.setDefaultCACertificates([...previous,cert]);
 try{await action({seen,tunnels,node,bridge,sni});}finally{tls.setDefaultCACertificates(previous);bridge.stop();for(const s of sockets)s.destroy();await Promise.all([new Promise(r=>origin.close(r)),new Promise(r=>proxy.close(r))]);}
}
for(const [type,secure] of [['http',false],['https',true],['socks5',false],['socks5',true]]){
 test(type+(secure?' TLS':'')+' verifies target certificates through authenticated tunnel and keeps remote DNS',()=>fixture(type,secure,async({seen,tunnels,sni})=>{
  const response=await routing.withSource('aiyifan',()=>fetch('https://source.test/verified'));assert.equal(await response.text(),'verified target');
  assert.equal(seen.length,1);assert.equal(seen[0].sni,'source.test');assert.equal(seen[0].headers['proxy-authorization'],undefined);assert.ok(tunnels[0].host.startsWith('source.test'));
  if(secure)assert.equal(sni[0],'proxy.test');
  await routing.withSource('aiyifan',()=>new Promise((resolve,reject)=>{const req=https.get('https://source.test/raw',res=>{res.resume();res.on('end',resolve)});req.on('error',reject);}));assert.equal(seen.length,2);
  await assert.rejects(routing.withSource('aiyifan',()=>fetch('https://wrong.test/identity')),/certificate|Hostname|altnames/i);assert.equal(seen.length,2);
 }));
}
test('skipCertVerify only affects proxy TLS, target certificate checks remain required',()=>fixture('https',true,async({node,seen})=>{
 node.tlsServerName='wrong-proxy.test';await assert.rejects(routing.withSource('aiyifan',()=>fetch('https://source.test/')),/certificate|Hostname|altnames/i);assert.equal(seen.length,0);
 node.skipCertVerify=true;assert.equal(await (await routing.withSource('aiyifan',()=>fetch('https://source.test/'))).text(),'verified target');assert.equal(seen.length,1);
 await assert.rejects(routing.withSource('aiyifan',()=>fetch('https://wrong.test/')),/certificate|Hostname|altnames/i);assert.equal(seen.length,1);
}));
