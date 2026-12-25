// Deterministic, immutable revision-scoped playback. No Git, network or mutable checkout access.
const sha = /^(?:[0-9a-f]{40}|[0-9a-f]{64})$/;
const modes = new Set(['100644', '100755', '120000', '160000']);
const codes = new Set(['A', 'M', 'D', 'R', 'C', 'T']);
const coverage = new Set(['complete', 'partial', 'unavailable']);
const compareText = (a, b) => a < b ? -1 : a > b ? 1 : 0;
const check = (ok, message) => { if (!ok) throw new Error(message); };
const validPath = p => typeof p === 'string' && p.length > 0 && !p.includes('\0') && !p.startsWith('/') && p.split('/').every(s => s && s !== '.' && s !== '..');
const validOid = o => typeof o === 'string' && sha.test(o) && !/^0+$/.test(o);
const object = v => { check(v && validOid(v.oid) && modes.has(v.mode), 'Invalid Git object'); return Object.freeze({oid:v.oid,mode:v.mode}); };
const same = (a,b) => !!a && !!b && a.oid === b.oid && a.mode === b.mode;
const identity = (...parts) => JSON.stringify(parts);
const entry = (obj, id) => Object.freeze({...obj, id});
function normalizeRepository(raw) {
    check(raw && typeof raw.id === 'string' && raw.id && typeof raw.name === 'string', 'Invalid repository');
    check(coverage.has(raw.coverage), 'Invalid coverage');
    check(raw.base === null || validOid(raw.base), 'Invalid base');
    check(raw.tip === null || validOid(raw.tip), 'Invalid tip');
    check(Array.isArray(raw.baseline) && Array.isArray(raw.commits), 'Invalid history payload');
    check(raw.coverage !== 'unavailable' || (!raw.baseline.length && !raw.commits.length), 'Unavailable history must not contain claimed data');
    check(raw.base !== null || !raw.baseline.length, 'Empty base cannot contain paths');
    const baseline = new Map();
    for (const item of raw.baseline) {
        check(validPath(item.path) && !baseline.has(item.path), 'Invalid or duplicate baseline path');
        baseline.set(item.path, entry(object(item), identity(raw.id,'base',item.path)));
    }
    let parent = raw.base;
    const commits = [], seen = new Set();
    for (const c of raw.commits) {
        check(validOid(c.sha) && !seen.has(c.sha) && c.sha !== raw.base && c.parent === parent, 'Non-contiguous first-parent spine');
        const time = typeof c.time === 'number' ? c.time : Date.parse(c.time);
        check(Number.isFinite(time) && Array.isArray(c.changes), 'Invalid commit metadata');
        seen.add(c.sha); parent = c.sha;
        const changes = c.changes.map(x => {
            check(codes.has(x.status) && validPath(x.path), 'Invalid file change');
            const from = x.status === 'R' || x.status === 'C' ? x.oldPath : x.path;
            check(validPath(from) && (!(x.status === 'R' || x.status === 'C') || from !== x.path), 'Invalid source path');
            const before = x.status === 'A' ? null : object(x.before);
            const after = x.status === 'D' ? null : object(x.after);
            check(x.status !== 'A' || x.before == null, 'Added path has before object');
            check(x.status !== 'D' || x.after == null, 'Deleted path has after object');
            return Object.freeze({status:x.status,path:x.path,from,before,after});
        });
        commits.push(Object.freeze({repoId:raw.id,sha:c.sha,parent:c.parent,time,author:String(c.author ?? ''),subject:String(c.subject ?? ''),changes:Object.freeze(changes)}));
    }
    check(raw.coverage !== 'complete' || parent === raw.tip, 'Complete history does not reach tip');
    return {id:raw.id,name:raw.name,base:raw.base,tip:raw.tip,coverage:raw.coverage,error:raw.error??null,baseline,commits};
}
function mergeSpines(repos) {
    const heap=[];
    const earlier=(a,b)=>a.c.time-b.c.time || compareText(a.r.id,b.r.id) || compareText(a.c.sha,b.c.sha);
    function push(x){let i=heap.length;heap.push(x);while(i){const p=(i-1)>>1;if(earlier(heap[p],x)<=0)break;heap[i]=heap[p];i=p;}heap[i]=x;}
    function pop(){const top=heap[0],x=heap.pop();if(heap.length){let i=0;while(i*2+1<heap.length){let j=i*2+1;if(j+1<heap.length&&earlier(heap[j+1],heap[j])<0)j++;if(earlier(x,heap[j])<=0)break;heap[i]=heap[j];i=j;}heap[i]=x;}return top;}
    for(const r of repos)if(r.commits.length)push({r,i:0,c:r.commits[0]});
    const events=[];while(heap.length){const {r,i,c}=pop();events.push(c);if(i+1<r.commits.length)push({r,i:i+1,c:r.commits[i+1]});}return Object.freeze(events);
}
function buildDelta(repo, commit, files) {
    const touched=new Set(), removed=new Set(), written=new Map();
    for(const ch of commit.changes){
        const {status,path,from,before}=ch;
        touched.add(path);if(status==='R')touched.add(from);
        if(before)check(same(files.get(from),before),'Parent tree mismatch at '+from+' ('+commit.sha+')');
        if(status==='D'||status==='R'||status==='M'||status==='T'){
            check(!removed.has(from),'Duplicate removal');removed.add(from);
        }
        if(ch.after){check(!written.has(path),'Duplicate destination');written.set(path,ch);}
    }
    for(const [p,ch] of written){
        check(!files.has(p)||removed.has(p),'Destination exists in parent: '+p);
        const source=files.get(ch.from);
        const id=ch.status==='A'||ch.status==='C' ? identity(repo.id,commit.sha,p) : source.id;
        written.set(p,entry(ch.after,id));
    }
    return [...touched].map(path=>({path,before:files.get(path)??null,after:written.get(path)??(removed.has(path)?null:files.get(path)??null)}));
}
function applyDelta(files,delta,forward){for(const d of delta){const v=forward?d.after:d.before;if(v)files.set(d.path,v);else files.delete(d.path);}}
export class BranchActivityModel {
    #repos;#states;#deltas;#events;#cursor=0;
    constructor(payload){
        check(Array.isArray(payload),'Expected repositories');
        this.#repos=new Map();this.#states=new Map();
        for(const raw of payload){const r=normalizeRepository(raw);check(!this.#repos.has(r.id),'Duplicate repository identity');this.#repos.set(r.id,r);this.#states.set(r.id,{files:new Map(r.baseline),heat:new Map(),revision:r.base});}
        this.#events=mergeSpines(this.#repos.values());this.#deltas=[];
        for(const c of this.events){const r=this.#repos.get(c.repoId),state=this.#states.get(c.repoId),delta=buildDelta(r,c,state.files);this.#deltas.push(delta);applyDelta(state.files,delta,true);}
        for(const [id,r] of this.#repos)this.#states.set(id,{files:new Map(r.baseline),heat:new Map(),revision:r.base});
    }
    get events(){return this.#events;}
    get cursor(){return this.#cursor;}
    get length(){return this.events.length;}
    get repositories(){return [...this.#repos.values()].map(({id,name,base,tip,coverage,error})=>({id,name,base,tip,coverage,error}));}
    get moment(){return this.#cursor?this.events[this.#cursor-1]:null;}
    get vector(){return Object.fromEntries([...this.#states].map(([id,s])=>[id,s.revision]));}
    indexOf(repoId,commitSha){return this.events.findIndex(c=>c.repoId===repoId&&c.sha===commitSha)+1;}
    seek(cursor){
        check(Number.isInteger(cursor)&&cursor>=0&&cursor<=this.length,'Cursor outside history');
        while(this.#cursor!==cursor){const forward=cursor>this.#cursor,i=forward?this.#cursor:this.#cursor-1,c=this.events[i],s=this.#states.get(c.repoId),delta=this.#deltas[i];applyDelta(s.files,delta,forward);for(const d of delta){const n=(s.heat.get(d.path)||0)+(forward?1:-1);if(n)s.heat.set(d.path,n);else s.heat.delete(d.path);}s.revision=forward?c.sha:c.parent;this.#cursor+=forward?1:-1;}
        return this;
    }
    paths(id){
        const r=this.#repos.get(id),s=this.#states.get(id);check(r&&s,'Unknown repository');
        const result=[];
        for(const [path,current] of s.files){const base=r.baseline.get(path),heat=s.heat.get(path)||0;result.push({path,id:current.id,oid:current.oid,mode:current.mode,exists:true,kind:!base?'added':same(base,current)?'unchanged':'modified',heat});}
        for(const [path,heat] of s.heat){if(s.files.has(path))continue;const base=r.baseline.get(path);result.push({path,id:identity(id,'tombstone',path),exists:false,kind:base?'deleted':'unchanged',heat});}
        return result;
    }
    cumulative(id){return this.paths(id).filter(p=>p.kind!=='unchanged');}
    review(cumulative=false){
        if(!cumulative){const c=this.moment;return c?[{id:c.repoId,revision:c.sha,changes:c.changes.map(x=>({path:x.path,oldPath:x.from===x.path?null:x.from,status:x.status}))}]:[];}
        return this.repositories.map(r=>({id:r.id,revision:this.#states.get(r.id).revision,changes:this.cumulative(r.id).map(p=>({path:p.path,status:({added:'A',deleted:'D',modified:'M'})[p.kind]}))})).filter(r=>r.changes.length);
    }
}
