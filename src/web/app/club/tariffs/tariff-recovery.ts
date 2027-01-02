import type { Actor, Plan, Write } from "./rate-model";

type StorageArea = Pick<Storage,"getItem"|"setItem"|"removeItem">;
export type Reference = { action: Write["action"]; key: string; revision: number };
export type Dismissal = Reference & { partition: string; run: string };

const uuid = (value: unknown) => typeof value==="string" &&
  /^[a-f\d]{8}-(?:[a-f\d]{4}-){3}[a-f\d]{12}$/.test(value) && value!=="00000000-0000-0000-0000-000000000000";
const revision = (v:number) => Number.isInteger(v) && v>0 && v<=2147483647;
function encode(item:Reference, actor:Actor) {
  const {action,key,revision:base}=item;
  if (!uuid(key) || !revision(base) || base===2147483647 ||
    !(action==="add" || action==="reprice" || action==="stop" || action==="policy" && actor==="owner"))
    throw new Error("invalid tariff reference");
  return JSON.stringify({action,key,revision:base});
}

// Store only a reference. A reload must never submit a publication, even after a negative lookup.
export function tariffJournal(plan:Plan, storage:()=>StorageArea=()=>sessionStorage) {
  const {actor,tariffPartition:partition,run}=plan;
  if (!plan.canEdit || !uuid(partition) || !uuid(run) || !revision(plan.revision) ||
      (actor!=="owner" && actor!=="admin")) throw new Error("invalid editor");
  const slot="migo.tariffs.pending."+actor+"."+partition;
  function load() {
    const raw=storage().getItem(slot);
    if (raw===null) return;
    if (raw.length>160) throw new Error("invalid reference size");
    const ref:Reference=JSON.parse(raw);
    if (encode(ref,actor)!==raw) throw new Error("unexpected tariff fields");
    return ref;
  }
  function matches(ref:Reference) {
    return storage().getItem(slot)===encode(ref,actor);
  }
  function stage(ref:Reference) {
    if (ref.revision!==plan.revision || load()) throw new Error("pending tariff");
    storage().setItem(slot,encode(ref,actor));
    if (!matches(ref)) throw new Error("missing tariff");
  }
  function clear(ref:Reference) {
    if (!matches(ref)) throw new Error("changed tariff");
    storage().removeItem(slot);
    if (load()) throw new Error("pending tariff");
  }
  function resolve(ref:Reference,reply:{actor:Actor;run:string;tariffPartition:string;lookup:string;
      key:string;revision:number;saved:number|null},dismiss?:Dismissal) {
    if (reply.actor!==actor || reply.run!==run || reply.tariffPartition!==partition ||
        reply.key!==ref.key || reply.lookup!==ref.action || reply.revision!==plan.revision ||
        reply.saved!==null && (reply.saved!==ref.revision+1 || reply.saved>plan.revision) || !matches(ref))
      throw new Error("unverified tariff reply");
    if (reply.saved!==null) {
      clear(ref);
      return {text:"Изменение сохранено в версии "+reply.saved+". Текущая версия — "+plan.revision+"."};
    }
    if (dismiss?.partition===partition && dismiss.run===run && encode(dismiss,actor)===encode(ref,actor)) {
      clear(ref);
      return {text:"Сверка завершена. Запись не найдена. Перед новой правкой проверьте текущие тарифы."};
    }
    return {text:"В журнале пока нет записи. Запрос ещё может выполняться. При завершении проверим журнал ещё раз.",
      refresh:true,error:true,dismiss:{...ref,partition,run}};
  }
  return {load,stage,clear,resolve,matches};
}
