import assert from "node:assert/strict";
import test from "node:test";
import { checkedIssuePage, checkedReasons, checkedSummary, reasons } from "../app/club/reports/consistency.ts";

const days = ["2028-02-27", "2028-02-28", "2028-02-29", "2028-03-01", "2028-03-02", "2028-03-03", "2028-03-04"];
const date = days[2];
const booking = { number:"MG-0001",date,start:"09:00",seat:false,status:"confirmed",payment:"paid",reason:"missing_order" };
const seat = { number:"OP-0011-1",date,start:"20:00",seat:true,status:"cancelled",payment:"requested",reason:"seat_log" };

test("older events are bound to one finance row and a stable preview", () => {
  const item = { recorded:"2028-02-29T11:22:33+07:00", reason:"mismatch" };
  const entries = Array.from({length:10}, () => ({...item}));
  const row = {...seat, issues:{ entries, hasEarlier:true }};
  const stamp = "20280229042233000000";
  const cursor = stamp + "d".repeat(64);
  const first = {actor:"finance",date,start:seat.start,number:seat.number,before:null,next:cursor,
    entries:[...entries,...entries]};
  const last = {...first,before:cursor,next:null,entries:[item]};
  assert.deepEqual(checkedIssuePage(first,row,null),{entries:first.entries,next:cursor});
  assert.deepEqual(checkedIssuePage(last,row,cursor),{entries:[item],next:null});
  const invalid = patch => assert.throws(() => checkedIssuePage({...first,...patch},row,null), /inconsistent/);
  for (const patch of [{date:days[0]}, {start:"09:00"}, {actor:"owner"}, {number:booking.number},
    {before:cursor}, {next:cursor.toUpperCase()}, {next:""}, {next:"0".repeat(85)}, {next:"0".repeat(84)}, {provider:"local"},
    {entries:[...entries,item]}, {entries:[...first.entries,item]}, {entries:[]},
    {entries:[...first.entries.slice(1),{...item,eventId:"private"}]},
    {entries:[...first.entries.slice(1),{...item,reason:"__proto__"}]},
    {entries:[...first.entries.slice(1),{...item,recorded:"2028-02-29T11:22:34+07:00"}]}]) invalid(patch);
  assert.throws(() => checkedIssuePage({...last,entries:[...entries,item]},row,cursor),/inconsistent/);
  assert.throws(() => checkedIssuePage({...last,next:cursor,entries},row,cursor),/inconsistent/);
  assert.throws(() => checkedIssuePage({...last,next:cursor.replace("33000000","33000001"),entries},row,cursor),/inconsistent/);
  assert.throws(() => checkedIssuePage({...last,entries:[{...item,recorded:"2028-02-29T11:22:34+07:00"}]},row,cursor),
    /inconsistent/);
  assert.throws(() => checkedIssuePage({...first,next:null,entries},row,null),/changed/);
  assert.throws(() => checkedIssuePage({...first,entries:[{...item,reason:"reused"},...first.entries.slice(1)]},
    row,null),/changed/);
});

function report(rows) {
  const byReason = {};
  for (const {reason} of rows) byReason[reason] = (byReason[reason] ?? 0) + 1;
  return {actor:"finance",date,days,rows,total:{checkedRows:500, discrepancies:rows.length, byReason}};
}

test("reasons support an empty day, legacy reports and 500 distinct rows in one snapshot", () => {
  for (const rows of [[],[booking,seat],Array.from({ length:500 }, (_,i) => ({
    ...booking,number:"MG-"+(1000+i),reason:i%2 ? "unclassified" : booking.reason,
  }))]) {
    const data = report(rows);
    assert.deepEqual(checkedReasons(data, date), data);
    const week = {...data,date:null};
    assert.deepEqual(checkedReasons(week,null),week);
  }
  assert.equal(Object.keys(reasons).length,16);
});

