// Isolated Git fixtures; no production App filesystem access.
import {execFileSync} from 'node:child_process';
import {mkdtempSync,writeFileSync,mkdirSync,renameSync,rmSync,copyFileSync,chmodSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join,dirname} from 'node:path';
const git=(cwd,args,env={})=>execFileSync('git',['--no-optional-locks','-c','core.quotepath=false',...args],{cwd,encoding:'utf8',env:{...process.env,...env},maxBuffer:32*1024*1024});
const trim=(cwd,args)=>git(cwd,args).trim();
const meta=(cwd,ref)=>{const [sha,parents,time,author,subject]=git(cwd,['show','-s','--format=%H%x00%P%x00%ct%x00%an%x00%s',ref]).trimEnd().split('\0');return {sha,parent:parents.split(' ')[0]||null,time:Number(time)*1000,author,subject};};
export function tree(cwd,sha){if(!sha)return [];return git(cwd,['ls-tree','-r','-z',sha]).split('\0').filter(Boolean).map(t=>{const i=t.indexOf('\t');const [mode,,oid]=t.slice(0,i).split(' ');return {path:t.slice(i+1),oid,mode};});}
export function rawChanges(cwd,from,to){const args=['diff-tree','--no-commit-id','-r','--raw','-z','--no-abbrev','--find-renames','--find-copies','--find-copies-harder'];const fields=git(cwd,[...args,...(from?[from,to]:['--root',to]),'--']).split('\0');const changes=[];for(let i=0;i<fields.length&&fields[i];){const [oldMode,newMode,oldOid,newOid,code]=fields[i++].slice(1).split(' ');const status=code[0];const p=fields[i++],two=status==='R'||status==='C';const path=two?fields[i++]:p;changes.push({status,path,...(two?{oldPath:p}:{}),before:oldMode==='000000'?null:{mode:oldMode,oid:oldOid},after:newMode==='000000'?null:{mode:newMode,oid:newOid}});}return changes;}
export function readFixture(cwd,id,name,base,tip){const revs=git(cwd,['rev-list','--first-parent','--reverse',base?base+'..'+tip:tip]).trim().split('\n').filter(Boolean);const commits=revs.map(r=>{const c=meta(cwd,r);return {...c,changes:rawChanges(cwd,c.parent,c.sha)};});return {id,name,base,tip,coverage:'complete',baseline:tree(cwd,base),commits};}
export function fixture(){const root=mkdtempSync(join(tmpdir(),'gm-branch-activity-fixture-'));let count=0;function repo(name){const cwd=join(root,name);mkdirSync(cwd);git(cwd,['init','-q','-b','main']);git(cwd,['config','user.name','Fixture']);git(cwd,['config','user.email','fixture@example.invalid']);git(cwd,['config','core.autocrlf','false']);return cwd;}
function write(cwd,path,value){const f=join(cwd,path);mkdirSync(dirname(f),{recursive:true});writeFileSync(f,value);}
function commit(cwd,message,offset=++count){git(cwd,['add','-A','--','.']);const date=new Date(Date.UTC(2025,0,1,0,0,offset)).toISOString();git(cwd,['commit','-qm',message],{GIT_AUTHOR_DATE:date,GIT_COMMITTER_DATE:date});return trim(cwd,['rev-parse','HEAD']);}
const a=repo('GrayMoon'),b=repo('GrayMoon.Desktop'),c=repo('GrayMoon.Skills');
write(a,'src/base.cs','baseline\n');write(a,'src/unchanged.cs','untouched\n');write(a,'src/remove.txt','remove this\n');write(a,'src/revert.txt','original\n');const abase=commit(a,'base');
write(b,'Shell/base.xaml','original\n');const bbase=commit(b,'base');
write(c,'plugins/plugin.json','{}\n');const cbase=commit(c,'base');
write(a,'src/新 file\nline.cs','weird name\n');write(a,'src/revert.txt','temporary\n');const a1=commit(a,'add and edit',30);
write(b,'Shell/MainWindow.xaml','shell update\n');const b1=commit(b,'shell change',25);
renameSync(join(a,'src/base.cs'),join(a,'src/renamed.cs'));rmSync(join(a,'src/remove.txt'));write(a,'src/revert.txt','original\n');const a2=commit(a,'rename, delete, revert',5);
copyFileSync(join(a,'src/renamed.cs'),join(a,'src/copied.cs'));chmodSync(join(a,'src/renamed.cs'),0o755);const a3=commit(a,'copy and mode change',35);
git(a,['branch','side']);write(a,'src/main.cs','first parent\n');const a4=commit(a,'first parent change',40);git(a,['checkout','-q','side']);write(a,'src/side.cs','side branch\n');const side=commit(a,'side change',41);git(a,['checkout','-q','main']);git(a,['merge','--no-ff','-qm','merge side','side'],{GIT_AUTHOR_DATE:'2025-01-01T00:00:42Z',GIT_COMMITTER_DATE:'2025-01-01T00:00:42Z'});const atip=trim(a,['rev-parse','HEAD']);
write(c,'plugins/plugin.json','{"name":"graymoon"}\n');const c1=commit(c,'plugin update',45);
const payload=[readFixture(a,'a','GrayMoon',abase,atip),readFixture(b,'b','GrayMoon.Desktop',bbase,b1),readFixture(c,'c','GrayMoon.Skills',cbase,c1),{id:'d',name:'GrayMoon.Website',base:null,tip:null,coverage:'complete',baseline:[],commits:[]},{id:'e',name:'libgit2sharp',base:null,tip:null,coverage:'unavailable',baseline:[],commits:[]}];
return {root,payload,paths:{a,b,c},ids:{abase,a1,a2,a3,a4,atip,bbase,b1,cbase,c1,side},cleanup:()=>rmSync(root,{recursive:true,force:true})};}
