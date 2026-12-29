import assert from "node:assert/strict";
import test from "node:test";
import { checkedCash } from "../app/club/reports/consistency.ts";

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
