import test from "node:test";
import assert from "node:assert/strict";
import { checkedTracking, decisionJournal, partitionOf } from "../app/club/reports/decision-recovery.ts";

const access = {run:"e7a0584d-c458-46d4-bb00-e7bfce0e7083",revision:5,permitted:true,finance:false,
  disputePartition:"34e8b3c5-c9c0-4d72-9bce-3363dad62a81"};
const ticket = {disputePartition:access.disputePartition,sequence:4,duplicate:"a".repeat(64),
  corrected:"b".repeat(64),reconciled:"c".repeat(64)};
const number = "OP-9223372036854775807-10000000000000001";

function setup() {
  const values = new Map();
  const storage = ()=>({getItem:key=>values.get(key)??null,setItem:(key,item)=>values.set(key,item),
    removeItem:key=>values.delete(key)});
  const journal = decisionJournal(access,storage);
  const ref = journal.stage(number,ticket,"duplicate");
  const {run,revision,disputePartition} = access;
  return {values,storage,journal,ref,reply:{...ref,run,revision,disputePartition,saved:true}};
}

test("only the scoped, minimal journal pointer survives a reload",()=>{
  const {storage,values,ref,journal}=setup();
  assert.deepEqual(JSON.parse([...values.values()][0]),{number,sequence:4,proof:ticket.duplicate});
  assert.throws(()=>journal.stage("MG-0001",ticket,"corrected"));
  assert.deepEqual(decisionJournal({...access,run:access.disputePartition},storage).load(),ref);
  assert.equal(decisionJournal({...access,disputePartition:access.run},storage).load(),undefined);
  assert.throws(()=>partitionOf({...access,disputePartition:access.run},access));
  assert.throws(()=>decisionJournal({...access,permitted:false,disputePartition:null},storage));
  assert.throws(()=>decisionJournal(access,()=>{ throw new Error("blocked"); }).load());
});

test("incomplete or unrelated replies cannot dismiss a pending decision",()=>{
  const {journal,ref,reply}=setup();
  for (const patch of [{number:"MG-0001"},{sequence:3},{saved:1},{run:access.disputePartition},
    {revision:6},{proof:ticket.corrected},{disputePartition:access.run},{amount:100}]) {
    assert.throws(()=>journal.resolve(ref,{...reply,...patch}));
    assert.deepEqual(journal.load(),ref);
  }
  for (const bad of [null,{...ticket,sequence:0},{...ticket,duplicate:ticket.corrected},
    {...ticket,corrected:"bad"},{...ticket,disputePartition:access.run}])
    assert.throws(()=>checkedTracking(bad,access,false));
  assert.throws(()=>checkedTracking(ticket,access,true));
});

test("a second explicit read catches a late commit and never erases a replacement",()=>{
  const {journal,ref,reply}=setup();
  const {missing}=journal.resolve(ref,{...reply,saved:false});
  assert.ok(missing);
  assert.match(journal.resolve(ref,reply,missing).text,/сохранено/);
  const later=journal.stage("MG-0001",ticket,"corrected");
  assert.throws(()=>journal.clear(ref));
  assert.deepEqual(journal.load(),later);
});

test("ending a check requires the same reference, policy and run twice",()=>{
  const {journal,ref,reply,storage}=setup();
  const empty={...reply,saved:false};
  const {missing}=journal.resolve(ref,empty);
  for (const diff of [{revision:4},{run:access.disputePartition},{reference:"other"},{partition:access.run}])
    assert.ok(journal.resolve(ref,empty,{...missing,...diff}).missing);
  assert.match(journal.resolve(ref,empty,missing).text,/пока не найдено/);
  assert.equal(journal.load(),undefined);
  for (const bad of ["MG-0000","MG-00001","OP-0001-0","MG-9223372036854775808","MG-0001\n"])
    assert.throws(()=>journal.stage(bad,ticket,"duplicate"));
  storage().setItem("migo.dispute.pending."+access.disputePartition,JSON.stringify({...ref,date:"bad"}));
  assert.throws(()=>journal.load());
});
