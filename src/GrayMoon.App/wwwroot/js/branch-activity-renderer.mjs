import {BranchActivityModel} from './branch-activity-model.mjs';
const TAU=Math.PI*2, clamp=(v,a,b)=>Math.max(a,Math.min(b,v)), ease=t=>t*t*(3-2*t);
const polar=(x,y,a,r)=>({x:x+Math.cos(a)*r,y:y+Math.sin(a)*r});
const cmp=(a,b)=>a<b?-1:a>b?1:0, key=(...x)=>JSON.stringify(x);
const finite=p=>p&&Number.isFinite(p.x)&&Number.isFinite(p.y)&&Math.abs(p.x)<1e6&&Math.abs(p.y)<1e6;
const display=s=>s.replace(/[\r\n\t]/g,' ');
export function repositoryLayout(repos, previous=new Map(), dependencies=[]){
    const result=new Map(), ids=new Set(repos.map(r=>r.id)), neighbors=new Map(repos.map(r=>[r.id,new Set()]));
    for(const d of dependencies)if(ids.has(d.from)&&ids.has(d.to)&&d.from!==d.to){neighbors.get(d.from).add(d.to);neighbors.get(d.to).add(d.from);}
    const order=[], seen=new Set();
    for(const r of [...repos].sort((a,b)=>neighbors.get(b.id).size-neighbors.get(a.id).size||cmp(a.id,b.id))){
        if(seen.has(r.id))continue;const q=[r.id];seen.add(r.id);
        for(let i=0;i<q.length;i++){const id=q[i];order.push(id);for(const n of [...neighbors.get(id)].sort(cmp))if(!seen.has(n)){q.push(n);seen.add(n);}}
    }
    for(const id of order)if(finite(previous.get(id)))result.set(id,{...previous.get(id)});
    for(let i=0;i<order.length;i++){
        const id=order[i];if(result.has(id))continue;
        const spacing=270, radius=order.length<=8?Math.max(180,order.length*spacing/TAU):Math.max(1,Math.ceil(Math.sqrt((i+1)/7)))*spacing;
        let a=order.length<=8?i*TAU/Math.max(1,order.length)-Math.PI/2:i*2.399963229728653,pos=polar(0,0,a,radius);
        for(let j=0;j<64&&[...result.values()].some(p=>Math.hypot(p.x-pos.x,p.y-pos.y)<spacing*.65);j++){a+=.43;pos=polar(0,0,a,radius+Math.floor(j/12)*spacing*.5);}
        result.set(id,pos);
    }
    return result;
}
function makeTree(paths){
    const root={children:new Map(),path:'',heat:0};
    for(const p of paths){let parent=root;const parts=p.path.split('/');for(let i=0;i<parts.length;i++){
        const name=parts[i],file=i===parts.length-1,k=(file?'f:':'d:')+name;
        if(!parent.children.has(k))parent.children.set(k,{name,path:parts.slice(0,i+1).join('/'),children:new Map(),heat:0,file:file?p:null});
        const child=parent.children.get(k);child.heat+=p.heat;parent=child;
    }}return root;
}
export function buildScene(model,positions,options={}){
    const expanded=options.expanded??new Set(), max=options.maxPerRepository??220;
    const root={id:'workspace',type:'workspace',x:0,y:0,label:options.workspaceName||'Workspace',kind:'unchanged',heat:0};
    const nodes=[root],edges=[],byRepo=new Map(),byPath=new Map(),counts=new Map();
    const active=model.moment, activeRepo=active?.repoId, activePaths=new Set(active?.changes.flatMap(c=>c.status==='R'?[c.from,c.path]:[c.path])??[]);
    const prefixes=new Set(activePaths);for(const p of activePaths){let end=p.lastIndexOf('/');while(end>0){prefixes.add(p.slice(0,end));end=p.lastIndexOf('/',end-1);}}
    for(const repo of model.repositories){
        const p=positions.get(repo.id);if(!finite(p))continue;
        const all=model.paths(repo.id),paths=all.filter(n=>n.heat>0||expanded.has(repo.id));
        counts.set(repo.id,{total:all.length,visible:paths.length});
        const hub={id:key('repo',repo.id),repoId:repo.id,type:'repo',...p,label:repo.name,coverage:repo.coverage,heat:paths.reduce((a,b)=>a+b.heat,0),kind:'unchanged',active:activeRepo===repo.id};
        nodes.push(hub);byRepo.set(repo.id,hub);edges.push({from:root,to:hub});
        const tree=makeTree(paths);let remaining=max;
        function visit(parent,treeNode,angle,span,depth){
            const children=[...treeNode.children.values()].sort((a,b)=>cmp(a.path,b.path)||Number(!!a.file)-Number(!!b.file)),limit=depth===0?14:10;
            const selected=children.length>limit?children.slice().sort((a,b)=>b.heat-a.heat||cmp(a.path,b.path)).slice(0,limit):children;
            selected.sort((a,b)=>cmp(a.path,b.path));const omitted=children.length-selected.length,slots=selected.length+(omitted?1:0),step=Math.min(span/Math.max(1,slots),.6);
            for(let i=0;i<selected.length&&remaining>0;i++){
                const item=selected[i],a=angle+(i-(slots-1)/2)*step,isFile=!!item.file;
                const pos=polar(parent.x,parent.y,a,(isFile?42:60)+Math.min(15,Math.max(0,slots-2)*2));
                const node={id:isFile?item.file.id:key('folder',repo.id,item.path),repoId:repo.id,type:isFile?'file':'folder',path:item.path,...pos,label:display(item.name),heat:item.heat,kind:item.file?.kind??'unchanged',exists:item.file?.exists??true,active:repo.id===activeRepo&&(isFile?activePaths.has(item.path):prefixes.has(item.path))};
                nodes.push(node);edges.push({from:parent,to:node});byPath.set(key(repo.id,item.path),node);remaining--;
                if(!isFile&&depth<6)visit(node,item,a,Math.max(.4,span*.62),depth+1);
            }
            if(omitted&&remaining>0){const pos=polar(parent.x,parent.y,angle+(slots-1-(slots-1)/2)*step,47);const node={id:key('aggregate',repo.id,treeNode.path),repoId:repo.id,type:'aggregate',path:treeNode.path,...pos,label:'+'+omitted,kind:'unchanged',heat:0};nodes.push(node);edges.push({from:parent,to:node});remaining--;}
        }
        visit(hub,tree,Math.atan2(p.y,p.x),Math.PI*1.25,0);
    }return {nodes,edges,byRepo,byPath,counts};
}
function bounds(nodes){let l=0,t=0,r=0,b=0;if(nodes.length){l=t=Infinity;r=b=-Infinity;for(const n of nodes){l=Math.min(l,n.x);t=Math.min(t,n.y);r=Math.max(r,n.x);b=Math.max(b,n.y);}}return {x:(l+r)/2,y:(t+b)/2,width:Math.max(1,r-l),height:Math.max(1,b-t)};}
function cameraFor(nodes,w,h,margin=100,max=2.8){const b=bounds(nodes);return {x:b.x,y:b.y,z:clamp(Math.min(w/(b.width+margin*2),h/(b.height+margin*2)),.045,max)};}
const defaults={background:'#1e1e1e',border:'#3e3e42',text:'#cccccc',muted:'#929298',added:'#89d185',modified:'#ffc107',deleted:'#f48771',active:'#4fc1ff'};
function theme(canvas){const s=getComputedStyle(canvas),read=(k,d)=>s.getPropertyValue(k).trim()||d;return {background:read('--bg-primary',defaults.background),border:read('--border-color',defaults.border),text:read('--text-primary',defaults.text),muted:read('--text-secondary',defaults.muted),added:read('--success',defaults.added),modified:read('--warning',defaults.modified),deleted:read('--error',defaults.deleted),active:read('--info',defaults.active)};}
const lerp=(a,b,p)=>({x:a.x+(b.x-a.x)*p,y:a.y+(b.y-a.y)*p,z:a.z+(b.z-a.z)*p});
export function mountBranchActivity(canvas,payload,options={}){
    if(!(canvas instanceof HTMLCanvasElement))throw new TypeError('Expected canvas');
    const ctx=canvas.getContext('2d',{alpha:false});if(!ctx)throw new Error('Canvas 2D unavailable');
    let model=new BranchActivityModel(payload),positions=repositoryLayout(model.repositories,new Map(),options.dependencies),expanded=new Set(),pins=new Map();
    let scene=buildScene(model,positions,{...options,expanded}),colors=theme(canvas),font=getComputedStyle(canvas).fontFamily||'system-ui';
    let w=1,h=1,dpr=1,camera={x:0,y:0,z:1},transition=null,playing=false,follow=true,speed=1,elapsed=0,pulse=0,raf=0,last=0,dirty=true,disposed=false,drag=null,selectedRepo=null,query='',matches=[],matchIndex=-1,priorCamera=null,hidden=document.hidden,suspended=false;
    let pending=new Map(), liveMode=true, sceneMotion=null;const media=matchMedia('(prefers-reduced-motion: reduce)');let reduced=media.matches;
    const events=new AbortController(),on=(el,n,fn,o={})=>el.addEventListener(n,fn,{...o,signal:events.signal});
    const state=()=>({cursor:model.cursor,total:model.length,playing,follow,speed,vector:model.vector,moment:model.moment,selectedRepo,matchCount:matches.length,matchIndex,coverage:model.repositories,layout:Object.fromEntries(positions)});
    const emit=()=>{if(!disposed)options.onState?.(state());};
    const mark=()=>{dirty=true;kick();};
    const overview=()=>cameraFor(scene.nodes,w,h,120,1.2);
    function setCamera(next,animate=true,travel=false){
        if(reduced||!animate){camera={...next};transition=null;mark();return;}
        const from={...camera},distance=Math.hypot(next.x-from.x,next.y-from.y)*Math.min(next.z,from.z),far=travel&&distance>Math.min(w,h)*.48;
        const middle=far?{x:(from.x+next.x)/2,y:(from.y+next.y)/2,z:Math.max(.045,Math.min(from.z,next.z,w/(Math.abs(next.x-from.x)+240),h/(Math.abs(next.y-from.y)+240))*.85)}:null;
        transition={from,to:{...next},middle,elapsed:0,duration:far?1100:650};mark();
    }
    function focusEvent(){if(!follow)return;const c=model.moment;if(!c){setCamera(overview());return;}const hub=scene.byRepo.get(c.repoId);if(!hub)return;const target=cameraFor([hub,...scene.nodes.filter(n=>n.repoId===c.repoId&&n.active&&n.type!=='repo')],w,h,100,2.5);if(Math.hypot(camera.x-target.x,camera.y-target.y)*camera.z<55&&Math.abs(Math.log(camera.z/target.z))<.14)return;setCamera(target,true,true);}
    function rebuild(animate=false){
        const previous=scene;
        const old=new Map(previous.nodes.map(n=>[n.id,worldPoint(n)]));
        scene=buildScene(model,positions,{...options,expanded});
        for(const n of scene.nodes){const p=pins.get(n.id);if(p){n.x=p.x;n.y=p.y;}}
        sceneMotion=null;
        if(animate&&!reduced){
            const parent=new Map(scene.edges.map(e=>[e.to.id,e.from]));
            const starts=new Map(), born=new Set(), current=new Set(scene.nodes.map(n=>n.id));
            for(const n of scene.nodes){
                if(old.has(n.id)){starts.set(n.id,old.get(n.id));continue;}
                born.add(n.id);let ancestor=parent.get(n.id);
                while(ancestor&&!old.has(ancestor.id))ancestor=parent.get(ancestor.id);
                starts.set(n.id,ancestor?old.get(ancestor.id):{x:n.x,y:n.y});
            }
            const removed=previous.nodes.filter(n=>!current.has(n.id)&&n.type!=='workspace'&&n.type!=='repo').map(n=>({...n,...old.get(n.id)}));
            sceneMotion={starts,born,removed,elapsed:0,duration:520};
        }
        mark();
    }
    function stepTo(cursor,notify=true){const changed=cursor!==model.cursor;model.seek(cursor);rebuild(changed);pulse=reduced||!changed?0:1;elapsed=0;if(follow){if(cursor===0)setCamera(overview());else focusEvent();}if(notify)emit();}
    function stopFollow(){follow=false;transition=null;}
    function play(){if(disposed||!model.length)return;if(model.cursor===model.length)stepTo(0,false);playing=true;elapsed=0;emit();mark();}
    function pause(){playing=false;emit();mark();}
    function seek(cursor){playing=false;stepTo(clamp(Math.trunc(cursor),0,model.length));}
    function setFollow(value){follow=!!value;if(follow)focusEvent();else transition=null;emit();mark();}
    function fit(){stopFollow();setCamera(overview());emit();}
    function zoom(factor,x=w/2,y=h/2){stopFollow();const old=camera.z,z=clamp(old*factor,.045,6);camera.x+=(x-w/2)*(1/old-1/z);camera.y+=(y-h/2)*(1/old-1/z);camera.z=z;emit();mark();}
    function setSpeed(v){if(Number.isFinite(v)&&v>=.25&&v<=8){speed=v;emit();}}
    function resize(){const r=canvas.getBoundingClientRect();if(r.width<2||r.height<2)return;const first=w===1&&h===1;w=r.width;h=r.height;dpr=Math.max(1,Math.min(devicePixelRatio||1,2));canvas.width=Math.round(w*dpr);canvas.height=Math.round(h*dpr);colors=theme(canvas);if(first)camera=overview();mark();}
    function motionProgress(){return sceneMotion?ease(clamp(sceneMotion.elapsed/sceneMotion.duration,0,1)):1;}
    function worldPoint(n){const from=sceneMotion?.starts.get(n.id);if(!from)return {x:n.x,y:n.y};const p=motionProgress();return {x:from.x+(n.x-from.x)*p,y:from.y+(n.y-from.y)*p};}
    function point(n){const p=worldPoint(n);return {x:w/2+(p.x-camera.x)*camera.z,y:h/2+(p.y-camera.y)*camera.z};}
    const visible=(p,m=45)=>p.x>=-m&&p.x<=w+m&&p.y>=-m&&p.y<=h+m;
    function radius(n){return clamp((n.type==='workspace'?13:n.type==='repo'?7:n.type==='folder'?3.5:2.4)*Math.sqrt(camera.z),n.type==='repo'?4:1.5,n.type==='workspace'?16:10);}
    function line(a,b,color,width=1,alpha=1){ctx.globalAlpha=alpha;ctx.strokeStyle=color;ctx.lineWidth=width;ctx.beginPath();ctx.moveTo(a.x,a.y);ctx.lineTo(b.x,b.y);ctx.stroke();ctx.globalAlpha=1;}
    function circle(p,r,color,alpha=1){ctx.globalAlpha=alpha;ctx.fillStyle=color;ctx.beginPath();ctx.arc(p.x,p.y,r,0,TAU);ctx.fill();ctx.globalAlpha=1;}
    function label(text,p,size,color){ctx.font=size+'px '+font;ctx.textAlign='center';ctx.textBaseline='middle';ctx.fillStyle=color;ctx.fillText(text,p.x,p.y);}
    function draw(){
        dirty=false;ctx.setTransform(dpr,0,0,dpr,0,0);ctx.fillStyle=colors.background;ctx.fillRect(0,0,w,h);
        const painted=new Map();for(const n of scene.nodes)if(n.type==='repo'||n.type==='workspace'||(n.type==='file'?camera.z>.28:camera.z>.16))painted.set(n.id,point(n));
        for(const e of scene.edges){const a=painted.get(e.from.id),b=painted.get(e.to.id);if(!a||!b||!visible(a,180)&&!visible(b,180))continue;const hot=e.to.active&&pulse>0,growth=sceneMotion?.born.has(e.to.id)?motionProgress():1;line(a,b,hot?colors.active:colors.border,hot?1.4:1,(hot?.45+pulse*.55:.9)*growth);if(hot&&!reduced)circle({x:a.x+(b.x-a.x)*(1-pulse),y:a.y+(b.y-a.y)*(1-pulse)},2.6,colors.active,.85);}
        for(const d of options.dependencies??[]){const a=scene.byRepo.get(d.from),b=scene.byRepo.get(d.to);if(!a||!b||!options.showDependencies&&selectedRepo!==d.from&&selectedRepo!==d.to)continue;ctx.setLineDash([3,5]);line(point(a),point(b),colors.muted,1,.7);ctx.setLineDash([]);}
        const matching=new Set(matches.map(n=>n.id)), live=liveMode&&model.cursor===model.length, labels=[];
        if(sceneMotion){for(const n of sceneMotion.removed){const p=point(n);if(visible(p))circle(p,radius(n),colors.deleted,(1-motionProgress())*.55);}}
        for(const n of scene.nodes){const p=painted.get(n.id);if(!p||!visible(p,80))continue;const color=n.kind==='unchanged'?colors.muted:colors[n.kind],hot=n.active&&pulse>0,growth=sceneMotion?.born.has(n.id)?motionProgress():1,alpha=(query&&!matching.has(n.id)&&n.type!=='repo'&&n.type!=='workspace'?.3:n.exists===false?.45:1)*growth;
            if(n.type==='workspace'){circle(p,radius(n)+4,colors.border);circle(p,radius(n),colors.muted);circle({x:p.x+3,y:p.y-3},radius(n)*.85,colors.background);}
            else{if(hot||n.id===matches[matchIndex]?.id||n.type==='repo'&&n.repoId===selectedRepo){ctx.strokeStyle=colors.active;ctx.globalAlpha=hot?.3+pulse*.65:.8;ctx.lineWidth=1;ctx.beginPath();ctx.arc(p.x,p.y,radius(n)+5+(hot?5*(1-pulse):0),0,TAU);ctx.stroke();ctx.globalAlpha=1;}if(hot&&!reduced){ctx.shadowColor=colors.active;ctx.shadowBlur=8*pulse;}circle(p,radius(n),hot?colors.active:color,alpha);ctx.shadowBlur=0;if(n.heat>0&&!hot)circle(p,Math.max(1,radius(n)*.44),color,Math.min(.95,.35+Math.log2(n.heat+1)*.14));}
            const repo=n.type==='repo',isHub=repo||n.type==='workspace';
            if(isHub||n.type==='folder'&&camera.z>.64||n.type==='aggregate'&&camera.z>.5||n.type==='file'&&(camera.z>1.55||hot&&camera.z>.8||matching.has(n.id))){const suffix=repo&&n.coverage!=='complete'?' ('+n.coverage+')':'';labels.push({text:n.label+suffix,p:{x:p.x,y:p.y-(isHub?16:10)},size:isHub?11:9,color:hot||matching.has(n.id)?colors.text:colors.muted,priority:hot?1000:n.type==='workspace'?900:repo?600:matching.has(n.id)?800:n.type==='folder'?300:100});}
            if(live&&repo&&(pending.get(n.repoId)??0)>0)label(pending.get(n.repoId)+' pending',{x:p.x,y:p.y+17},10,colors.modified);
        }
        // High-value labels win collisions; far-away names stay readable at semantic zoom.
        const occupied=[];
        for(const item of labels.sort((a,b)=>b.priority-a.priority)){
            ctx.font=item.size+'px '+font;const width=ctx.measureText(item.text)?.width??item.text.length*item.size*.56;
            const box={l:item.p.x-width/2-3,r:item.p.x+width/2+3,t:item.p.y-item.size/2-2,b:item.p.y+item.size/2+2};
            if(box.l<2||box.r>w-2||box.t<2||box.b>h-2||occupied.some(o=>box.l<o.r&&box.r>o.l&&box.t<o.b&&box.b>o.t))continue;
            occupied.push(box);label(item.text,item.p,item.size,item.color);
        }
        if(w>300&&h>160){const mw=110,mh=70,mx=w-mw-12,my=h-mh-12,b=bounds([...scene.byRepo.values(),{x:0,y:0}]),s=Math.min((mw-16)/(b.width+90),(mh-16)/(b.height+90)),map=n=>({x:mx+mw/2+(n.x-b.x)*s,y:my+mh/2+(n.y-b.y)*s});ctx.fillStyle=colors.background;ctx.fillRect(mx,my,mw,mh);ctx.strokeStyle=colors.border;ctx.strokeRect(mx+.5,my+.5,mw,mh);ctx.save();ctx.beginPath();ctx.rect(mx+1,my+1,mw-2,mh-2);ctx.clip();for(const r of scene.byRepo.values()){line(map({x:0,y:0}),map(r),colors.border);circle(map(r),2,r.repoId===model.moment?.repoId?colors.active:colors.muted);}const v=map(camera);ctx.strokeStyle=colors.muted;ctx.strokeRect(v.x-w/camera.z*s/2,v.y-h/camera.z*s/2,w/camera.z*s,h/camera.z*s);ctx.restore();}
    }
    function kick(){if(disposed||hidden||suspended||raf)return;raf=requestAnimationFrame(frame);}
    function frame(ts){raf=0;if(disposed||hidden||suspended)return;const dt=last?Math.min(ts-last,80):0;last=ts;
        if(playing){elapsed+=dt*speed;const duration=model.cursor===0?500:clamp(1400+Math.log2(1+(model.moment?.changes.length??0))*180,1450,2800);if(elapsed>=duration){if(model.cursor<model.length)stepTo(model.cursor+1);else{playing=false;if(follow)setCamera(overview());emit();}}}
        if(transition){transition.elapsed+=dt;const t=clamp(transition.elapsed/transition.duration,0,1);camera=transition.middle?(t<.5?lerp(transition.from,transition.middle,ease(t*2)):lerp(transition.middle,transition.to,ease(t*2-1))):lerp(transition.from,transition.to,ease(t));if(t>=1)transition=null;dirty=true;}
        if(pulse>0){pulse=Math.max(0,pulse-dt/900);dirty=true;}
        if(sceneMotion){sceneMotion.elapsed+=dt;if(sceneMotion.elapsed>=sceneMotion.duration)sceneMotion=null;dirty=true;}
        if(dirty)draw();if(playing||transition||sceneMotion||pulse>0||dirty)kick();else last=0;
    }
    function hit(x,y){let found=null,best=19;for(const n of scene.nodes){if(n.type==='workspace'||n.type==='file'&&camera.z<=.28)continue;const p=point(n),d=Math.hypot(x-p.x,y-p.y);if(d<best){found=n;best=d;}}return found;}
    function xy(e){const r=canvas.getBoundingClientRect();return {x:e.clientX-r.left,y:e.clientY-r.top};}
    on(canvas,'pointerdown',e=>{if(e.button!==0||drag)return;const p=xy(e),node=hit(p.x,p.y);stopFollow();drag={pointer:e.pointerId,...p,camera:{...camera},node,origin:node?{x:node.x,y:node.y}:null,moved:false};canvas.setPointerCapture(e.pointerId);canvas.style.cursor='grabbing';emit();});
    on(canvas,'pointermove',e=>{if(!drag||e.pointerId!==drag.pointer)return;const p=xy(e),dx=p.x-drag.x,dy=p.y-drag.y;if(Math.hypot(dx,dy)>3)drag.moved=true;if(drag.node){const pos={x:drag.origin.x+dx/camera.z,y:drag.origin.y+dy/camera.z};if(drag.node.type==='repo'){const old=positions.get(drag.node.repoId);positions.set(drag.node.repoId,pos);for(const [id,p] of pins)if(p.repoId===drag.node.repoId)pins.set(id,{...p,x:p.x+pos.x-old.x,y:p.y+pos.y-old.y});}else pins.set(drag.node.id,{...pos,repoId:drag.node.repoId});rebuild();}else{camera.x=drag.camera.x-dx/camera.z;camera.y=drag.camera.y-dy/camera.z;mark();}});
    function end(e,cancel=false){if(!drag||e.pointerId!==drag.pointer)return;if(!cancel&&!drag.moved&&drag.node){selectedRepo=drag.node.repoId;if(drag.node.type==='repo'){expanded.has(selectedRepo)?expanded.delete(selectedRepo):expanded.add(selectedRepo);rebuild();}else if(drag.node.type==='file')options.onFile?.(selectedRepo,drag.node.path);}drag=null;canvas.style.cursor='grab';if(canvas.hasPointerCapture(e.pointerId))canvas.releasePointerCapture(e.pointerId);mark();emit();}
    on(canvas,'pointerup',e=>end(e));on(canvas,'pointercancel',e=>end(e,true));on(canvas,'lostpointercapture',e=>end(e,true));
    on(canvas,'wheel',e=>{e.preventDefault();const p=xy(e);zoom(Math.exp(-clamp(e.deltaY,-600,600)*.0015),p.x,p.y);},{passive:false});
    on(canvas,'keydown',e=>{if(!['ArrowUp','ArrowDown','ArrowLeft','ArrowRight','+','=','-','0',' '].includes(e.key))return;e.preventDefault();if(e.key==='+'||e.key==='=')zoom(1.2);else if(e.key==='-')zoom(1/1.2);else if(e.key==='0')fit();else if(e.key===' ')playing?pause():play();else{stopFollow();camera.x+=({'ArrowLeft':-1,'ArrowRight':1}[e.key]??0)*50/camera.z;camera.y+=({'ArrowUp':-1,'ArrowDown':1}[e.key]??0)*50/camera.z;mark();emit();}});
    on(document,'visibilitychange',()=>{hidden=document.hidden;if(hidden){if(raf)cancelAnimationFrame(raf);raf=0;last=0;}else mark();});
    on(media,'change',()=>{reduced=media.matches;if(reduced){if(transition)camera=transition.to;transition=null;sceneMotion=null;pulse=0;}mark();});
    const observer=new ResizeObserver(resize);observer.observe(canvas);canvas.style.cursor='grab';resize();
    function search(text){const q=String(text??'').trim().toLowerCase();if(q&&!query)priorCamera={...camera};query=q;matchIndex=-1;matches=[];if(!q){if(priorCamera){stopFollow();setCamera(priorCamera);priorCamera=null;}emit();mark();return 0;}for(const r of model.repositories)if(r.name.toLowerCase().includes(q)||model.paths(r.id).some(p=>p.path.toLowerCase().includes(q)))expanded.add(r.id);rebuild();matches=scene.nodes.filter(n=>n.label.toLowerCase().includes(q)||n.path?.toLowerCase().includes(q));
        const visibleKeys=new Set(matches.filter(n=>n.path).map(n=>key(n.repoId,n.path)));
        for(let i=0;i<model.events.length;i++){
            const c=model.events[i],hit=c.changes.find(ch=>ch.path.toLowerCase().includes(q)||ch.from.toLowerCase().includes(q));
            if(c.subject.toLowerCase().includes(q)||c.author.toLowerCase().includes(q)||(hit&&!visibleKeys.has(key(c.repoId,hit.path))))matches.push({id:key('event',c.repoId,c.sha),eventIndex:i+1,repoId:c.repoId,path:hit?.path,label:c.subject});
        }
        mark();emit();return matches.length;}
    function nextMatch(direction=1){if(!matches.length)return;matchIndex=(matchIndex+direction+matches.length)%matches.length;const m=matches[matchIndex];stopFollow();let node=m;if(m.eventIndex){playing=false;stepTo(m.eventIndex,false);selectedRepo=m.repoId;node=scene.byPath.get(key(m.repoId,m.path))??scene.byRepo.get(m.repoId);options.onSearchNavigate?.();}if(node)setCamera({x:node.x,y:node.y,z:clamp(Math.max(camera.z,1.6),.2,3)},true,true);emit();}
    function replace(payload,policy={}){const next=new BranchActivityModel(payload),old=model.moment,wasEnd=model.cursor===model.length,wasPlaying=playing,oldVector=model.vector,candidate=old?next.indexOf(old.repoId,old.sha):0;
        if(candidate>0||!old)next.seek(candidate);
        const v=next.vector,restored=(!old||candidate>0)&&Object.keys(v).length===Object.keys(oldVector).length&&Object.keys(v).every(k=>v[k]===oldVector[k]);
        if(!restored&&!policy.allowReset)return {restored:false,pending:true,cursor:model.cursor};
        if(!restored)next.seek(policy.live?next.length:0);
        model=next;positions=repositoryLayout(model.repositories,positions,options.dependencies);expanded=new Set([...expanded].filter(id=>positions.has(id)));playing=restored&&wasPlaying;elapsed=0;matches=[];matchIndex=-1;rebuild();if(query)search(query);if(policy.live&&wasEnd&&restored&&model.cursor<model.length)playing=true;if(!restored&&follow)setCamera(overview());mark();emit();return {restored,pending:false,cursor:model.cursor};
    }
    function snapshot(){return {version:1,vector:model.vector,moment:model.moment?{repoId:model.moment.repoId,sha:model.moment.sha}:null,camera:{...camera},layout:Object.fromEntries(positions),pins:Object.fromEntries(pins),expanded:[...expanded],follow,speed,selectedRepo};}
    function restore(s){if(!s||s.version!==1)return false;for(const [id,p] of Object.entries(s.layout??{}))if(positions.has(id)&&finite(p))positions.set(id,p);pins=new Map(Object.entries(s.pins??{}).filter(([,p])=>finite(p)).slice(0,2000));expanded=new Set((s.expanded??[]).filter(id=>positions.has(id)));const i=s.moment?model.indexOf(s.moment.repoId,s.moment.sha):0;if(i||!s.moment){model.seek(i);const v=model.vector;if(Object.keys(v).length!==Object.keys(s.vector??{}).length||Object.keys(v).some(k=>v[k]!==s.vector[k]))model.seek(model.length);}else model.seek(model.length);if(finite(s.camera)&&Number.isFinite(s.camera.z))camera={...s.camera,z:clamp(s.camera.z,.045,6)};follow=s.follow!==false;speed=clamp(Number(s.speed)||1,.25,8);selectedRepo=positions.has(s.selectedRepo)?s.selectedRepo:null;rebuild();emit();return true;}
    function suspend(value){suspended=!!value;if(suspended){if(raf)cancelAnimationFrame(raf);raf=0;last=0;playing=false;emit();}else{resize();mark();}}
    function dispose(){if(disposed)return;disposed=true;events.abort();observer.disconnect();if(raf)cancelAnimationFrame(raf);raf=0;if(drag&&canvas.hasPointerCapture(drag.pointer))canvas.releasePointerCapture(drag.pointer);drag=null;}
    emit();
    return {state,play,pause,seek,setSpeed,setFollow,fit,zoomIn:()=>zoom(1.25),zoomOut:()=>zoom(.8),search,nextMatch,replace,dispose,snapshot,restore,suspend,review:cumulative=>model.review(cumulative),setPending:counts=>{pending=new Map(Object.entries(counts??{}));mark();},setLive:value=>{liveMode=!!value;mark();},setDependencies:value=>{options.dependencies=value??[];positions=repositoryLayout(model.repositories,positions,options.dependencies);rebuild();},showDependencies:value=>{options.showDependencies=!!value;mark();},resetLayout:()=>{pins.clear();positions=repositoryLayout(model.repositories,new Map(),options.dependencies);rebuild();fit();}};
}
