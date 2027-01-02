import test from "node:test";
import assert from "node:assert/strict";
import { checkedPage, checkedPolicy } from "../app/club/channels/notice-data.ts";

const run = "ab9ae4a7-acc2-4131-94e8-1736196d8d85";
const policy = { run, revision:0, admin:false, permitted:true };
const created = "2028-04-04T10:00:00+07:00";
const item = { handle:"e".repeat(64),recipient:"player",kind:"cancel",court:1,starts:created,created,
  expires:null,status:"absent",byRole:null,own:false,repeatedAt:null };
const page = {run,revision:0,items:[item],more:false};

test("the owner sees the actual role rule and only a matching update is confirmed", () => {
  assert.equal(checkedPolicy(policy,"owner"),policy);
  assert.throws(() => checkedPolicy(policy,"admin"));
  assert.equal(checkedPolicy({...policy,permitted:false},"admin").permitted,false);
  const granted = {...policy,revision:1,admin:true};
  assert.equal(checkedPolicy(granted,"owner",policy),granted);
  for (const patch of [{admin:false},{run:"other"},{revision:0},{revision:2},{permitted:false}])
    assert.throws(() => checkedPolicy({...granted,...patch},"owner",policy));
});

test("notice filters require the requested subset even on an empty page", () => {
  const check = (filter, reply) => checkedPage(reply,policy,"owner",undefined,undefined,filter);
  const missing = {...page, filter:"missing"};
  for (const status of ["absent","expired","blocked"])
    check("missing",{...missing,items:[{...item,status}]});
  check("different",{...page,filter:"different",items:[{...item,status:"different"}]});
  check("repeated",{...page,filter:"repeated",items:[]});
  for (const wrong of [page,{...page,items:[]},{...missing,filter:"different",items:[]},
    {...missing,items:[{...item,status:"present"}]},{...missing,items:[{...item,status:"different"}]}])
    assert.throws(() => check("missing",wrong));
  assert.throws(() => check("all",missing));
  assert.throws(() => check("different",{...page,filter:"different"}));
  assert.throws(() => check("invalid",{...page,filter:"invalid",items:[]}));
  assert.throws(() => checkedPage(missing,policy,"owner",item,undefined,"missing"));
});

test("notice review never accepts another event or an unsupported retry state", () => {
  const check = patch => checkedPage({...page,items:[{...item,...patch}]},policy,"owner",item);
  assert.deepEqual(check({}),page);
  assert.equal(check({status:"repeated",byRole:"admin",repeatedAt:created}).items[0].own,false);
  for (const status of ["present","different","expired","blocked"])
    assert.equal(check({status}).items[0].status,status);
  for (const patch of [{handle:"f".repeat(64)},{recipient:"guest"},{kind:"pay"},{status:"__proto__"},
    {status:"repeated"},{own:true},{created:"invalid"},{court:2},{expires:created},{byRole:"admin"},
    {account:"private"},{status:"repeated",byRole:"admin",own:true,repeatedAt:created}])
    assert.throws(() => check(patch));
  for (const patch of [{run:"other"},{revision:1},{items:[item,item]},{more:true},{items:[]}])
    assert.throws(() => checkedPage({...page,...patch},policy,"owner",item));
  assert.throws(() => checkedPage(page,policy,"owner",undefined,item.handle));
});
