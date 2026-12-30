import assert from "node:assert/strict";
import test from "node:test";
import { checkedReport } from "../app/club/reports/consistency.ts";

const days = ["2028-02-27", "2028-02-28", "2028-02-29", "2028-03-01", "2028-03-02", "2028-03-03", "2028-03-04"];
const date = days[2];
const usage = {
  actor:"owner", days, date,
  rows:[
    {date,court:1,booked:3,attended:1,maintenance:2,cancelled:5,capacity:10},
    {date,court:2,booked:0,attended:0,maintenance:12,cancelled:1,capacity:0},
    {date,court:3,booked:12,attended:12,maintenance:0,cancelled:0,capacity:12},
  ],
  total:{booked:15,attended:13,maintenance:14,cancelled:6,capacity:22},
  csv:"Дата игры;Корт;Часы брони;Посещения;Часы ремонта;Отмены;Часы без ремонта\r\n"+
    "2028-02-29;1;3;1;2;5;10\r\n2028-02-29;2;0;0;12;1;0\r\n2028-02-29;3;12;12;0;0;12\r\n",
};
const finance = {
  actor:"finance", days, date,
  rows:[
    {number:"MG-0001",date,start:"09:00",price:120001,status:"attended",payment:"paid",seat:false,matched:true,provider:"tbank"},
    {number:"MG-0002",date,start:"10:00",price:30000,status:"cancelled",payment:"review",seat:false,matched:false,provider:"local"},
    {number:"OP-0003-1",date,start:"11:00",price:800,status:"cancelled",payment:"refunded",seat:true,matched:true,provider:"yookassa"},
    {number:"OP-0003-2",date,start:"11:00",price:800,status:"cancelled",payment:"requested",seat:true,matched:true,provider:"local"},
    {number:"OP-10001-1",date,start:"20:00",price:0,status:"confirmed",payment:"unpaid",seat:true,matched:true,provider:null},
  ],
  total:{collected:151601,refunded:800,review:30000,requested:800,net:150801,discrepancies:1},
  csv:"Номер;Дата игры;Время;Стоимость (коп.);Бронь;Оплата;Сверка;Чек;Тестовый провайдер\r\n"+
    "MG-0001;2028-02-29;09:00;120001;Посещение;Оплачено;Совпадает;Не выпускался;Т-Банк\r\n"+
    "MG-0002;2028-02-29;10:00;30000;Отменена;Возврат на проверке;Расхождение;Не выпускался;Симулятор клуба\r\n"+
    "OP-0003-1;2028-02-29;11:00;800;Место отменено;Возвращено;Совпадает;Не выпускался;ЮKassa\r\n"+
    "OP-0003-2;2028-02-29;11:00;800;Место отменено;Запрошен возврат;Совпадает;Не выпускался;Симулятор клуба\r\n"+
    "OP-10001-1;2028-02-29;20:00;0;Место подтверждено;Бесплатно;Совпадает;Не выпускался;\r\n",
};

for (const report of [usage, finance]) {
  const check = changes => checkedReport({...report,...changes},report.actor,date);
  test(report.actor + " compares every header and data field, preserving the authorized table", () => {
    assert.equal(check({}).csv,report.csv);
    const lines = report.csv.split("\r\n");
    for (const [i,line] of lines.slice(0,-1).entries()) {
      const fields = line.split(";");
      for (let j=0;j<fields.length;j++) {
        const copy = [...lines];
        copy[i] = fields.with(j,fields[j]+"1").join(";");
        const result = check({csv:copy.join("\r\n")});
        assert.equal(result.csv,null);
        assert.deepEqual(result.rows,report.rows);
      }
    }
    for (const csv of [null,undefined,123,report.csv+"\r\n",lines.toReversed().join("\r\n")]) {
      assert.equal(check({csv}).csv,null);
    }
  });

  test(report.actor + " rejects partial periods, duplicate rows and each contradictory total", () => {
    for (const key of Object.keys(report.total)) {
      assert.throws(()=>check({total:{...report.total,[key]:report.total[key]+1}}),/inconsistent/);
    }
    for (const bad of [null,{},[],[null],report.rows.slice(1),report.rows.with(1,report.rows[0])]) {
      assert.throws(()=>check({rows:bad}),/inconsistent/);
    }
    for (const bad of [days.slice(1), days.with(0,days[1]), days.with(3,"2028-02-30"), days.toReversed()]) {
      assert.throws(()=>check({days:bad}),/inconsistent/);
    }
    assert.throws(()=>check({date:null}),/inconsistent/);
    assert.throws(()=>check({actor:"coach"}),/inconsistent/);
  });
}

