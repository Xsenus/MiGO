import test from "node:test";
import assert from "node:assert/strict";
import { cardJournal } from "../app/club/people/card-recovery.ts";

const part = "12345678-2222-3333-4444-111122223333", key = "12345678-2222-4333-8444-333322221111";
const other = "12345678-1111-4333-8444-333322221111";
const run = "87654321-1111-2222-3333-444455556666";
const scope = {run,cardPartition:part};
const saved = {subject:"player",revision:2,archived:true};
const reply = {...scope,key,result:"recorded",outcome:saved,cards:[{...saved,revision:9,archived:false}]};
function setup() {
  const values = new Map();
  const storage = () => ({getItem:k=>values.get(k)??null,setItem:(k,v)=>values.set(k,v),removeItem:k=>values.delete(k)});
  const first = cardJournal(scope, storage);
  first.stage(key);
  return {values,first,reopen:params=>cardJournal({...scope,...params},storage)};
}

test("only the opaque key survives a restart and an intervening restore by a colleague",()=>{
  const {values,first,reopen} = setup();
  assert.deepEqual([...values.values()],[key]);
  assert.throws(()=>first.stage(other));
  assert.equal(reopen({cardPartition:other}).load(),null);
  const next = reopen({run:other});
  assert.equal(next.load(),key);
  assert.throws(()=>next.resolve(key,reply));
  assert.deepEqual(next.resolve(key,{...reply,run:other}),{record:saved});
  assert.equal(values.size,0);
});

test("inconsistent results, wrong staff and changed local attempts never clear a pending card",()=>{
  const {values,first} = setup();
  for (const change of [{key:other},{cardPartition:other},{run:other},{result:"applied"},{outcome:null},
    {outcome:{...saved,subject:"coach"}},{outcome:{...saved,revision:10}},{outcome:{...saved,archived:false}},
    {outcome:{...saved,requestId:"private"}},{cards:[]},{cards:[saved,saved]},{cards:[{...saved,archived:false}]}]) {
    assert.throws(()=>first.resolve(key,{...reply,...change}));
    assert.equal(first.load(),key);
  }
  const slot = [...values.keys()][0];
  values.set(slot,other);
  assert.throws(()=>first.resolve(key,reply));
  assert.equal(first.load(),other);
  values.set(slot,"untrusted");
  assert.throws(()=>first.load());
  assert.throws(()=>first.stage(key));
  assert.throws(()=>cardJournal({...scope,cardPartition:""}));
});

test("missing is not success and finishing rechecks the same run and key",()=>{
  const {first,reopen} = setup();
  const missing = {...reply,result:"missing",outcome:null};
  const {waiting} = first.resolve(key,missing);
  assert.deepEqual(waiting,{...scope,key});
  assert.equal(first.load(),key);
  const next = reopen({run:other});
  assert.ok(next.resolve(key,{...missing,run:other},waiting).waiting);
  assert.deepEqual(first.resolve(key,reply,waiting),{record:saved});
  first.stage(key);
  assert.deepEqual(first.resolve(key,missing,waiting),{finished:true});
  assert.equal(first.load(),null);
});
