'use strict';
// App-owned HTTP CONNECT / TLS / SOCKS5 transport; enhanced direct remains in Go.
const http = require('node:http');
const https = require('node:https');
const net = require('node:net');
const tls = require('node:tls');
const { once } = require('node:events');
const { Readable } = require('node:stream');
const zlib = require('node:zlib');
const { AsyncLocalStorage } = require('node:async_hooks');
const originalRequest = { 'http:':http.request, 'https:':https.request };
const explicitSource = new AsyncLocalStorage();
let sourceContext;
let sourceContextUnavailable = false;
let boundCore;
let fromCore = require;
// The core's own node_modules can shadow the App's bundled undici (1.22+ passes an
// undici Agent dispatcher to fetch for DNS-pinned connections). Pair the dispatcher
// with fetch() from the exact same undici package to keep handler APIs compatible.
function fetchForCoreAgent(dispatcher) {
  let undici;
  try { undici = fromCore('undici'); } catch { return null; }
  if (typeof undici.Agent === 'function' && dispatcher instanceof undici.Agent) return undici.fetch;
  return null;
}
let proxySettingsReader = () => undefined;
const forcedRoute = new AsyncLocalStorage();
function setProxySettingsReader(reader) { proxySettingsReader = reader; }
function withRoute(route, action) { return forcedRoute.run(route, action); }
const aliases = { '360kan':'360', mango:'imgo', ani:'animeko' };
const hostSources = new Map([
  ['api.gamer.com.tw','bahamut'],['api.tmdb.org','tmdb'],['api.themoviedb.org','tmdb'],
  ['api.danmaku.weeblify.app','dandan'],['nipaplay.aimes-soft.com','dandan'],
  ['m.douban.com','douban'],['api.douban.com','douban'],
  ['api.animeko.org','animeko'],['danmaku-global.myani.org','animeko'],['danmaku-cn.myani.org','animeko'],
  ['s1.animeko.openani.org','animeko'],['api.bangumi.vip','animeko'],
  ['api.tripdata.app','aiyifan'],['rankv21.tripdata.app','aiyifan'],
]);
const localHost = host => host === 'localhost' || host.endsWith('.localhost') || /^127\./.test(host) || ['::1','[::1]'].includes(host) || /^\[?::ffff:(?:127\.|7f[0-9a-f]{2}:)/i.test(host);
const coreProxySources = new Set(['bahamut','tmdb','bilibili','animeko','aiyifan']);
// Shared by the host helper and source probes. An auth '@' is part of a forward URL.
function coreProxyConfig(raw) {
  const entries = String(raw || '').split(',').map(value => value.trim()).filter(Boolean);
  return {entries, forward:entries.find(value => /^https?:\/\//i.test(value)) || ''};
}
const migrateDefaultRoute = route => route === 'direct' ? 'inherit' : route;
function validateProxyConfig(input) {
  const strict = (object, keys) => {
    if (!object || typeof object !== 'object' || Array.isArray(object) || Object.keys(object).length !== keys.length || keys.some(key => !Object.hasOwn(object,key))) throw new Error('Invalid proxy configuration fields');
  };
  strict(input,['enabled','routeVersion','defaultRoute','nodes','rules']);
  if (typeof input.enabled !== 'boolean' || input.routeVersion !== 2 || input.defaultRoute !== 'inherit' || !Array.isArray(input.nodes) || input.nodes.length > 1000 || !input.rules || typeof input.rules !== 'object' || Array.isArray(input.rules) || Object.keys(input.rules).length > 1000) throw new Error('Invalid proxy configuration');
  const ids = new Set();
  for (const node of input.nodes) {
    strict(node,['id','name','type','host','port','username','password','tls','tlsServerName','skipCertVerify']);
    if (typeof node.id !== 'string' || !node.id || node.id.length > 100 || !/^[a-zA-Z0-9_-]+$/.test(node.id) || ids.has(node.id)) throw new Error('Invalid or duplicate node ID');
    ids.add(node.id);
    if (typeof node.name !== 'string' || !node.name.trim() || node.name.length > 200 || /[\x00-\x1f\x7f]/.test(node.name)) throw new Error('Invalid node name');
    if (!['http','https','socks5'].includes(node.type) || typeof node.host !== 'string' || !node.host || node.host.length > 253 || /[\s/@?#\\\x00-\x1f\x7f]/.test(node.host) || !Number.isInteger(node.port) || node.port < 1 || node.port > 65535) throw new Error('Invalid proxy address');
    const plainHost=node.host.replace(/^\[|\]$/g,'');
    if (!net.isIP(plainHost)) { try { const parsed=new URL('http://'+node.host); if (parsed.port || /[:%\[\]]/.test(node.host)) throw new Error(); } catch { throw new Error('Invalid proxy hostname'); } }
    for (const key of ['username','password']) if (typeof node[key] !== 'string' || Buffer.byteLength(node[key]) > 255 || /[\r\n\0]/.test(node[key])) throw new Error('Invalid proxy credentials');
    if (node.password && !node.username) throw new Error('A password requires a username');
    if (typeof node.tls !== 'boolean' || typeof node.skipCertVerify !== 'boolean' || typeof node.tlsServerName !== 'string' || node.tlsServerName.length > 253 || /[\s/@?#:\\\x00-\x1f\x7f]/.test(node.tlsServerName)) throw new Error('Invalid proxy TLS options');
    if (node.type === 'http' && node.tls) throw new Error('HTTP proxy cannot use SOCKS5 TLS');
    if (node.type !== 'https' && !(node.type === 'socks5' && node.tls) && (node.tlsServerName || node.skipCertVerify)) throw new Error('TLS options require a TLS proxy');
  }
  for (const [source,route] of Object.entries(input.rules)) {
    if (!/^[a-zA-Z0-9_-]{1,100}$/.test(source) || source === 'local' || typeof route !== 'string' || !(['inherit','direct','enhanced'].includes(route) || /^node:[a-zA-Z0-9_-]{1,100}$/.test(route))) throw new Error('Invalid source rule');
    if (route === 'enhanced' && !['bahamut','tmdb','dandan','animeko','douban'].includes(source)) throw new Error('Source does not support enhanced direct');
  }
  return structuredClone(input);
}
async function bindCoreSourceContext(directory, suppliedCore) {
  const { pathToFileURL } = require('node:url');
  const path = require('node:path');
  fromCore = directory
    ? require('node:module').createRequire(path.resolve(directory, 'utils/http-util.js'))
    : require;
  sourceContext = undefined;
  boundCore = undefined;
  sourceContextUnavailable = false;
  if (!directory) return;
  try { sourceContext = (await import(pathToFileURL(path.join(directory,'utils/http-util.js')).href)).sourceLogContext; } catch {}
  sourceContextUnavailable = typeof sourceContext?.getStore !== 'function';
  const settings=proxySettingsReader();
  if (settings?.enabled && Object.values(settings.rules || {}).some(route=>route !== 'inherit') && typeof sourceContext?.getStore !== 'function')
    throw new Error('OUTBOUND_SOURCE_CONTEXT_UNAVAILABLE: 当前核心缺少来源上下文，无法应用来源线路，请更新核心。');
  for (const relative of [null,'configs/globals.js','config/globals.js']) {
    try {
      const mod=relative ? await import(pathToFileURL(path.join(directory,relative)).href) : {};
      const core=relative ? mod.Globals || mod.globals : suppliedCore;
      if (!core || typeof core.makeProxyUrl !== 'function') continue;
      if (!core.makeProxyUrl.__appRouting) {
        const original=core.makeProxyUrl;
        const wrapped=function(target,...args) {
          try {if(routeFor(new URL(target),proxySettingsReader()).mode !== 'inherit')return target;}catch{}
          return original.call(this,target,...args);
        };
        wrapped.__appRouting=true;core.makeProxyUrl=wrapped;
      }
      boundCore={directory:path.resolve(directory),core,aiyifanTarget:''};
      break;
    } catch {}
  }
  if (boundCore) {
    try {
      const source=await import(pathToFileURL(path.join(directory,'sources/aiyifan.js')).href);
      let constants={};
      try {constants=await import(pathToFileURL(path.join(directory,'utils/aiyifan-util.js')).href);}catch{}
      const constructor=source.default || source.AiyifanSource;
      if(typeof constructor==='function')boundCore.aiyifanTarget=declaredAiyifanTarget(Function.prototype.toString.call(constructor),constants);
    }catch{}
  }
}
function declaredAiyifanTarget(content, constants) {
  const assignment=content.match(/\bthis\.DETAILS_API\s*=\s*(?:([A-Z][A-Z0-9_]*)\s*\+\s*)?['"]([^'"\r\n]+)['"]/);
  if(!assignment)return '';
  const base=assignment[1]?constants[assignment[1]]:'';
  if(typeof base!=='string')return '';
  try {return new URL(base+assignment[2]).href;}catch{return '';}
}
function coreProbeTarget(source,directory) {
  if(source==='aiyifan' && boundCore?.directory===require('node:path').resolve(directory))return boundCore.aiyifanTarget;
}
// Resolve in the loaded core's own context, including its initialized config.
// Do not emulate PROXY_URL: old, new and custom cores may interpret it differently.
function resolveCoreTarget(target, source, directory, env) {
  if (!boundCore || boundCore.directory !== require('node:path').resolve(directory)) return null;
  if (env && typeof boundCore.core.init==='function') boundCore.core.init(env);
  const value=withSource(source,()=>withRoute({mode:'inherit'},()=>boundCore.core.makeProxyUrl(target)));
  if (typeof value !== 'string') throw new Error('核心未返回可识别的线路');
  const url=new URL(value);
  if (!['http:','https:'].includes(url.protocol) || url.username || url.password) throw new Error('核心线路地址无效');
  const forward=localHost(url.hostname) && url.pathname==='/proxy' && url.searchParams.get('url')===target;
  return {url:url.href,kind:url.href===new URL(target).href?'':forward?'核心 HTTP 代理':'核心反向代理',forward};
}
function sourceFor(target) {
  const source = explicitSource.getStore() || sourceContext?.getStore();
  if (source && source !== 'system') return aliases[source] || String(source);
  return hostSources.get(target.hostname) || '';
}
function routeFor(target, proxy, source = sourceFor(target)) {
  if (localHost(target.hostname)) return { mode:'inherit', source };
  if (forcedRoute.getStore()) return {...forcedRoute.getStore(),source};
  if (!proxy?.enabled) return { mode:'inherit', source };
  if (sourceContextUnavailable && !explicitSource.getStore() && Object.values(proxy.rules || {}).some(route=>route !== 'inherit'))
    throw new Error('OUTBOUND_SOURCE_CONTEXT_UNAVAILABLE: 当前核心缺少来源上下文，无法应用来源线路，请更新核心。');
  // An explicit source choice also overrides old App default-node rules.
  const rule = proxy.rules?.[source] ?? (coreProxySources.has(source) ? 'inherit' : proxy.defaultRoute ?? 'inherit');
  if (['inherit','enhanced'].includes(rule)) return { mode:rule, source };
  if (rule === 'direct') return { mode:'direct', source };
  const node = proxy.nodes?.find(item => rule === 'node:' + item.id);
  return { mode:'proxy', node, source }; // A deleted binding fails closed.
}
function withSource(source, action) { return explicitSource.run(source, action); }
async function readExact(socket, size, signal) {
  while (true) {
    signal.throwIfAborted();
    const part = socket.read(size);
    if (part) return part;
    if (socket.destroyed || socket.readableEnded) throw new Error('代理握手提前结束');
    await once(socket,'readable',{signal});
  }
}
async function tunnel(node, host, port, signal) {
  const socket=await connectProxyNode(node,signal);
  const abort=()=>socket.destroy(signal.reason);
  signal.addEventListener('abort',abort,{once:true});
  try {
    signal.throwIfAborted();
    await proxyHandshake(socket,node,host,port,signal);
    return socket;
  } catch(error) {socket.destroy();throw error;}
  finally {signal.removeEventListener('abort',abort);}
}
async function connectProxyNode(node, signal) {
  if (!node) throw new Error('绑定的代理节点已失效，请重新选择');
  if (!['http','https','socks5'].includes(node.type)) throw new Error('节点协议不受支持，请选择 HTTP、HTTPS 或 SOCKS5');
  const address = node.host.replace(/^\[|\]$/g,'');
  const secureProxy = node.type === 'https' || (node.type === 'socks5' && node.tls);
  const tlsHost = node.tlsServerName || address;
  const socket = secureProxy
    ? tls.connect({host:address, port:node.port, servername:net.isIP(tlsHost) ? undefined : tlsHost, rejectUnauthorized:node.skipCertVerify !== true,checkServerIdentity:(_host,certificate)=>tls.checkServerIdentity(tlsHost,certificate)})
    : net.connect({host:address, port:node.port});
  const abort = () => socket.destroy(signal.reason);
  socket.on('error',()=>{});
  signal.addEventListener('abort',abort,{once:true});
  try {
    signal.throwIfAborted();
    await once(socket,secureProxy ? 'secureConnect' : 'connect',{signal});
    return socket;
  } catch (error) { socket.destroy(); throw error; }
  finally { signal.removeEventListener('abort',abort); }
}
async function proxyHandshake(socket,node,host,port,signal) {
    if (node.type === 'socks5') {
      socket.write(Buffer.from(node.username ? [5,2,0,2] : [5,1,0]));
      const greeting = await readExact(socket,2,signal);
      if (greeting[0] !== 5 || ![0,2].includes(greeting[1])) throw new Error('SOCKS5 认证方式不受支持');
      if (greeting[1] === 2) {
        const user=Buffer.from(node.username || ''), pass=Buffer.from(node.password || '');
        socket.write(Buffer.concat([Buffer.from([1,user.length]),user,Buffer.from([pass.length]),pass]));
        const auth=await readExact(socket,2,signal);
        if (auth[0] !== 1 || auth[1] !== 0) throw new Error('SOCKS5 用户名或密码错误');
      }
      const name=Buffer.from(host.replace(/^\[|\]$/g,''));
      if (name.length > 255) throw new Error('目标域名过长');
      socket.write(Buffer.concat([Buffer.from([5,1,0,3,name.length]),name,Buffer.from([port>>8,port&255])]));
      const reply=await readExact(socket,4,signal);
      if (reply[0] !== 5 || reply[1] !== 0) throw new Error('SOCKS5 无法连接目标 ('+reply[1]+')');
      if (reply[3] === 1) await readExact(socket,6,signal);
      else if (reply[3] === 4) await readExact(socket,18,signal);
      else if (reply[3] === 3) { const len=(await readExact(socket,1,signal))[0];await readExact(socket,len+2,signal); }
      else throw new Error('SOCKS5 响应地址无效');
    } else {
      const authority=(host.includes(':') && !host.startsWith('[') ? '['+host+']' : host)+':'+port;
      const auth=node.username ? 'Proxy-Authorization: Basic '+Buffer.from(node.username+':'+(node.password || '')).toString('base64')+'\r\n' : '';
      socket.write('CONNECT '+authority+' HTTP/1.1\r\nHost: '+authority+'\r\n'+auth+'\r\n');
      let headers='';
      while (!headers.endsWith('\r\n\r\n')) {
        if (headers.length >= 16384) throw new Error('代理响应头过大');
        headers+=(await readExact(socket,1,signal)).toString('latin1');
      }
      const status=Number(headers.match(/^HTTP\/1\.[01] (\d{3})/)?.[1]);
      if (status !== 200) throw new Error(status === 407 ? 'HTTP 代理认证失败' : 'HTTP 代理隧道失败 ('+(status || '无效响应')+')');
    }
}
function requestThroughProxy(target, options, node, callback) {
  if (!node) throw new Error('绑定的代理节点已失效，请重新选择');
  const secure = target.protocol === 'https:';
  const forward=!secure && ['http','https'].includes(node.type);
  const wireProtocol=forward ? node.type+':' : target.protocol;
  const agent = wireProtocol==='https:' ? new https.Agent({keepAlive:false}) : new http.Agent({keepAlive:false});
  agent.createConnection = (params, done) => {
    const signal = AbortSignal.any([...(options.signal ? [options.signal] : []),AbortSignal.timeout(12000)]);
    const connection=forward ? connectProxyNode(node,signal) : tunnel(node,target.hostname,Number(target.port || (secure ? 443 : 80)),signal);
    connection.then(socket => {
      if (!secure) {done(null,socket);return;}
      if(signal.aborted){socket.destroy();done(signal.reason);return;}
      const originHost=target.hostname.replace(/^\[|\]$/g,'');
      const inner=tls.connect({socket,host:originHost,servername:net.isIP(originHost) ? undefined : originHost,
        rejectUnauthorized:true, ALPNProtocols:['http/1.1']});
      const abort=()=>inner.destroy(signal.reason);
      signal.addEventListener('abort',abort,{once:true});
      let settled=false;
      const finish=(error)=>{if(settled)return;settled=true;signal.removeEventListener('abort',abort);done(error,error?undefined:inner);};
      inner.once('secureConnect',()=>finish(null));
      inner.once('error',error=>finish(error));
    }, done);
  };
  const headers = {};
  if (Array.isArray(options.headers)) {
    for (let i=0;i<options.headers.length;i+=2)headers[options.headers[i]]=options.headers[i+1];
  } else if (options.headers instanceof Headers) Object.assign(headers,Object.fromEntries(options.headers));
  else Object.assign(headers,options.headers);
  for (const key of Object.keys(headers)) if (/^(proxy-authorization|proxy-connection)$/i.test(key) || /^x-danmu-outbound-/i.test(key)) delete headers[key];
  const receive = incoming => {
    for (const name of Object.keys(incoming.headers)) if (/^x-danmu-outbound-/i.test(name)) delete incoming.headers[name];
    incoming.rawHeaders = incoming.rawHeaders.filter((_value,index,list)=>!/^x-danmu-outbound-/i.test(list[index-index%2]));
    if (typeof callback === 'function') callback(incoming);
    else if (request.listenerCount('response') === 1) incoming.resume();
  };
  let request;
  if (forward) {
    for (const key of Object.keys(headers)) if (/^host$/i.test(key)) delete headers[key];
    headers.Host=target.host;
    if(node.username)headers['Proxy-Authorization']='Basic '+Buffer.from(node.username+':'+(node.password || '')).toString('base64');
    request=originalRequest[wireProtocol]({...options,protocol:wireProtocol,hostname:node.host.replace(/^\[|\]$/g,''),host:node.host,port:node.port,
      path:target.origin+target.pathname+target.search,headers,agent},receive);
  } else request=originalRequest[target.protocol](target,{...options,headers,agent},receive);
  request.once('close',()=>agent.destroy());
  return request;
}
async function proxyFetch(input, init, route, nativeFetch) {
  if (!route.node) throw new Error('绑定的代理节点已失效，请重新选择');
  let request=new Request(input,init);
  const overall=AbortSignal.any([request.signal,...(route.stopSignal ? [route.stopSignal] : []),AbortSignal.timeout(60000)]);
  let body;
  if (request.body) {
    const reader=request.body.getReader(),chunks=[];let size=0;
    const abort=()=>reader.cancel(overall.reason).catch(()=>{});
    overall.addEventListener('abort',abort,{once:true});
    try {for(;;){overall.throwIfAborted();const part=await reader.read();overall.throwIfAborted();if(part.done)break;size+=part.value.byteLength;if(size>32*1024*1024)throw new RangeError('代理请求体超过 32 MiB');chunks.push(Buffer.from(part.value));}body=Buffer.concat(chunks,size);}
    catch(error){await reader.cancel(error).catch(()=>{});throw error;}
    finally{overall.removeEventListener('abort',abort);reader.releaseLock();}
  }
  let replay=body, redirected=false;
  for (let count=0;count<=20;count++) {
    const target=new URL(request.url);
    if (!['http:','https:'].includes(target.protocol) || target.username || target.password) throw new Error('代理目标地址无效');
    // Redirects retain the source policy; loopback must never enter a remote tunnel.
    if (localHost(target.hostname)) throw new Error('代理请求不能重定向到本机地址');
    overall.throwIfAborted();
    const response=await new Promise((resolve,reject)=>{
      const headers=Object.fromEntries(request.headers);
      for(const key of Object.keys(headers))if(/^(host|connection|transfer-encoding)$/i.test(key))delete headers[key];
      const outgoing=requestThroughProxy(target,{method:request.method,headers,signal:overall},route.node,incoming=>{
        if(incoming.statusCode===407) {incoming.destroy();reject(new Error('HTTP 代理认证失败'));return;}
        const resultHeaders=new Headers();
        for(let i=0;i<incoming.rawHeaders.length;i+=2)resultHeaders.append(incoming.rawHeaders[i],incoming.rawHeaders[i+1]);
        let stream=incoming;
        const encoding=resultHeaders.get('content-encoding');
        if (request.method !== 'HEAD' && ![204,205,304].includes(incoming.statusCode)) {
          const decoder=encoding === 'gzip' ? zlib.createGunzip() : encoding === 'deflate' ? zlib.createInflate() : encoding === 'br' ? zlib.createBrotliDecompress() : null;
          if(decoder){incoming.on('error',error=>decoder.destroy(error));decoder.on('close',()=>incoming.destroy());stream=incoming.pipe(decoder);}
        }
        const noBody=request.method === 'HEAD' || [204,205,304].includes(incoming.statusCode);
        if(noBody)incoming.resume();
        const response=new Response(noBody ? null : Readable.toWeb(stream),{status:incoming.statusCode,headers:resultHeaders});
        Object.defineProperties(response,{url:{value:target.href,configurable:true},redirected:{value:redirected,configurable:true}});
        resolve(response);
      });
      outgoing.on('error',reject);
      outgoing.end(replay);
    });
    const location=response.headers.get('location');
    if (!location || ![301,302,303,307,308].includes(response.status) || request.redirect === 'manual') return response;
    if (request.redirect === 'error' || count === 20) {await response.body?.cancel();throw new Error('代理请求重定向失败');}
    const next=new URL(location,target);
    const headers=new Headers(request.headers);
    if(next.origin !== target.origin)for(const name of ['authorization','cookie','proxy-authorization'])headers.delete(name);
    let method=request.method;
    if((response.status === 303 && method !== 'HEAD') || ([301,302].includes(response.status) && method === 'POST')) {
      method='GET';replay=undefined;headers.delete('content-type');headers.delete('content-length');
    }
    await response.body?.cancel();
    request=new Request(next,{method,headers,body:replay,signal:overall,redirect:request.redirect});
    redirected=true;
  }
}
module.exports={fetchForCoreAgent,coreProxySources,coreProxyConfig,validateProxyConfig,routeFor,sourceFor,withSource,withRoute,setProxySettingsReader,bindCoreSourceContext,resolveCoreTarget,coreProbeTarget,declaredAiyifanTarget,requestThroughProxy,proxyFetch};


// Manual desktop node checks use the very same CONNECT/SOCKS/TLS transport as
// source requests. Fresh connections, one verified HTTPS request, no redirects,
// no core/service/config mutation and no direct fallback.
async function probeNode(node, { target = new URL('https://cp.cloudflare.com/generate_204'), timeoutMs = 6000, signal } = {}) {
  validateProxyConfig({enabled:true,routeVersion:2,defaultRoute:'inherit',nodes:[node],rules:{}});
  const start = performance.now();
  const deadline = AbortSignal.timeout(timeoutMs);
  const stop = AbortSignal.any([deadline, ...(signal ? [signal] : [])]);
  return new Promise(resolve => {
    let request, complete = false;
    const finish = (ok, code, status = null) => {
      if (complete) return;
      complete = true;
      stop.removeEventListener('abort', abort);
      request?.destroy();
      resolve({ok, code, status, durationMs:Math.max(1,Math.round(performance.now()-start))});
    };
    const abort = () => finish(false, deadline.aborted ? 'timeout' : 'cancelled');
    stop.addEventListener('abort', abort, {once:true});
    if (stop.aborted) { abort(); return; }
    try {
      request = requestThroughProxy(target, {method:'GET', signal:stop, headers:{'User-Agent':'DanmuApi-NodeCheck/1','Connection':'close'}}, node, response => {
        // Never follow redirects or accept a captive portal as a healthy node.
        if (response.statusCode !== 204) { response.destroy(); finish(false,'http',response.statusCode); return; }
        response.once('end', () => finish(true,'ok',204));
        response.once('error', () => finish(false,'response'));
        response.once('aborted', () => finish(false,'response'));
        response.resume();
      });
      request.once('error', error => {
        // Only allowlisted codes leave this process. No URL, credentials, raw
        // headers or untrusted upstream error text can enter UI/logging.
        const code = String(error.code || error.cause?.code || '');
        const message = String(error.message || '');
        finish(false, stop.aborted ? (deadline.aborted ? 'timeout' : 'cancelled')
          : /认证|用户名或密码/.test(message) ? 'auth'
          : /CERT|TLS|SSL/.test(code) ? 'tls'
          : code === 'ECONNREFUSED' ? 'refused'
          : /ENOTFOUND|EAI_AGAIN/.test(code) ? 'dns'
          : /SOCKS5|代理隧道|代理握手/.test(message) ? 'tunnel' : 'connection');
      });
      request.end();
    } catch { finish(false,'invalid'); }
  });
}
module.exports.probeNode = probeNode;

if (require.main === module && process.argv[2] === '--probe-node') {
  // The immutable node is passed over private stdin, never command-line args or
  // a temporary credentials file. Bound input and lifetime even for broken IPC.
  const readTimer = setTimeout(() => { process.stdin.destroy(); process.stdout.write(JSON.stringify({ok:false,code:'input',status:null,durationMs:0})); }, 2000);
  let text = '', overflow = false;
  process.stdin.setEncoding('utf8');
  process.stdin.on('data', part => { text += part; if (Buffer.byteLength(text) > 16384) {overflow=true;process.stdin.destroy();} });
  process.stdin.once('end', async () => {
    clearTimeout(readTimer);
    try {
      if (overflow) throw new Error();
      const input = JSON.parse(text); text = '';
      const result = await probeNode(input);
      process.stdout.write(JSON.stringify(result));
    } catch { process.stdout.write(JSON.stringify({ok:false,code:'invalid',status:null,durationMs:0})); }
  });
  process.stdin.once('error', () => { clearTimeout(readTimer); process.exitCode=1; });
}
