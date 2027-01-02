import assert from "node:assert/strict";
import test from "node:test";
import { historyRows, stopResult } from "../app/club/tariffs/rate-model.ts";

const original={court:0,from:"2027-01-04",through:"2027-01-10",days:[1,3,5],start:15,end:20,price:200000,coach:0};
const plan={today:"2027-01-03",policy:{sameDay:false},defaults:{day:120000,evening:180000,coach:80000}};
const request={id:"target",original,stopFrom:"2027-01-05"};
const current={court:200000,coach:0,total:200000};
const day={row:1,start:15,end:17,current,proposed:{court:120000,coach:80000,total:200000}};
const night={row:1,start:17,end:20,current,proposed:{court:180000,coach:80000,total:260000}};
const result={retained:{...original,through:"2027-01-04"},effective:"2027-01-06",prices:[day,night]};
const reply={...request,...result};

test("a future stop compares the first affected club day and both base rates, even if the total is unchanged",()=>{
  assert.deepEqual(stopResult(request,plan,reply),result);
  const all={...request,stopFrom:original.from};
  const removed={...result,retained:null,effective:original.from};
  assert.deepEqual(stopResult(all,plan,{...all,...removed}),removed);
  for (const patch of [{id:"other"},{stopFrom:original.from},{effective:request.stopFrom},{retained:null},
    {original:{...original,court:1}},{retained:{...original,through:request.stopFrom}},{band:original},{conflict:null}])
    assert.throws(()=>stopResult(request,plan,{...reply,...patch}));
  assert.throws(()=>stopResult(request,{...plan,today:request.stopFrom},reply));
});

test("incomplete or swapped hourly terms cannot be confirmed after a stop preview",()=>{
  for (const prices of [[],[night,day],[day],[day,night,night],[{...day,end:20}],
    [{...day,current:day.proposed,proposed:current},night],
    [day,{...night,proposed:day.proposed}],[{...day,proposed:{...day.proposed,total:1}},night]])
    assert.throws(()=>stopResult(request,plan,{...reply,prices}));
});

test("a retained end belongs to this stop and is earlier than the original last day",()=>{
  const read={actor:"owner",run:"test",revision:4,historyThrough:2};
  const entry={actor:"owner",action:"stop",author:"Владелец",at:"2027-01-03T08:30:00+07:00",
    revision:2,id:"target",band:original,retainedThrough:original.from};
  const parse=patch=>historyRows(read,{...read,history:[{...entry,...patch}]});
  assert.deepEqual(parse({}),[entry]);
  for (const patch of [{action:"add"},{retainedThrough:"2027-01-03"},{retainedThrough:"tomorrow"},
    {retainedThrough:original.through}]) assert.throws(()=>parse(patch));
});
