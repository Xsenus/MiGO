type StorageArea = Pick<Storage,"getItem"|"setItem"|"removeItem">;
type Scope = { run:string; cardPartition:string };
type CardState = { subject:string; revision:number; archived:boolean };
export type CardChange = CardState & {subject:"player"|"guest"};
export type MissingChange = Scope & {key:string};
type Reply = {run:string; cardPartition?:string|null; key?:string|null; outcome?:CardChange|null;
  result:string; cards:CardState[]};
type Resolution = {record?:CardChange; waiting?:MissingChange; finished?:true};

function valid(value:unknown) {
  return typeof value==="string" && /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/.test(value) &&
    value!=="00000000-0000-0000-0000-000000000000";
}
function fail():never { throw new Error("Unverified card change"); }

// Only an opaque request ID lives in this tab. The server independently checks
// the signed-in assignment and returns its own event, never a command to replay.
export function cardJournal({run,cardPartition}:Scope, storage:()=>StorageArea=()=>sessionStorage) {
  if (!valid(run) || !valid(cardPartition)) fail();
  const slot = "migo.card.pending.v1."+cardPartition;
  function load() {
    const value = storage().getItem(slot);
    if (value!==null && !valid(value)) fail();
    return value;
  }
  function stage(key:string) {
    if (!valid(key) || load()!==null) fail();
    storage().setItem(slot,key);
    if (load()!==key) fail();
  }
  function clear(key:string) {
    if (load()!==key) fail();
    storage().removeItem(slot);
    if (load()!==null) fail();
  }
  function resolve(key:string, reply:Reply, finish?:MissingChange):Resolution {
    if (load()!==key || reply.key!==key || reply.run!==run || reply.cardPartition!==cardPartition) fail();
    const record = reply.outcome;
    if (reply.result==="missing" && record===null) {
      if (finish?.run!==run || finish.cardPartition!==cardPartition || finish.key!==key)
        return {waiting:{key,run,cardPartition}};
      clear(key);
      return {finished:true};
    }
    if (reply.result!=="recorded" || !record || Object.keys(record).length!==3 ||
        !["player","guest"].includes(record.subject) || !Number.isInteger(record.revision) ||
        record.revision<2 || record.archived!==(record.revision%2===0)) fail();
    const cards = reply.cards.filter(x=>x.subject===record.subject);
    if (cards.length!==1 || !Number.isInteger(cards[0].revision) || cards[0].revision>2147483647 ||
        cards[0].revision<record.revision || cards[0].archived!==(cards[0].revision%2===0)) fail();
    clear(key);
    return {record};
  }
  return {load,stage,clear,resolve};
}
