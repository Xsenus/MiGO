import assert from "node:assert/strict";
import test from "node:test";
import { tariffJournal } from "../app/club/tariffs/tariff-recovery.ts";

const uuid=n=>"40000000-0000-0000-0000-"+String(n).padStart(12,"0");
const plan={actor:"owner",run:uuid(1),revision:8,canEdit:true,tariffPartition:uuid(2)};
const ref={action:"add",key:uuid(3),revision:8};
const fresh={...plan,run:uuid(4),revision:23};
const reply={...fresh,key:ref.key,saved:9,lookup:"add"};
function fixture() {
  const values=new Map();
  const storage={getItem:k=>values.get(k)??null,setItem:(k,v)=>values.set(k,v),removeItem:k=>values.delete(k)};
  return {values,open:(p=plan)=>tariffJournal(p,()=>storage)};
}

test("each editor and venue retains only the original reference",()=>{
  for (const action of ["policy","add","reprice","stop"]) {
    const {open,values}=fixture();
    const item={...ref,action};
    open().stage({...item,policy:{sameDay:true},run:plan.run,band:{price:150000}});
    assert.deepEqual([...values.values()],[JSON.stringify(item)]);
    assert.deepEqual(open(fresh).load(),item);
    assert.equal(open({...fresh,actor:"admin"}).load(),undefined);
    assert.equal(open({...fresh,tariffPartition:uuid(6)}).load(),undefined);
    assert.throws(()=>open().stage(item));
    assert.throws(()=>open().clear({...item,key:uuid(5)}));
    open(fresh).clear(item);
    assert.equal(values.size,0);
  }
});

test("wrong author, version, action, publication or run never consumes a reference",()=>{
  const {open}=fixture();
  open().stage(ref);
  for (const patch of [{actor:"admin"},{run:plan.run},{tariffPartition:uuid(6)},{lookup:"stop"},{revision:24},
    {saved:10},{saved:undefined},{saved:8},{key:uuid(6)}]) {
    assert.throws(()=>open(fresh).resolve(ref,{...reply,...patch}));
    assert.deepEqual(open().load(),ref);
  }
  const empty={...reply,saved:null};
  const {dismiss}=open(fresh).resolve(ref,empty);
  for (const patch of [{partition:uuid(7)},{run:plan.run},{key:uuid(7)}])
    assert.ok(open(fresh).resolve(ref,empty,{...dismiss,...patch}).dismiss);
  assert.match(open(fresh).resolve(ref,reply,dismiss).text,/9.*23/);
  assert.equal(open().load(),undefined);
});

test("missing rights, damaged records or unavailable storage prevent a new publication",()=>{
  const {open,values}=fixture();
  for (const patch of [{canEdit:false},{tariffPartition:null},{actor:"coach"},{run:"none"},{revision:0}])
    assert.throws(()=>open({...plan,...patch}));
  assert.throws(()=>open({...plan,actor:"admin"}).stage({...ref,action:"policy"}));
  assert.throws(()=>tariffJournal(plan,()=>{throw new Error("blocked");}).stage(ref));
  assert.throws(()=>tariffJournal(plan,()=>({getItem:()=>null,setItem:()=>{}})).stage(ref));
  open().stage(ref);
  const [slot]=values.keys();
  for (const bad of ["{","null","x".repeat(200),...[
    {key:"bad"},{action:"history"},{price:123},{revision:-1},{revision:2147483647}
  ].map(patch=>JSON.stringify({...ref,...patch}))]) {
    values.set(slot,bad);
    assert.throws(()=>open().load());
    assert.throws(()=>open().stage(ref));
    assert.equal(values.get(slot),bad);
  }
});
