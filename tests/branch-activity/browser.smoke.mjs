// Runs the production renderer and controls in real Chromium against isolated real Git histories.
// This is a component-browser smoke test, not a running GrayMoon App/Worker end-to-end test.
import test from 'node:test';
import assert from 'node:assert/strict';
import {createServer} from 'node:http';
import {spawn} from 'node:child_process';
import {readFileSync,writeFileSync,mkdirSync,mkdtempSync,rmSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {fixture} from './git-fixture.mjs';
const sleep=ms=>new Promise(r=>setTimeout(r,ms));
const app=new URL('../../src/GrayMoon.App/',import.meta.url);
const read=p=>readFileSync(new URL(p,app));
const markup=read('Components/GitChanges/BranchActivity.razor').toString();
const start=markup.indexOf('<div class="branch-activity__graph"');
const end=markup.indexOf('\n    @if (_reviewing)',start);
assert.ok(start>=0&&end>start,'production graph markup');
const graph=markup.slice(start,end).replace('@ref="_host"','').replace('hidden="@_reviewing"','');
const html='<!doctype html><html><head><meta charset="utf-8"><title>Branch Activity browser test</title>'+
    '<link rel="stylesheet" href="/bootstrap.css"><link rel="stylesheet" href="/app.css"><link rel="stylesheet" href="/activity.css">'+
    '<style>html,body{height:100%;margin:0}body{display:flex;padding:18px;background:var(--bg-primary);color:var(--text-primary)}.branch-activity{width:100%;height:100%;box-sizing:border-box}</style></head><body>'+
    '<section class="branch-activity">'+graph+'</section>'+
    '<script>window.testErrors=[];window.addEventListener("error",e=>testErrors.push(e.message));window.addEventListener("unhandledrejection",e=>testErrors.push(String(e.reason)));window.framesRequested=0;const raf=window.requestAnimationFrame.bind(window);window.requestAnimationFrame=f=>{window.framesRequested++;return raf(f);};</script>'+
    '<script type="module">import {attach} from "/Components/GitChanges/BranchActivity.razor.js";window.messages=[];window.payload=await fetch("/fixture.json").then(r=>r.json());window.client=attach(document.querySelector(".branch-activity__graph"),{invokeMethodAsync:(...args)=>{messages.push(args);return Promise.resolve();}},"browser-fixture","GrayMoon");window.client.setHistory(1,payload,[]);window.get=name=>document.querySelector("[data-ba="+name+"]");window.ready=true;</script></body></html>';
function cdp(socket){let seq=0;const pending=new Map();socket.addEventListener('message',e=>{const data=JSON.parse(e.data);const item=pending.get(data.id);if(!item)return;pending.delete(data.id);data.error?item.reject(new Error(data.error.message)):item.resolve(data.result);});return (method,params={})=>new Promise((resolve,reject)=>{const id=++seq;pending.set(id,{resolve,reject});socket.send(JSON.stringify({id,method,params}));});}
test('real Chromium renders and operates the production graph controls',{timeout:40000},async()=>{
    const fx=fixture(),profile=mkdtempSync(join(tmpdir(),'gm-chrome-'));let browser,socket;
    const routes={
        '/Components/GitChanges/BranchActivity.razor.js':['Components/GitChanges/BranchActivity.razor.js','text/javascript'],
        '/js/branch-activity-renderer.mjs':['wwwroot/js/branch-activity-renderer.mjs','text/javascript'],
        '/js/branch-activity-model.mjs':['wwwroot/js/branch-activity-model.mjs','text/javascript'],
        '/bootstrap.css':['wwwroot/bootstrap/bootstrap.min.css','text/css'],
        '/app.css':['wwwroot/app.css','text/css'],
        '/activity.css':['Components/GitChanges/BranchActivity.razor.css','text/css']
    };
    const server=createServer((req,res)=>{try{
        if(req.url==='/'){res.setHeader('Content-Type','text/html');res.end(html);}
        else if(req.url==='/fixture.json'){res.setHeader('Content-Type','application/json');res.end(JSON.stringify(fx.payload));}
        else if(routes[req.url]){const [file,mime]=routes[req.url];res.setHeader('Content-Type',mime);res.end(read(file));}
        else{res.statusCode=404;res.end();}
    }catch(error){res.statusCode=500;res.end(String(error));}});
    try{
        await new Promise(r=>server.listen(0,'127.0.0.1',r));const page='http://127.0.0.1:'+server.address().port;
        browser=spawn(process.env.CHROMIUM_BIN||'chromium',['--headless','--no-sandbox','--disable-gpu','--disable-dev-shm-usage','--no-first-run','--remote-debugging-port=0','--remote-allow-origins=*','--user-data-dir='+profile,'--window-size=1360,820',page],{stdio:['ignore','ignore','pipe']});
        let logs='';browser.stderr.on('data',v=>logs+=v);let port;
        for(let i=0;i<120&&!port;i++){await sleep(50);const m=logs.match(/DevTools listening on ws:\/\/127\.0\.0\.1:(\d+)/);if(m)port=m[1];if(browser.exitCode!==null)throw new Error(logs);}
        assert.ok(port,'Chromium DevTools port');let target;
        for(let i=0;i<120&&!target;i++){const targets=await fetch('http://127.0.0.1:'+port+'/json/list').then(r=>r.json());target=targets.find(x=>x.type==='page'&&x.url.startsWith(page));if(!target)await sleep(50);}
        assert.ok(target,'correct fixture tab');
        socket=new WebSocket(target.webSocketDebuggerUrl);await new Promise((resolve,reject)=>{socket.addEventListener('open',resolve,{once:true});socket.addEventListener('error',reject,{once:true});});const call=cdp(socket);
        async function evaluate(expression){const r=await call('Runtime.evaluate',{expression,returnByValue:true,awaitPromise:true});if(r.exceptionDetails)throw new Error(JSON.stringify(r.exceptionDetails));return r.result.value;}
        for(let i=0;i<120;i++){if(await evaluate('!!window.ready'))break;await sleep(50);}
        assert.equal(await evaluate('!!window.ready'),true,JSON.stringify(await evaluate('({url:location.href,errors:window.testErrors,body:document.body?.innerText})')));
        const n=await evaluate('Number(get("cursor").max)');assert.ok(n>3);
        await evaluate('if(get("play").textContent==="Pause")get("play").click();get("cursor").value=3;get("cursor").dispatchEvent(new Event("input"));');
        assert.equal(await evaluate('get("count").textContent'), '3 / '+n);
        await evaluate('get("review").click()');
        const message=await evaluate('messages.at(-1)');
        assert.equal(message[0],'OpenReview');assert.equal(message[1],1);assert.equal(message[5],false);
        assert.ok(Object.keys(message[4]).length===fx.payload.length);
        await evaluate('get("zoom-in").click()');assert.equal(await evaluate('get("follow").getAttribute("aria-pressed")'),'false');
        await evaluate('client.search("merge side");client.nextMatch(1)');
        assert.equal(await evaluate('get("subject").textContent'),'merge side');
        await evaluate('client.search("");get("cursor").value=3;get("cursor").dispatchEvent(new Event("input"));');
        assert.equal(await evaluate('(()=>{const p=structuredClone(payload);p[0].commits=[];p[0].tip=p[0].base;return client.setHistory(2,p,[])})()'),false);
        assert.match(await evaluate('get("coverage").textContent'),/History updated/);
        await evaluate('get("live").click();get("fit").click()');await sleep(1800);
        assert.equal(await evaluate('Number(get("cursor").value)===Number(get("cursor").max)'),true);
        const frames=await evaluate('framesRequested');await sleep(250);assert.equal(await evaluate('framesRequested'),frames,'idle frame scheduling stops');
        assert.deepEqual(await evaluate('testErrors'),[]);
        const image=await call('Page.captureScreenshot',{format:'png'});mkdirSync('TestResults',{recursive:true});writeFileSync('TestResults/branch-activity-browser.png',Buffer.from(image.data,'base64'));
        await evaluate('client.dispose()');const stopped=await evaluate('framesRequested');await sleep(250);assert.equal(await evaluate('framesRequested'),stopped,'dispose stops animation');
    }finally{socket?.close();if(browser){browser.kill('SIGTERM');await new Promise(r=>{if(browser.exitCode!==null)r();else browser.once('exit',r);});}server.closeAllConnections();await new Promise(r=>server.close(r));fx.cleanup();rmSync(profile,{recursive:true,force:true});}
});
