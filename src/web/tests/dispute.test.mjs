import test from "node:test";
import assert from "node:assert/strict";
import { checkedAccess, checkedCases, checkedDecisions, checkedInspection, validTarget } from "../app/club/reports/consistency.ts";

const run = "87e6587a-3308-441a-b40e-79aa9d837851";
const access = { run, revision: 0, finance: false, permitted: true };
const date = "2028-02-29";
const target = { date, start: "09:00", number: "OP-0012-3" };
const stamp = "3".repeat(64);
const finding = { reason: "receipt", flagged: 1 };
const entry = { ...finding, sequence: 1, slot: date+"T09:00:00+07:00", actor: "owner", own: true,
  decision: "reconciled", rule: 0, recorded: "2028-02-28T09:30:11.123456+07:00" };
const current = { run, revision: 0, ...target, ...finding, stamp, closed: true, resolution: entry };
const write = { stamp, decision: entry.decision };

test("canonical game targets and role-scoped policy acknowledgements", () => {
  assert.ok(validTarget(target, [date]));
  assert.ok(validTarget({ ...target, number:"MG-0001" }, [date]));
  assert.ok(!validTarget(target, ["2028-02-28"]));
  for (const number of ["MG-0000","MG-0001-1","MG-00001","OP-0012","OP-0012-0","OP-0012-1\n"])
    assert.ok(!validTarget({...target,number}, [date]));
  assert.equal(checkedAccess(access, "owner"), access);
  assert.throws(() => checkedAccess(access, "finance"));
  assert.equal(checkedAccess({ ...access, permitted: false }, "finance").permitted, false);
  const next = { ...access, revision: 1, finance: true };
  assert.equal(checkedAccess(next, "owner", access), next);
  for (const patch of [{run:"other"}, {revision:2}, {permitted:false}, {finance:false}, {token:"private"}])
    assert.throws(() => checkedAccess({ ...next, ...patch }, "owner", access));
});

test("a successful close binds booking, role, evidence and chosen reason", () => {
  const check = item => checkedInspection(item, access, "owner", target, write);
  assert.equal(check(current), current);
  const open = { ...current, closed: false, resolution: null };
  assert.equal(checkedInspection(open,access,"owner",target),open);
  assert.throws(() => check(open));
  for (const patch of [{revision:1}, {run:"other"}, {number:"OP-0012-4"}, {date:"2028-02-28"}, {closed:false},
    {reason:"__proto__"}, {flagged:0}, {stamp:"4".repeat(64)}, {resolution:null}, {token:"private"}])
    assert.throws(() => check({...current,...patch}));
  for (const patch of [{slot:"2028-02-28T09:00:00+07:00"}, {decision:"duplicate"}, {actor:"finance"}, {own:false},
    {recorded:"invalid"}, {rule:1}, {flagged:2}, {reason:"transition"}, {account:"private"}])
    assert.throws(() => check({...current,resolution:{...entry,...patch}}));
});

test("the decision list rejects a different period, private fields, shifted cursors and mixed states", () => {
  const rows = Array.from({length:10}, (_,i) => ({...target,number:"OP-0012-"+(i+1),status:i?"new":"reopened",
    reason:"payment_evidence"}));
  const cursor = n => date+"T09:00/OP-0012-"+n;
  const page = {after:"",last:cursor(10),more:true};
  const data = {run,revision:0,days:[date],filter:"waiting",page,rows};
  const check = (patch,after="") => checkedCases({...data,...patch},access,[date],"waiting",after);
  assert.deepEqual(check({}),data);
  assert.deepEqual(check({page:{after:cursor(10),last:null,more:false},rows:[]},cursor(10)).rows,[]);
  for (const patch of [{revision:1},{run:"stale"},{filter:"closed"},{days:["2028-03-01"]},{amount:1},
    {rows:rows.slice(1)},{rows:rows.toReversed()},{page:{...page,last:cursor(11)}},
    {page:{...page,after:cursor(1)}},{page:{...page,account:"private"}}])
    assert.throws(() => check(patch));
  for (const bad of [{number:"OP-0012-2"},{number:"OP-0012-01"},{status:"closed"},{flagged:1},
    {reason:"unknown"},{date:"2028-03-01"},{provider:"private"},{stamp:"private"}])
    assert.throws(() => check({rows:[{...rows[0],...bad},...rows.slice(1)]}));
  assert.throws(() => checkedCases(data,{...access,permitted:false},[date],"waiting",""));
});

test("decision history has bounded contiguous pages and a stable cursor", () => {
  const entries = Array.from({length:10}, (_,i) => ({...entry,sequence:11-i}));
  const page = {run,revision:0,entries,hasEarlier:true};
  const check = (patch,before) => checkedDecisions({...page,...patch},access,"owner",before);
  assert.deepEqual(check({}),page);
  assert.equal(check({entries:[entry],hasEarlier:false},2).entries[0],entry);
  for (const patch of [{entries:[...entries,entry]}, {entries:entries.slice(1)}, {entries:entries.toReversed()},
    {entries:[entries[0],...entries.slice(0,9)]}, {hasEarlier:false}, {revision:2}])
    assert.throws(() => check(patch));
  assert.throws(() => check({entries:[entry],hasEarlier:false},3));
});
