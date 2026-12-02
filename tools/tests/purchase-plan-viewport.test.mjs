import assert from 'node:assert/strict';
import {readFile} from 'node:fs/promises';
const frames=new Map();let next=0;
globalThis.requestAnimationFrame=fn=>{frames.set(++next,fn);return next;};globalThis.cancelAnimationFrame=id=>frames.delete(id);
const flush=async()=>{for(const [id,fn] of [...frames]){frames.delete(id);fn();}await Promise.resolve();await Promise.resolve();};
const observers=[];globalThis.ResizeObserver=class{constructor(fn){this.fn=fn;observers.push(this);}observe(){}disconnect(){this.disposed=true;}};
globalThis.matchMedia=()=>({matches:true});
class Surface {
 constructor(width){this.clientWidth=width;this.clientHeight=480;this.scrollWidth=8500;this.scrollLeft=0;this.scrollTop=0;this.events=new Map();}
 addEventListener(n,fn){this.events.set(n,fn);}removeEventListener(n){this.events.delete(n);}querySelector(){return null;}
 scrollBy({left}){this.scrollLeft+=left;this.events.get('scroll')?.();}
}
const classes=new Set();const viewport=new Surface(1100),bar=new Surface(660);bar.firstElementChild={style:{}};
const root={classList:{add:n=>classes.add(n),remove:n=>classes.delete(n)},events:new Map(),querySelector:s=>s.includes('data-grid')?viewport:bar,querySelectorAll:()=>[],addEventListener(n,fn){this.events.set(n,fn);},removeEventListener(n){this.events.delete(n);},contains:()=>true};
const code=await readFile(new URL('../../src/06_Web/AMES.Web/wwwroot/js/purchase-plan-viewport.js',import.meta.url),'utf8');
const {sync,detach,visibleRange,move}=await import(`data:text/javascript;base64,${Buffer.from(code).toString('base64')}`);
assert.deepEqual(visibleRange([0,116,432,548],130,200),[1,2]);assert.deepEqual(visibleRange([0],0,480),[0,0]);
const calls=[];const dotnet={invokeMethodAsync:async(...args)=>{calls.push(args);return 'formula';}};
let options={revision:1,offsets:Array.from({length:67},(_,i)=>i*116),columnCount:89,columnWidth:90,rowStart:0,rowEnd:7,columnStart:0,columnEnd:10,reset:false,resetHorizontal:false};
sync(root,dotnet,options);await flush();assert.equal(calls.length,1,'Initial geometry is measured once');
sync(root,dotnet,options);await flush();assert.equal(calls.length,1,'Unchanged render does not call the server');
viewport.scrollTop=30;viewport.events.get('scroll')();await flush();assert.equal(calls.length,1,'Overscan handles nearby scroll locally');
viewport.scrollTop=7000;viewport.scrollLeft=7400;viewport.events.get('scroll')();await flush();assert.equal(calls.length,2);
assert.equal(calls[1][0],'SetViewport');assert.equal(calls[1][1],7000);assert.equal(bar.scrollLeft,7400);
bar.scrollLeft=0;bar.events.get('scroll')();await flush();assert.equal(viewport.scrollLeft,0);
move(root,1);await flush();assert.ok(viewport.scrollLeft>0);
const prior=calls.length;
// A queued scroll keeps only the latest geometry after the pending window is received.
let resolve;dotnet.invokeMethodAsync=(...args)=>{calls.push(args);return new Promise(r=>resolve=r);};
viewport.scrollTop=6000;viewport.events.get('scroll')();await flush();viewport.scrollTop=5000;viewport.events.get('scroll')();await flush();assert.equal(calls.length,prior+1);
options={...options,rowStart:49,rowEnd:58};sync(root,dotnet,options);resolve();await flush();assert.equal(calls.length,prior+2);
resolve();await flush();
detach(root);assert.equal(viewport.events.size,0);assert.equal(bar.events.size,0);assert.equal(root.events.size,0);assert.equal(observers.length,1);assert.ok(observers[0].disposed);
console.log('PASS measured variable rows, bounded scroll calls, continuous scrollbar, one in-flight viewport update, latest scroll replay and cleanup');
