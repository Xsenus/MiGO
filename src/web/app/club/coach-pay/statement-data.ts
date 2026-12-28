import { Denial, reasons, request } from "./contract";

type Outcome = "lesson"|"cancelled"|"no_show";
type RecordedAction = Outcome|"rate_error"|"attendance_error"|"void";
export type Period = {from:string; through:string; coachId:number|null};
export type Statement = Period & {
  rows:{
    number:string; date:string; start:string; court:number; coachId:number; fee:number;
    reason:RecordedAction|null; outcome:Outcome|null; ruleRevision:number|null; sequence:number|null;
    original:number|null; delta:number|null; recorded:number|null;
  }[];
  total:{posted:number; unposted:number; voided:number; original:number; delta:number; recorded:number};
  csv:string;
};

// Match the exact order and units emitted by CoachStatement.cs. Two identical
// malformed responses must never count as confirmation of an export.
const header = "Дата занятия;Время;Тренер №;Бронь;Корт;Работа тренера (коп.);" +
  "Основание;Последнее действие;Редакция правила;Версия;Начислено (коп.);Изменение (коп.);Итог (коп.)";

export async function readStatement(view:string, run:string, period:Period) {
  const {from,through,coachId}=period;
  const response=await request<{run:string;report:Statement}>(view,{action:"statement",run,from,day:through,coachId});
  if (response.run!==run) throw new Denial("reset");
  const report=response.report;
  if (report?.from!==from || report.through!==through || report.coachId!==coachId ||
      !Array.isArray(report.rows) || report.rows.length>500 || typeof report.csv!=="string" ||
      !report.total || report.rows.length!==report.total.posted+report.total.unposted ||
      !Object.values(report.total).every(Number.isSafeInteger) ||
      !report.csv.endsWith("\r\n")) throw new Denial("inconsistent");
  const lines=report.csv.slice(0,-2).split("\r\n");
  if (lines.length!==report.rows.length+1 || lines[0]!==header)
    throw new Denial("inconsistent");
  // Check that the summary, the rows on screen and the download describe one
  // result. Only the server computes compensation and applies tariff policies.
  let original=0,recorded=0,posted=0,voided=0;
  const seen=new Set<string>();
  report.rows.forEach((row,index)=>{
    const fields=lines[index+1].split(";");
    const amounts=[row.ruleRevision,row.sequence,row.original,row.delta,row.recorded];
    if (row.sequence===null) {
      if (row.outcome!==null || row.reason!==null || amounts.some(value=>value!==null))
        throw new Denial("inconsistent");
    } else {
      if (!row.outcome || !row.reason || !amounts.every(Number.isSafeInteger) ||
          row.original! + row.delta! !== row.recorded) throw new Denial("inconsistent");
      original+=row.original!;
      recorded+=row.recorded!;
      posted++;
      if (row.reason==="void") voided++;
    }
    const action=row.reason===null ? "Нет записи" : row.reason===row.outcome ? "Начисление" : reasons[row.reason];
    if (seen.has(row.number) || row.date<from || row.date>through || (coachId!==null && row.coachId!==coachId) ||
        fields.length!==13 || fields[0]!==row.date || fields[1]!==row.start || fields[2]!==String(row.coachId) ||
        fields[3]!==row.number || fields[4]!==String(row.court) || fields[5]!==String(row.fee) ||
        fields[6] !== (row.outcome ? reasons[row.outcome] : "") || fields[7]!==action ||
        amounts.some((value,i)=>fields[i+8] !== (value===null ? "" : String(value)))) throw new Denial("inconsistent");
    seen.add(row.number);
  });
  const total=report.total;
  if (total.original!==original || total.recorded!==recorded || total.delta!==recorded-original ||
      total.posted!==posted || total.voided!==voided) throw new Denial("inconsistent");
  return report;
}