test("a broken owner week can retain only the independently checked club dates", () => {
  const week = { ...usage, date:null, rows:usage.rows.slice(1) };
  const failure = (data,actor="owner",date=null,after=undefined) => {
    let problem;
    try { checkedReport(data,actor,date,undefined,after); } catch (error) { problem = error; }
    assert.equal(problem?.message,"inconsistent");
    return problem;
  };
  const error = failure(week);
  assert.deepEqual(error.days,days);
  assert.notEqual(error.days,days);
  assert.deepEqual(Object.keys(error),["days"]);
  for (const change of [{days:days.slice(1)}, {days:days.with(2,"2028-02-30")},
      {days:days.with(0,days[1])}, {actor:"finance"}, {date}, {start:"11:00"}, {page:null}]) {
    assert.equal(failure({...week,...change}).days,undefined);
  }
  assert.equal(failure(week,"owner",null,"").days,undefined);
  assert.equal(failure({...week,date},"owner",date).days,undefined);
  assert.equal(failure({...finance,date:null,rows:[null]},"finance").days,undefined);
});

test("finance binds starts to the requested day, rows and verified export", () => {
  const csv = finance.csv.split("\r\n").slice(0,2).join("\r\n")+"\r\n";
  const first = { ...finance, start:"09:00", rows:[finance.rows[0]], csv,
    total:{collected:120001, refunded:0, review:0, requested:0, net:120001, discrepancies:0} };
  const read = data => checkedReport(data, "finance", date, "09:00");
  assert.equal(read(first).csv, csv);
  assert.equal(read({...first, csv:finance.csv}).csv, null);
  for (const bad of [{...first,start:undefined}, {...first,start:"10:00"}, {...finance,start:"09:00"},
                     {...first,rows:[{...first.rows[0],start:"11:00"}]}]) {
    assert.throws(() => read(bad), /inconsistent/);
  }
  assert.throws(() => checkedReport(first,"finance",date), /inconsistent/);
  assert.throws(() => checkedReport({...first,date:null},"finance",null,"09:00"), /inconsistent/);
  assert.throws(() => checkedReport({...usage,start:"09:00"},"owner",date,"09:00"), /inconsistent/);
});

test("usage rejects impossible hours even when sums agree", () => {
  for (const change of [{capacity:11},{attended:4},{booked:11},{maintenance:-1},{cancelled:0.5}]) {
    const key = Object.keys(change)[0];
    const total = {...usage.total,[key]:usage.total[key]+change[key]-usage.rows[0][key]};
    const rows = usage.rows.with(0,{...usage.rows[0],...change});
    assert.throws(()=>checkedReport({...usage,total,rows},"owner",date),/inconsistent/);
  }
});

test("finance checks references and closed values, with an inclusive 500 row limit", () => {
  for (const change of [{seat:true},{matched:1},{number:"OP-0001-1"},{number:"wrong"},{start:"21:00"},
    {price:Number.MAX_SAFE_INTEGER+1},{provider:"other"},{status:"other"},{payment:"other"},{date:days[1]}]) {
    const rows = finance.rows.with(0,{...finance.rows[0],...change});
    assert.throws(()=>checkedReport({...finance,rows},"finance",date),/inconsistent/);
  }
  const rows = Array.from({length:500},(_,i)=>({...finance.rows[4],number:"OP-10001-"+(i+1)}));
  const total = {collected:0,refunded:0,review:0,requested:0,net:0,discrepancies:0};
  const csv = finance.csv.split("\r\n")[0]+"\r\n"+rows.map(row =>
    row.number+";2028-02-29;20:00;0;Место подтверждено;Бесплатно;Совпадает;Не выпускался;\r\n").join("");
  assert.equal(checkedReport({...finance,rows,total,csv},"finance",date).csv,csv);
  rows.push({...rows[0],number:"OP-10001-501"});
  assert.throws(()=>checkedReport({...finance,rows,total,csv},"finance",date),/inconsistent/);
});

test("only the requested page with strictly ordered public references can be saved", () => {
  const page = {after:"",last:date+"T20:00/OP-10001-1",more:false};
  const data = {...finance,page};
  assert.deepEqual(checkedReport(data,"finance",date,undefined,""),data);
  assert.throws(()=>checkedReport(data,"finance",date), /inconsistent/);
  assert.throws(()=>checkedReport(finance,"finance",date,undefined,""), /inconsistent/);
  for (const invalid of [{...page,more:true},{...page,last:null},{...page,after:page.last},
    {...page,last:date+"T20:00/OP-10001-2"},{...page,last:date+"T20:00/OP-010001-1"}]) {
    assert.throws(()=>checkedReport({...data,page:invalid},"finance",date,undefined,""), /inconsistent/);
  }
  assert.throws(()=>checkedReport({...data,rows:[...data.rows].reverse()},"finance",date,undefined,""), /inconsistent/);
  const after = date+"T09:00/MG-0001";
  assert.throws(()=>checkedReport({...data,page:{...page,after}},"finance",date,undefined,after), /inconsistent/);
  assert.throws(()=>checkedReport({...usage,page},"owner",date), /inconsistent/);
});
