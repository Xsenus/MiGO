import test from "node:test";
import assert from "node:assert/strict";
import { readInbox, messages } from "../app/club/inbox.ts";
import { checkedReply } from "../app/club/contract.ts";

const item = { kind:"book", court:1, date:"2028-02-29", start:"10:00", created:"2027-12-31T23:59:59.123456+07:00" };
const first = { channel:"telegram", outcome:"failed" };
const second = { channel:"max", outcome:"unknown" };

test("inbox retains club-local times, order, repeated timestamps and optional legacy data", () => {
  for (const empty of [undefined, []]) assert.deepEqual(readInbox(empty), {entries:[], incomplete:false});
  const events = Object.keys(messages).map(kind => ({ ...item, kind, deliveries:[] }));
  events.push({ ...item, deliveries:[first, second] }, { ...item, deliveries:[{...second, outcome:"delivered"}] });
  assert.equal(events.length, 12);
  assert.deepEqual(readInbox(events), {entries:events, incomplete:false});
  for (const start of ["09:00","10:00","20:00"]) assert.equal(readInbox([{...item,start}]).incomplete, false);
  for (const bad of [null, {}, "not ready", [...events, item]]) {
    assert.deepEqual(readInbox(bad), {entries:[], incomplete:true});
  }
});

test("incomplete events cannot remove their valid neighbours or create links with made-up dates", () => {
  for (const bad of [null, {}, {...item,kind:"other"}, {...item,court:0}, {...item,court:4},
    {...item,date:"2027-02-29"}, {...item,date:"0000-03-01"}, {...item,created:undefined},
    {...item,start:"24:01"}, {...item,start:"10:30"}, {...item,start:"08:00"}, {...item,start:"21:00"},
    {...item,created:"2026-02-30T12:50:30+07:00"}, {...item,created:"2026-03-01T25:30:01+07:00"}]) {
    const {entries, incomplete} = readInbox([item,bad,{...item, court:3}]);
    assert.equal(incomplete,true);
    assert.deepEqual(entries.map(row=>row.court),[1,3]);
  }
});

test("unrecognized channels and conflicting outcomes never turn into an apparent delivery", () => {
  for (const deliveries of [null, {}, [null], [{...first,channel:"other"}], [{...second,outcome:"missing"}],
    [first,first], [second,first], [{...first,outcome:"delivered"},second], [first,second,first]]) {
    const event=Object.freeze({...item,deliveries});
    const {entries, incomplete}=readInbox([event]);
    assert.equal(incomplete,true);
    assert.deepEqual(entries,[{...item,deliveries:null}]);
    assert.equal(event.deliveries,deliveries);
  }
});

test("an incomplete notice does not invalidate a verified receipt", () => {
  const run="11111111-2222-4333-8444-555555555555", key="22222222-2222-4333-8444-555555555555";
  const result={id:"33333333-2222-4333-8444-555555555555",version:1,number:"MG-0001"};
  const pending={run,command:{key,action:"book",date:item.date,start:item.start,court:1,coach:false,price:160000}};
  const calendar={zone:"Asia/Novosibirsk",days:[item.date],coachName:"Алексей",slots:[],bookings:[],notices:[null]};
  const reply=checkedReply(200,{key,run,calendar,result,lookup:false},pending);
  assert.deepEqual(reply.result,result);
  assert.equal(readInbox(reply.calendar.notices).incomplete,true);
});