test("search counts scanned payments separately from the last matching seat, including an empty period", () => {
  const rows = Array.from({length:50}, (_,i) => ({...seat,number:"OP-0011-"+(451+i)}));
  const last = date+"T20:00/OP-0011-500";
  const page = {after:"",last,more:true};
  const source = {...report(rows),start:"20:00",page,reasonFilter:"seat_log"};
  const read = (data,after="") => checkedReasons(data,date,"20:00",after,"seat_log");
  assert.equal(read(source),source);
  const next = {...report([{...seat,number:"OP-0011-501"}]),start:"20:00",reasonFilter:"seat_log",
    page:{after:last,last:date+"T20:00/OP-0011-501",more:false}};
  next.total.checkedRows = 1003;
  assert.equal(read(next,last),next);
  const empty = {...report([]),start:"20:00",reasonFilter:"seat_log",page:{after:"",last:null,more:false}};
  empty.total.checkedRows = 1503;
  assert.equal(read(empty),empty);
  for (const patch of [{reasonFilter:"all"},{reasonFilter:"missing_order"},{reasonFilter:undefined},
    {page:{...page,last:date+"T20:00/OP-0011-502"}}, {page:{...page,extra:1}},
    {total:{...source.total,checkedRows:49}}, {total:{...source.total,checkedRows:2**53}},
    {total:{...source.total,discrepancies:500}}, {csv:"extra"}, {rows:rows.map(r=>({...r,amount:0}))},
    report(rows.slice(0,49)), report([...rows,next.rows[0]]), report(rows.map(r=>({...r,reason:"seat_roster"})))])
    assert.throws(()=>read({...source,...patch}),/inconsistent/);
  assert.throws(()=>checkedReasons(source,date,"20:00",""),/inconsistent/);
  assert.throws(()=>checkedReasons(source,date,"20:00",undefined,"seat_log"),/inconsistent/);
  assert.throws(()=>read(next,""),/inconsistent/);
  assert.throws(()=>read({...empty,page:{...empty.page,more:true}}),/inconsistent/);
  const all = {...report([booking,seat]),reasonFilter:"all",page:{after:"",last:date+"T20:00/"+seat.number,more:false}};
  assert.equal(checkedReasons(all,date,undefined,"","all"),all);
});

test("hourly reasons reject other times even when the response has no discrepancies", () => {
  const first = { ...report([booking]), start:"09:00" };
  assert.deepEqual(checkedReasons(first,date,"09:00"), first);
  const last = { ...report([seat]), start:"20:00" };
  assert.deepEqual(checkedReasons(last,date,"20:00"), last);
  for (const changed of [report([]), {...report([]),start:"10:00"}, {...report([booking,seat]),start:"09:00"}]) {
    assert.throws(() => checkedReasons(changed,date,"09:00"), /inconsistent/);
  }
  for (const start of ["08:00","09:30","21:00",null,9]) {
    assert.throws(() => checkedReasons({...report([]),start},date,start), /inconsistent/);
  }
  assert.throws(() => checkedReasons(first,date), /inconsistent/);
});

test("reasons reject bad scope, dates, duplicates, unknown codes and totals", () => {
  const data = report([booking,seat]);
  const invalid = changes => assert.throws(() => checkedReasons({...data,...changes},date), /inconsistent/);
  invalid({actor:"owner"});
  invalid({date:null});
  invalid({days:days.toReversed()});
  invalid(report([booking,booking]));
  for (const patch of [{date:days[0]}, {start:"00:00"}, {seat:false}, {status:"attended"}, {payment:"settled"},
    {reason:"__proto__"}, {reason:"not_known"}, {reason:null}, {reason:["seat_log"]}]) {
    invalid(report([booking,{...seat,...patch}]));
  }
  for (const patch of [{checkedRows:501}, {checkedRows:1}, {checkedRows:2.5}, {discrepancies:1},
    {byReason:null}, {byReason:[]}, {byReason:{}}, {byReason:{missing_order:2,seat_log:0}},
    {byReason:{...data.total.byReason, unclassified:0}}]) {
    invalid({total:{...data.total,...patch}});
  }
});

