import assert from "node:assert/strict";
import test from "node:test";
import { historicalPrices } from "../app/club/tariffs/rate-model.ts";

const band={court:2,from:"2027-01-03",through:"2027-01-10",days:[7,2],start:16,end:19,price:140000,coach:60000};
const previous={...band,court:1,days:[4],start:9,end:11,through:"2026-12-31",from:"2026-12-01",price:200000,coach:0};
const item={action:"reprice",id:"a",revision:5,previous,band};
const plan={today:"2027-01-03",policy:{sameDay:false},revision:6,canEdit:true,
  rules:[{id:"b",band:previous},{id:"a",band}]};

test("equal total still offers both previous amounts for the current schedule and first eligible club day",()=>{
  const copied={revision:5,trigger:"prices-5-0",price:200000,coach:0};
  assert.deepEqual(historicalPrices(plan,item),{id:"a",since:"2027-01-05",initial:band,copied});
  assert.equal(historicalPrices({...plan,policy:{sameDay:true}},item).since,band.from);
  assert.equal(historicalPrices({...plan,today:"2027-01-09"},item).since,band.through);
  assert.equal(historicalPrices({...plan,today:band.through},item),undefined);
  assert.equal(historicalPrices({...plan,rules:[{id:"a",band:{...band,through:"2027-01-04"}}]},item),undefined);
});

test("each original group member uses its own ID, never a retained prefix or its neighbour",()=>{
  const first={id:"b",band:previous};
  const source={...band,coach:100_000_000};
  const add={action:"add",id:"b",band:previous,added:[first,{id:"a",band:source}],revision:2};
  assert.equal(historicalPrices(plan,add,0),undefined);
  const draft=historicalPrices(plan,add,1);
  assert.equal(draft.id,"a");
  assert.deepEqual(draft.copied,{price:band.price,coach:source.coach,trigger:"prices-2-1",revision:2});
  assert.equal(historicalPrices(plan,add,2),undefined);
  assert.equal(historicalPrices(plan,{...add,added:[add.added[1],add.added[1]]}),undefined);
  assert.equal(historicalPrices(plan,{...add,added:null,id:"a"}).copied.price,previous.price);
  assert.equal(historicalPrices({...plan,rules:[{id:"split",band}]},item),undefined);
  assert.equal(historicalPrices({...plan,rules:[...plan.rules,plan.rules[1]]},item),undefined);
});

test("read-only, missing, identical and invalid amounts never start an edit",()=>{
  assert.equal(historicalPrices({...plan,canEdit:false},item),undefined);
  for (const patch of [{action:"stop"},{action:"policy"},{id:null},{previous:null},{revision:7},{previous:band},
    ...[{price:0},{price:100000001},{price:0.1},{coach:0.1},{coach:100000001},{coach:-1}]
      .map(change=>({previous:{...previous,...change}}))])
    assert.equal(historicalPrices(plan,{...item,...patch}),undefined);
});
