import assert from "node:assert/strict";
import test from "node:test";
import { checkedCash, checkedCashReview, cashProblems } from "../app/club/reports/consistency.ts";

const row = {number:"MG-0001",date:"2028-04-04",start:"10:00",price:120000,payment:"paid",matched:false};
const sale = {kind:"sale",amount:120000,status:"confirmed",reason:null};
const part = {...sale,kind:"refund",amount:35001};
const last = {...part,amount:15000,status:"unknown"};
const total = {sale:120000,refunds:50001,verifiedSale:120000,verifiedRefunds:35001};
const data = {...row,actor:"finance",documents:[sale,part,last],total};

test("synthetic confirmations are independent per sale and settled refund part", () => {
  assert.equal(checkedCash(data,row),data);
  const seat = {...row,number:"OP-0001-1",matched:true};
  const disputed = {...data,...seat,documents:[{...sale,reason:"reused"},part,last],total:{...total,verifiedSale:0}};
  assert.equal(checkedCash(disputed,seat),disputed);
  for (const status of ["unknown","pending","declined"]) {
    const waiting = {...disputed,documents:[{...sale,status},part,last]};
    assert.equal(checkedCash(waiting,seat),waiting);
  }
  const empty = {...seat,payment:"unpaid",price:0};
  const none = {...empty,actor:"finance",documents:[],total:{sale:0,refunds:0,verifiedSale:0,verifiedRefunds:0}};
  assert.equal(checkedCash(none,empty),none);
  assert.throws(() => checkedCash({...none,...seat},seat), /inconsistent/);
});

test("reject another row or period, internal fields, incomplete evidence and conflicting amounts", () => {
  for (const patch of [
    {number:"OP-0001-1"},{date:null},{start:"11:00"},{actor:"owner"},{merchant:"club"},
    {documents:[sale,part,{...last,status:"success"}]},{documents:[sale,part,{...last,reason:"constructor"}]},
    {documents:[sale,part,{...last,id:"extra"}]}, {documents:[sale,part,{...last,status:["confirmed"]}]},
    {documents:[sale,part,{...last,amount:1.5}]},{documents:[part,sale,last]},
    {documents:[sale,part,{...last,amount:120000}]},{documents:[sale,part,{...last,amount:0}]},
    {documents:[sale,...Array(500).fill(part)]},{total:{...total,refunds:35001}},
    {total:{...total,verifiedRefunds:50001}},{total:{...total,verifiedSale:0}},
    {documents:[{...sale,reason:"conflict"},part,last]},
  ]) assert.throws(() => checkedCash({...data,...patch},row), /inconsistent/);
  for (const patch of [{price:100},{payment:"refunded"},{matched:true}])
    assert.throws(() => checkedCash({...data,...patch},row),/changed/);
});

const days = Array.from({length:7}, (_,i) => "2028-04-0" + (i+1));
const cash = {...total,confirmed:2,pending:0,unknown:1,declined:0,flagged:0};
const record = {...row,seat:false,status:"confirmed",provider:"local",cash};
const review = {actor:"finance",date:null,days,rows:[record],total:cash};

test("a cash page keeps the order, validates refund portions and counts a disputed document once", () => {
  const seat = {...record,number:"OP-0002-10",seat:true,matched:true,cash:{...cash,flagged:1,unknown:0}};
  const result = {...review,rows:[record,seat],total:{...cash,sale:240000,refunds:100002,verifiedSale:240000,
    verifiedRefunds:70002,confirmed:4,flagged:1},page:{after:"",more:false,last:row.date+"T10:00/"+seat.number}};
  assert.equal(checkedCashReview(result,null,undefined,""),result);
  assert.equal(cashProblems(result.total),2);
  assert.equal(checkedCash(data,record),data);
  assert.throws(() => checkedCash({...data,documents:[sale,part,{...last,status:"pending"}]},record),/changed/);
  assert.throws(() => checkedCash({...data,documents:[sale,part,{...last,reason:"reused"}]},record),/changed/);
  for (const change of [{page:{...result.page,more:true}}, {rows:[seat,record]}, {rows:[record,record]},
    {total:cash}, {csv:"file"}, {date:row.date}, {actor:"owner"}, {rows:[record,{...seat,id:1}]}])
    assert.throws(() => checkedCashReview({...result,...change},null,undefined,""),/inconsistent/);
});

test("reject impossible cash totals even if rows and total agree", () => {
  assert.equal(checkedCashReview(review,null),review);
  for (const patch of [{confirmed:1},{flagged:1.5},{confirmed:3,unknown:0},{unknown:-1},{verifiedSale:100000},
    {verifiedRefunds:50002},{verifiedRefunds:50001},{sale:49999},{pending:2**53},{unknown:0},
    {flagged:"1"},{customer:"extra"},{verifiedRefunds:0}]) {
    const changed = {...cash,...patch};
    assert.throws(() => checkedCashReview({...review,rows:[{...record,cash:changed}],total:changed},null),/inconsistent/,JSON.stringify(patch));
  }
  assert.throws(() => checkedCashReview({...review,rows:[{...record,matched:true,payment:"unpaid"}]},null),/inconsistent/);
});