test("finance issues keep repeated times, a separate clock and no provider fields", () => {
  const item = {recorded:"2028-02-28T23:59:59+07:00", reason:"mismatch"};
  const entries = ["late","refund_conflict","conflict","reused","mismatch"].map(reason => ({...item,reason}));
  const row = {...booking,reason:"payment_evidence"};
  const read = issues => checkedReasons(report([{...row,issues}]),date);
  for (const issues of [{entries,hasEarlier:false},{entries:[...entries,...entries],hasEarlier:true}]) {
    assert.deepEqual(read(issues).rows[0].issues, issues);
  }
  for (const invalid of [null, {}, {entries:[],hasEarlier:false}, {entries,hasEarlier:true},
      {entries,hasEarlier:0}, {entries,hasEarlier:false,orderId:"private"}, {entries:[...entries,...entries,item],hasEarlier:true}]) {
    assert.throws(() => read(invalid),/inconsistent/);
  }
  for (const patch of [{reason:"unknown"}, {reason:"__proto__"}, {reason:["late"]}, {amount:100}, {eventId:"private"},
      {provider:"local"}, {recorded:"2028-03-01T10:00:00+07:00"}, {recorded:"2028-02-30T12:00:00+07:00"},
      {recorded:"2028-02-28T10:00:00Z"}, {recorded:"2028-02-27T30:00:00+07:00"}]) {
    assert.throws(()=>read({entries:[item,{...item,...patch}],hasEarlier:false}), /inconsistent/);
  }
});

test("owner decisions count cases once and require the complete receipt and payment totals", () => {
  const total = { checkedBookings:3, checkedSeats:2, bookingDiscrepancies:1, seatDiscrepancies:1 };
  const cash = { documents:5, confirmed:2, pending:0, unknown:1, declined:0, flagged:2 };
  const data = {actor:"owner", date, days, total, cash, rows:[{reason:"payment_evidence",bookings:1,seats:1}]};
  const decisions = {records:3,unreviewed:1,reopened:1,closed:1};
  const check = patch => checkedSummary({...data,decisions,...patch},date);
  assert.deepEqual(check({}).decisions,decisions);
  assert.equal(check({decisions:{...decisions,records:2,reopened:0}}).decisions.records,2);
  assert.equal(check({decisions:{...decisions,records:4,closed:2}}).decisions.closed,2);
  for (const patch of [{records:2},{records:5,unreviewed:3},{records:1,unreviewed:0,reopened:0},
    {unreviewed:0.5,reopened:1.5},{closed:-1,reopened:3},{reopened:"1"},{number:"MG-0001"}])
    assert.throws(() => check({decisions:{...decisions,...patch}}), /inconsistent/);
  for (const patch of [{decisions:null},{cash:undefined},{cash:{...cash,confirmed:4,flagged:0}},
    {rows:[],total:{...total,bookingDiscrepancies:0,seatDiscrepancies:0},
      decisions:{records:0,unreviewed:0,reopened:0,closed:0}}])
    assert.throws(() => check(patch), /inconsistent/);
});

test("owner receipt counts are independent from payments and cannot carry transaction data", () => {
  const total = { checkedBookings: 2, checkedSeats: 1, bookingDiscrepancies: 0, seatDiscrepancies: 0 };
  const cash = { documents: 5, confirmed: 2, pending: 0, unknown: 1, declined: 0, flagged: 2 };
  const data = { actor: "owner", date, days, total, rows: [], cash };
  const check = patch => checkedSummary({ ...data, ...patch }, date);
  assert.deepEqual(check({}), data);
  assert.deepEqual(check({ complete: true, total: { ...total, checkedBookings: 501 } }).cash, cash);
  assert.equal(check({ cash: { ...cash, pending: 2, flagged: 0 } }).cash.pending, 2);
  for (const bad of [null, undefined, {}, [], { ...cash, confirmed: null }, { ...cash, flagged: -1, declined: 1 },
    { ...cash, documents: 4 }, { ...cash, documents: "5" }, { ...cash, declined: .5, unknown: .5 },
    { ...cash, number: "MG-0001" }, { ...cash, sale: 120000 }, { ...cash, documents: 2 ** 53, flagged: 2 ** 53 }]) {
    assert.throws(() => check({ cash: bad }), /inconsistent/);
  }
  assert.throws(() => check({ total: { ...total, checkedBookings: 0, checkedSeats: 0 } }), /inconsistent/);
  assert.throws(() => check({ csv: "private" }), /inconsistent/);
});

