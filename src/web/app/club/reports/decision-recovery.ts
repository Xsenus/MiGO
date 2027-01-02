import type { Access, Decision } from "./consistency";

type Area = Pick<Storage,"getItem"|"setItem"|"removeItem">;
export type ReviewAccess = Access & {disputePartition:string|null};
export type Tracking = Record<Decision,string> & {disputePartition:string; sequence:number};
export type PendingDecision = {number:string; sequence:number; proof:string};
type Reply = PendingDecision & Pick<ReviewAccess,"run"|"revision"|"disputePartition"> & {saved:boolean};
export type MissingDecision = {run:string; revision:number; partition:string; reference:string};

const digest = (v:unknown) => typeof v==="string" && /^[0-9a-f]{64}$/.test(v);
const sequence = (n:number) => Number.isInteger(n) && n>0 && n<=2147483647;

export function partitionOf(access:ReviewAccess, previous?:ReviewAccess) {
  const part = access.disputePartition;
  if (access.permitted ? typeof part!=="string" || !/^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/.test(part)
    || part==="00000000-0000-0000-0000-000000000000" : part!==null) throw new Error("inconsistent");
  if (previous && part!==previous.disputePartition) throw new Error("denied");
  return part;
}

export function checkedTracking(value:Tracking|null, access:ReviewAccess, closed:boolean) {
  if (closed && value===null) return;
  if (closed || !value || Object.keys(value).length!==5 || !access.permitted ||
      value.disputePartition!==partitionOf(access) || !sequence(value.sequence)) throw new Error("inconsistent");
  const codes = [value.corrected,value.duplicate,value.reconciled];
  if (!codes.every(digest) || new Set(codes).size!==3) throw new Error("inconsistent");
  return value;
}

// Never persist an inspection, financial facts, a chosen reason or a command.
// The reference is untrusted. Its presence does not authorize even one read.
export function decisionJournal(access:ReviewAccess, storage:()=>Area=()=>sessionStorage) {
  const allowed = partitionOf(access);
  if (!allowed) throw new Error("denied");
  const partition = allowed;
  const slot = "migo.dispute.pending."+partition;
  function encode(item:PendingDecision) {
    const {number,sequence:position,proof} = item;
    const parts = typeof number==="string" && /^(MG|OP)-(\d{4}|[1-9]\d{4,18})(?:-([1-9]\d{0,18}))?$/.exec(number);
    if (!parts || (parts[1]==="OP")!==!!parts[3] || parts[2]==="0000" ||
      [parts[2],parts[3]??"0"].some(n=>n.padStart(19,"0")>"9223372036854775807") ||
      !sequence(position) || !digest(proof)) throw new Error("storage");
    return JSON.stringify({number,sequence:position,proof});
  }
  function load():PendingDecision|undefined {
    const raw = storage().getItem(slot);
    if (raw===null) return;
    if (raw.length>200) throw new Error("storage");
    const item = JSON.parse(raw);
    if (encode(item)!==raw) throw new Error("storage");
    return item;
  }
  function ensure(ref:PendingDecision) {
    if (storage().getItem(slot)!==encode(ref)) throw new Error("storage");
  }
  function stage(number:string,tracking:Tracking,choice:Decision) {
    checkedTracking(tracking,access,false);
    const ref = {number,sequence:tracking.sequence,proof:tracking[choice]};
    if (load()) throw new Error("storage");
    storage().setItem(slot,encode(ref));
    ensure(ref);
    return ref;
  }
  function clear(ref:PendingDecision) {
    ensure(ref);
    storage().removeItem(slot);
    if (load()) throw new Error("storage");
  }
  function resolve(ref:PendingDecision,reply:Reply,finish?:MissingDecision) {
    ensure(ref);
    const {run,revision}=access;
    const reference=encode(ref);
    if (!reply || Object.keys(reply).length!==7 || reply.run!==run || reply.revision!==revision ||
      reply.disputePartition!==partition || encode(reply)!==reference || typeof reply.saved!=="boolean")
      throw new Error("inconsistent");
    if (reply.saved) {
      clear(ref);
      return {text:"Ваше решение по "+ref.number+" сохранено в журнале под № "+ref.sequence+". Проверьте текущее состояние отдельно."};
    }
    if (finish?.run===run && finish.partition===partition && finish.revision===revision && finish.reference===reference) {
      clear(ref);
      return {text:"Решение пока не найдено. Перед новым закрытием сверьте историю."};
    }
    return {text:"Решение пока не найдено. Запрос ещё может выполняться. При завершении проверим журнал ещё раз.",
      missing:{run,revision,partition,reference}};
  }
  return {load,stage,clear,ensure,resolve};
}
