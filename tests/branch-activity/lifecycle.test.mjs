// A deterministic Canvas/DOM double verifies scheduling and cleanup, not real browser rendering.
import test from 'node:test';
import assert from 'node:assert/strict';
import {mountBranchActivity} from '../../src/GrayMoon.App/wwwroot/js/branch-activity-renderer.mjs';
import {fixture} from './git-fixture.mjs';
const fx=fixture();test.after(fx.cleanup);
const noop=()=>{};
class FakeCanvas extends EventTarget {
    constructor(){super();this.style={};this.tabIndex=-1;this.captures=new Set();this.paints=0;this.ctx=new Proxy({}, {get:(o,k)=>o[k]??(k==='fillRect'?()=>this.paints++:noop)});}
    getContext(){return this.ctx;}
    getBoundingClientRect(){return {width:900,height:480,left:0,top:0};}
    setPointerCapture(p){this.captures.add(p);}
    hasPointerCapture(p){return this.captures.has(p);}
    releasePointerCapture(p){this.captures.delete(p);}
}
function harness(){let next=1,t=0;const jobs=new Map();const media=new EventTarget();media.matches=false;let observers=0;
    globalThis.HTMLCanvasElement=FakeCanvas;globalThis.document=new EventTarget();document.hidden=false;
    globalThis.matchMedia=()=>media;globalThis.getComputedStyle=()=>({fontFamily:'system-ui',getPropertyValue:()=>''});globalThis.devicePixelRatio=1;
    globalThis.ResizeObserver=class{observe(){observers++;}disconnect(){observers--;}};
    globalThis.requestAnimationFrame=f=>{const id=next++;jobs.set(id,f);return id;};globalThis.cancelAnimationFrame=id=>jobs.delete(id);
    const canvas=new FakeCanvas(),states=[];const graph=mountBranchActivity(canvas,fx.payload,{onState:s=>states.push(s)});
    function advance(ms){const end=t+ms;while(t<end){t+=16;const pending=[...jobs.values()];jobs.clear();for(const f of pending)f(t);}}
    function pointer(name,props){const e=new Event(name);Object.assign(e,props);canvas.dispatchEvent(e);}
    return {canvas,states,graph,advance,pointer,jobs,observerCount:()=>observers,media};
}
test('idle draws once, replay advances and ends; callbacks are not per-frame',()=>{const h=harness();h.advance(200);assert.ok(h.canvas.paints);assert.equal(h.jobs.size,0);const count=h.states.length;h.graph.setSpeed(8);h.graph.play();h.advance(10000);assert.equal(h.graph.state().cursor,h.graph.state().total);assert.equal(h.graph.state().playing,false);assert.equal(h.jobs.size,0);assert.ok(h.states.length-count<h.graph.state().total+8);h.graph.dispose();assert.equal(h.observerCount(),0);});
test('manual pan and zoom suspend camera follow, repository dragging preserves graph position',()=>{const h=harness();h.advance(32);const before=h.graph.state().layout;h.graph.zoomIn();assert.equal(h.graph.state().follow,false);h.graph.setFollow(true);h.graph.fit();h.advance(1000);const original=h.graph.state().layout;const vals=Object.values(original);let minx=0,maxx=0,miny=0,maxy=0;for(const p of vals){minx=Math.min(minx,p.x);maxx=Math.max(maxx,p.x);miny=Math.min(miny,p.y);maxy=Math.max(maxy,p.y);}const z=Math.min(900/(Math.max(1,maxx-minx)+240),480/(Math.max(1,maxy-miny)+240),1.2);const p=original.a,x=450+(p.x-(minx+maxx)/2)*z,y=240+(p.y-(miny+maxy)/2)*z;h.pointer('pointerdown',{pointerId:1,button:0,clientX:x,clientY:y});h.pointer('pointermove',{pointerId:1,clientX:x+45,clientY:y+20});h.pointer('pointerup',{pointerId:1,clientX:x+45,clientY:y+20});assert.notDeepEqual(h.graph.state().layout.a,before.a);assert.equal(h.canvas.captures.size,0);assert.equal(h.graph.state().follow,false);h.graph.dispose();});
test('same history preserves exact revision vector; rewritten moment is explicitly rejected',()=>{const h=harness();h.graph.seek(3);const v=h.graph.state().vector;assert.equal(h.graph.replace(structuredClone(fx.payload)).restored,true);assert.deepEqual(h.graph.state().vector,v);const p=structuredClone(fx.payload);p[0].commits=[];p[0].tip=p[0].base;const old=h.graph.replace(p);assert.equal(old.restored,false);assert.equal(old.pending,true);assert.deepEqual(h.graph.state().vector,v);const adopted=h.graph.replace(p,{allowReset:true});assert.equal(adopted.pending,false);assert.equal(h.graph.state().cursor,0);h.graph.dispose();});
test('visibility and disposal cancel pending frames and remove listeners',()=>{const h=harness();h.graph.play();h.advance(200);assert.ok(h.jobs.size);document.hidden=true;document.dispatchEvent(new Event('visibilitychange'));assert.equal(h.jobs.size,0);const c=h.graph.state().cursor;h.advance(5000);assert.equal(h.graph.state().cursor,c);document.hidden=false;document.dispatchEvent(new Event('visibilitychange'));assert.ok(h.jobs.size);h.graph.dispose();assert.equal(h.jobs.size,0);document.dispatchEvent(new Event('visibilitychange'));h.advance(500);assert.equal(h.jobs.size,0);assert.equal(h.observerCount(),0);});