test("owner summary validates counts, row scope, role and day without accepting individual operations", () => {
  const total = { checkedBookings: 250, checkedSeats: 250, bookingDiscrepancies: 3, seatDiscrepancies: 1 };
  const shared = { reason: "missing_order", bookings: 2, seats: 1 };
  const other = { reason: "transition", bookings: 1, seats: 0 };
  const data = { actor: "owner", date, days, total, rows: [shared, other] };
  assert.deepEqual(checkedSummary(data, date), data);
  const empty = { actor: "owner", date: null, days, rows: [],
    total: { checkedBookings: 0, checkedSeats: 0, bookingDiscrepancies: 0, seatDiscrepancies: 0 } };
  assert.deepEqual(checkedSummary(empty, null), empty);
  const invalid = patch => assert.throws(() => checkedSummary({...data,...patch},date), /inconsistent/);
  const whole = { ...data, complete:true, total:{ ...total, checkedBookings:502, checkedSeats:1503 } };
  assert.deepEqual(checkedSummary(whole,date),whole);
  const edge = {...whole, total:{...total,checkedBookings:251}};
  assert.deepEqual(checkedSummary(edge,date),edge);
  for (const patch of [{complete:true}, {...whole,complete:false}, {...whole,complete:1},
    {...whole,complete:undefined}, {...whole,number:"MG-0001"}, {...whole,csv:"private"},
    {...whole,total:{...whole.total,checkedBookings:2_147_483_648}},
    {...whole,total:{...whole.total,checkedSeats:Number.MAX_SAFE_INTEGER}},
    {...whole,rows:[{...shared,seats:2},other]}]) invalid(patch);
  for (const patch of [{date:null}, {actor:"finance"}, {days:days.toReversed()}, {csv:"private"},
    {rows:[shared,other,other]}, {rows:[shared]}, {rows:[booking,seat]}, {rows:[shared,other,null]}]) invalid(patch);
  for (const patch of [{checkedBookings:251},{checkedSeats:0},{checkedBookings:0},{checkedSeats:-1},
    {bookingDiscrepancies:1},{seatDiscrepancies:0},{checkedBookings:3.5},{amount:100}]) {
    invalid({total:{...total,...patch}});
  }
  for (const patch of [{number:"MG-0001"},{reason:"__proto__"},{reason:shared.reason},{bookings:0},
    {bookings:"1"},{seats:1}]) invalid({rows:[shared,{...other,...patch}]});
});

test("pages seek after the last checked row even when every discrepancy was on an earlier page", () => {
  const after = date+"T20:00/OP-9007199254740992-9";
  const page = {after,last:date+"T20:00/OP-9007199254740992-10",more:true};
  const data = {...report([]),page};
  assert.deepEqual(checkedReasons(data,date,undefined,after),data);
  const records = {...report([{...seat,number:"OP-9007199254740992-10"}]),page};
  assert.deepEqual(checkedReasons(records,date,undefined,after),records);
  for (const last of [after,date+"T20:00/OP-9007199254740991-11",days[3]+"T20:00/MG-1000",
    date+"T20:00/OP-9223372036854775808-1",date+"T20:00/OP-0001-01",null]) {
    assert.throws(()=>checkedReasons({...data,page:{...page,last}},date,undefined,after), /inconsistent/);
  }
  assert.throws(()=>checkedReasons(records,date,undefined,""), /inconsistent/);
  const older = {...report([seat]),page};
  assert.throws(()=>checkedReasons(older,date,undefined,after), /inconsistent/);
});
