import assert from "node:assert/strict";
import test from "node:test";
import { operationJournal, reference } from "../app/club/coach-pay/operation-journal.ts";

const uuid=n=>"40000000-0000-0000-0000-"+String(n).padStart(12,"0");
const snapshot={coachPayPartition:uuid(1),run:uuid(2),revision:0};
const fresh={...snapshot,run:uuid(3),revision:12};
const key=uuid(4);
const edit={action:"set",revision:0,run:snapshot.run,key,terms:{lesson:{value:22300}},coachId:56};
function fixture() {
  const values=new Map();
  const storage={getItem:k=>values.get(k)??null,setItem:(k,v)=>values.set(k,v),removeItem:k=>values.delete(k)};
  return {values,storage,open:(ctx=snapshot)=>operationJournal(ctx,()=>storage)};
}

test("a rule and both kinds of posting resume with only the key, operation and previous version",()=>{
  for (const [action,sequence,reason,lookup] of [
    ["set",undefined,undefined,"set"],["stop",undefined,undefined,"stop"],["record",0,undefined,"record"],
    ["record_no_show",0,undefined,"record_no_show"],["correct",2,"attendance_error","correct"],["correct",3,"void","void"],
  ]) {
    const {open,values}=fixture();
    const ref=reference({...edit,action,sequence,reason,entry:uuid(20),amount:22300});
    const version=sequence===undefined?{revision:0}:{sequence};
    open().stage(ref);
    const copy={lookup,key,...version};
    assert.deepEqual([...values.values()],[JSON.stringify(copy)]);
    assert.deepEqual(open(fresh).load(),copy);
    assert.equal(open({...fresh,coachPayPartition:uuid(9)}).load(),undefined);
    assert.throws(()=>open().stage(ref));
    const reply={run:fresh.run,coachPayPartition:fresh.coachPayPartition,key,lookup,saved:(sequence??0)+1};
    assert.match(open(fresh).resolve(ref,reply).text,/сохран|ановл|аннулирован|подтвержден/i);
    assert.equal(values.size,0);
  }
});

test("wrong owner, stale run, altered result and replacement in the tab preserve the pending key",()=>{
  const {open,values}=fixture();
  const ref=reference(edit);
  open().stage(ref);
  const check=open(fresh);
  const reply={run:fresh.run,coachPayPartition:fresh.coachPayPartition,key,lookup:"set",saved:1};
  for (const extra of [{lookup:"stop"},{key:uuid(7)},{run:uuid(10)},{coachPayPartition:uuid(5)},
    {saved:2},{saved:"1"},{amount:100}]) assert.throws(()=>check.resolve(ref,{...reply,...extra}));
  assert.throws(()=>open().resolve(ref,{...reply,run:snapshot.run}));
  assert.deepEqual(check.load(),ref);
  const later=reference({...edit,key:uuid(8)});
  values.set([...values.keys()][0],JSON.stringify(later));
  assert.throws(()=>check.resolve(ref,reply));
  assert.throws(()=>check.clear(ref));
  assert.deepEqual(check.load(),later);
});

test("absence requires a fresh second check, which can still find the operation",()=>{
  for(const saved of [null,1]){
    const {open}=fixture(),ref=reference(edit);
    open().stage(ref);
    const journal=open(fresh);
    const reply={run:fresh.run,coachPayPartition:fresh.coachPayPartition,key,lookup:"set",saved:null};
    const first=journal.resolve(ref,reply);
    assert.ok(first.dismiss);
    assert.deepEqual(journal.load(),ref);
    assert.ok(journal.resolve(ref,reply,{...first.dismiss,run:uuid(11)}).dismiss);
    const resolved=journal.resolve(ref,{...reply,saved},first.dismiss);
    assert.equal(resolved.dismiss,undefined);
    assert.equal(journal.load(),undefined);
    assert.equal(resolved.text.includes("не найдена"),saved===null);
  }
});

test("invalid references, unavailable storage and incomplete writes are rejected",()=>{
  const {open,storage,values}=fixture();
  const journal=open();
  const ref=reference(edit);
  for(const extra of [{key:""},{action:"correct",sequence:0},{action:"lookup"},{revision:-1},{revision:2147483647}])
    assert.throws(()=>reference({...edit,...extra}));
  assert.throws(()=>operationJournal({...snapshot,coachPayPartition:null}));
  assert.throws(()=>operationJournal(snapshot,()=>{throw new Error();}).stage(ref));
  storage.setItem=()=>{};
  assert.throws(()=>journal.stage(ref));
  const other=fixture();
  other.open().stage(ref);
  const slot=[...other.values.keys()][0];
  for(const broken of ["{",JSON.stringify({...ref,amount:1})," ".repeat(201)]) {
    values.set(slot,broken);
    assert.throws(()=>journal.load());
    assert.equal(values.get(slot),broken);
  }
});
