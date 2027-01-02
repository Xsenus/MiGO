import test from "node:test";
import assert from "node:assert/strict";
import { checkedPage } from "../app/club/people/history.ts";

const visits = { run:"fixture", actor:"admin", subject:"guest", revision:11, action:"visits",
  before:"guest/11/visits/2044-01-15T10:00/MG-10000" };
const visit = number => ({number, court:2, starts:"2044-01-15T03:00:00+00:00", status:"cancelled", game:false});
const page = { ...visits, entries:[9999,9998,9997,9996,9995].map(visit), earlier:"guest/11/visits/2044-01-15T10:00/MG-9995" };
test("equal-time visits advance numerically, including long IDs", () => {
  assert.equal(checkedPage(visits,page).earlier, page.earlier);
  const large = {...visits, before:"guest/11/visits/2044-01-15T10:00/MG-9223372036854775807"};
  const entries = ["9223372036854775806","9223372036854775805"].map(visit);
  assert.deepEqual(checkedPage(large,{...large,entries,earlier:null}),{entries,earlier:null});
});
test("reject a different directory, employee, subject, cursor, revision or scope", () => {
  for (const diff of [{run:"other"},{actor:"owner"},{subject:"player"},{before:"other"},{revision:12},{action:"events"},
    {earlier:visits.before},{earlier:"player/11/visits/2044-01-15T10:00/MG-9995"},{payment:"secret"}])
    assert.throws(()=>checkedPage(visits,{...page,...diff}));
});
test("incomplete and reordered pages cannot replace the last valid visit list", () => {
  for (const entries of [[],[visit(10000)],[visit(42),visit(42)],[visit(34),visit(35)],[visit(9999)],
    [visit(Number.MAX_SAFE_INTEGER+1)],[{...visit(19),amount:1}], [...page.entries,visit(1)]])
    assert.throws(()=>checkedPage(visits,{...page,entries,earlier:entries.length===1 ? page.earlier : null}));
});
test("access pages require every prior revision and no account identifiers", () => {
  const request = {...visits,action:"events",before:"guest/11/events/6"};
  const entries = [5,4,3,2].map(revision=>({revision,at:"2044-01-15T03:00:00Z",actor:"owner",
    reason:revision%2?"restore":"request"}));
  assert.deepEqual(checkedPage(request,{...request,entries,earlier:null}),{entries,earlier:null});
  for (const list of [entries.slice(1),entries.slice(0,-1),[...entries,entries[3]],
    entries.map(row=>({...row,staff_id:1})),entries.map(row=>({...row,reason:"ended"}))])
    assert.throws(()=>checkedPage(request,{...request,entries:list,earlier:null}));
});
