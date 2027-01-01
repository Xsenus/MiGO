import assert from "node:assert/strict";
import test from "node:test";
import { previewResult, replacementResult } from "../app/club/tariffs/rate-model.ts";

const band={court:2,from:"2027-01-04",through:"2027-01-10",days:[1,2],start:16,end:19,price:140000,coach:60000};
const proposed={court:140000,coach:60000,total:200000};
const first={row:1,start:16,end:17,current:{court:120000,coach:80000,total:200000},proposed};
const second={row:1,start:17,end:19,current:{court:180000,coach:80000,total:260000},proposed};
const prices=[first,second];
const conflict={row:1,date:"2027-01-05",court:0,start:16,end:18,ruleStart:14,ruleEnd:18};

test("replacement pins target, both schedules and the last day of the retained period",()=>{
  const request={id:"target",original:{...band,court:1},band:{...band,from:"2027-01-05"}};
  const retained={...request.original,through:"2027-01-04"};
  const reply={...request,retained,today:"2027-01-03",conflict:null};
  assert.deepEqual(replacementResult(request,reply),{retained});
  assert.match(replacementResult(request,{...reply,conflict}).text,/16:00–18:00/);
  for (const bad of [{id:"other"},{original:band},{band},{retained:null},{retained:undefined},
    {retained:{...retained,days:[1]}},{retained:{...retained,through:band.through}},
    {prices:[]},{conflict:undefined},{conflict:{...conflict,row:2}}])
    assert.throws(()=>replacementResult(request,{...reply,...bad}));
});

test("the prefix disappears when the only applicable day is already past",()=>{
  const request={id:"target",original:{...band,from:"2027-01-02",days:[6,2]},band:{...band,from:"2027-01-05"}};
  const reply={...request,today:"2027-01-03",retained:null,conflict:null};
  assert.deepEqual(replacementResult(request,reply),{retained:null});
  assert.throws(()=>replacementResult(request,{...reply,retained:{...request.original,through:"2027-01-04"}}));
});

test("one band may span multiple different hourly prices, including an unchanged total",()=>{
  assert.deepEqual(previewResult([band],null,prices),{prices});
  const earlier={...band,start:9,end:16};
  const both=[...prices,{...first,row:2,start:9,end:16}];
  assert.deepEqual(previewResult([band,earlier],null,both),{prices:both});
  assert.throws(()=>previewResult([band,earlier],null,prices));
  assert.throws(()=>previewResult([band],null,both));
});

test("reject missing, duplicated, reordered, empty or overlong ranges",()=>{
  for (const bad of [undefined,null,[],[first],[first,first,second],[second,first],
    [first,{...second,start:18}],[{...first,end:16},second],[first,{...second,end:20}],
    [first,{...second,start:16}],[{...first,end:16.5},{...second,start:16.5}],
    [first,{...second,row:2}],[first,null]])
    assert.throws(()=>previewResult([band],null,bad));
});

test("every comparison must carry the submitted amounts and consistent kopeck totals",()=>{
  for (const bad of [{current:null},{current:{...first.current,total:0}},{proposed:first.current},
    {current:{court:1.5,coach:2.5,total:4}},{proposed:{...proposed,total:200001}},
    {current:{court:200100,coach:-100,total:200000}}])
    assert.throws(()=>previewResult([band],null,[{...first,...bad},second]));
});

test("conflicts cannot include prices, an impossible date, or a day outside the draft",()=>{
  assert.equal(previewResult([band],conflict).row,0);
  assert.throws(()=>previewResult([band],conflict,prices));
  assert.throws(()=>previewResult([band],{...conflict,date:"2027-01-06"}));
  assert.throws(()=>previewResult([{...band,through:"2027-04-01",days:[1,2,3,4,5,6,7]}],
    {...conflict,date:"2027-02-30"}));
});
