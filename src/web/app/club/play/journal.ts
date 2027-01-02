import { clubFetch, validClientPartition } from "../contract";
import type { Actor } from "./queue";
import { checkedSeatCharge, type SeatIntent } from "./seat-charge";

// A journal read never contains a write, a board cursor, or the tab's local storage key.
export async function readQueueResult(courts: boolean, actor: Actor, run: string, partition: string,
  command: SeatIntent & { key: string; id?: string }) {
  const admin = actor === "admin";
  if (!validClientPartition(partition) || !command.key || !command.id ||
      admin && (courts || command.action !== "hold" && command.action !== "cancel"))
    throw new Error("Missing signed queue request");
  const response = await clubFetch(courts ? "/club/wait/data" : "/club/play/data", {
    method: "POST", cache: "no-store", redirect: "error", headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ actor, run, requireClient: admin ? undefined : true, lookup: command }),
    signal: AbortSignal.timeout(10000),
  });
  if (response.status === 403) return "denied";
  if (response.status >= 500) throw new Error("Journal unavailable");
  const reply = await response.json();
  if (response.status === 409 && reply?.error === "reset") return "reset";
  if (response.status !== 200 || reply?.lookup !== true || reply.key !== command.key || reply.run !== run ||
      (reply.confirmed !== null && reply.confirmed !== command.id))
    throw new Error("Unverified queue receipt");
  if ((admin ? reply.calendarPartition : reply.clientPartition) !== partition) return "denied";
  const charge = !courts && reply.confirmed !== null ? checkedSeatCharge(command, reply.seatCharge) : undefined;
  if (Object.keys(reply).length !== (charge ? 6 : 5)) throw new Error("Unexpected queue receipt fields");
  return charge ?? (reply.confirmed === null ? "absent" : "confirmed");
}
