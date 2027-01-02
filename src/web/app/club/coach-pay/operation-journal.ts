import type { Snapshot, Write } from "./contract";

type Area = Pick<Storage,"getItem"|"setItem"|"removeItem">;
const outcomes = {
  set:"Правило сохранено", stop:"Правило остановлено", record:"Начисление сохранено",
  record_no_show:"Начисление за неявку сохранено", correct:"Исправление сохранено", void:"Начисление аннулировано",
};
type Operation = keyof typeof outcomes;
export type Reference = {lookup:Operation; key:string} & ({revision:number}|{sequence:number});
export type Dismissal = {run:string; partition:string; reference:Reference};
export type Receipt = {run:string; coachPayPartition:string; key:string; lookup:string; saved:number|null};
const uuid = (v:unknown)=>typeof v==="string" && /^[a-f\d]{8}-(?:[a-f\d]{4}-){3}[a-f\d]{12}$/.test(v)
  && v!=="00000000-0000-0000-0000-000000000000";
const version = (v:number)=>Number.isInteger(v) && v>=0 && v<2147483647;
function canonical(item:Reference):Reference {
  const {lookup,key}=item;
  if (!uuid(key)) throw new Error("Missing operation key");
  if (lookup==="set" || lookup==="stop") {
    if ("revision" in item && version(item.revision)) return {lookup,key,revision:item.revision};
  } else if ("sequence" in item && version(item.sequence)) {
    if (item.sequence===0 ? lookup==="record" || lookup==="record_no_show" : lookup==="correct" || lookup==="void")
      return {lookup,key,sequence:item.sequence};
  }
  throw new Error("Invalid coach operation");
}

export function reference(write:Write):Reference {
  const {key,action,sequence,revision,reason}=write;
  const lookup=(action==="correct" && reason==="void" ? "void" : action) as Operation;
  return canonical(typeof sequence==="number" ? {key,lookup,sequence} : {key,lookup,revision});
}

// The slot is only a namespace. Authorization and journal selection belong to D2.
export function operationJournal(snapshot:Pick<Snapshot,"run"|"revision"|"coachPayPartition">,
  storage:()=>Area=()=>sessionStorage) {
  const {run,coachPayPartition:partition,revision}=snapshot;
  if (!uuid(run) || !uuid(partition) || !Number.isInteger(revision) || revision<0 || revision>2147483647)
    throw new Error("Missing owner context");
  const slot="migo.coach-pay.pending."+partition;
  const encode=(ref:Reference)=>JSON.stringify(canonical(ref));
  function load():Reference|undefined {
    const raw=storage().getItem(slot);
    if (raw===null) return;
    if (raw.length>150) throw new Error("Invalid reference size");
    const ref:Reference=JSON.parse(raw);
    if (raw!==encode(ref)) throw new Error("Invalid stored reference");
    return ref;
  }
  function ensure(ref:Reference) {
    if (storage().getItem(slot)!==encode(ref)) throw new Error("Changed reference");
  }
  function stage(ref:Reference) {
    if (load() || "revision" in ref && ref.revision!==revision) throw new Error("Pending operation");
    storage().setItem(slot,encode(ref));
    ensure(ref);
  }
  function clear(ref:Reference) {
    ensure(ref);
    storage().removeItem(slot);
    if (load()) throw new Error("Pending operation");
  }
  function resolve(ref:Reference,reply:Receipt,dismiss?:Dismissal):{text:string;dismiss?:Dismissal} {
    ensure(ref);
    const rule="revision" in ref;
    const expected=(rule ? ref.revision : ref.sequence)+1;
    if (!reply || Object.keys(reply).length!==5 || reply.run!==run || reply.coachPayPartition!==partition ||
      reply.lookup!==ref.lookup || reply.key!==ref.key ||
      reply.saved!==null && (reply.saved!==expected || rule && reply.saved>revision))
      throw new Error("Unverified operation");
    if (reply.saved!==null) {
      clear(ref);
      return {text:outcomes[ref.lookup]+". "+(rule?"Редакция правила":"Версия начисления")+" "+expected+"."};
    }
    if (dismiss?.run===run && dismiss.partition===partition && encode(dismiss.reference)===encode(ref)) {
      clear(ref);
      return {text:"Запись не найдена. Перед новой операцией сверьте историю."};
    }
    return {text:"В журнале пока нет записи. Запрос ещё может выполняться. При завершении проверим журнал ещё раз.",
      dismiss:{run,partition,reference:ref}};
  }
  return {stage,load,clear,ensure,resolve};
}
