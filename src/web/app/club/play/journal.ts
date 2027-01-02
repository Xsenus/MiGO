import { clubFetch, requestClub, validClientPartition } from "../contract";
import { isCreation, sameCreation, type Creation } from "./decision";
import type { Actor, Player } from "./queue";
import { checkedSeatCharge, type SeatIntent } from "./seat-charge";

// A journal read never contains a write, a board cursor, or the tab's local storage key.
export async function readQueueResult(courts: boolean, actor: Actor, run: string, partition: string,
  command: SeatIntent & { key: string; id?: string; revision?: number; nominee?: Player }) {
  const admin = actor === "admin";
  const creation = admin && isCreation(command);
  const invite = admin && command.action === "invite";
  if (!validClientPartition(partition) || !command.key || !creation && !command.id ||
      invite && (!command.nominee || !command.revision) ||
      admin && !invite && (courts || !creation && command.action !== "hold" && command.action !== "cancel"))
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
      (reply.confirmed !== null && (creation ? !validClientPartition(reply.confirmed) : reply.confirmed !== command.id)))
    throw new Error("Unverified queue receipt");
  if ((admin ? reply.calendarPartition : reply.clientPartition) !== partition) return "denied";
  if (invite) {
    const receipt = reply.invitation;
    if (receipt?.queue !== (courts ? "court" : "seat") || receipt.nominee !== command.nominee ||
        receipt.revision !== command.revision || Object.keys(receipt).length !== 3 || Object.keys(reply).length !== 6)
      throw new Error("Unverified invitation");
    return reply.confirmed === null ? "absent" : "confirmed";
  }
  const charge = !courts && reply.confirmed !== null ? checkedSeatCharge(command, reply.seatCharge) : undefined;
  if (Object.keys(reply).length !== (charge ? 6 : 5)) throw new Error("Unexpected queue receipt fields");
  if (creation && reply.confirmed !== null) return { created: reply.confirmed as string };
  return charge ?? (reply.confirmed === null ? "absent" : "confirmed");
}

// A creation has no game ID until the server assigns one. Use the inclusive cursor to find that
// exact game, even on a later page. The board may have changed since the journal entry.
export async function readCreatedGame(run: string, from: string, command: Creation, current: () => boolean) {
  const response = await clubFetch("/club/play/data", {
    method: "POST", cache: "no-store", redirect: "error", headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ actor: "admin", run, from }), signal: AbortSignal.timeout(10000),
  });
  if (response.status === 403) return "denied";
  const list = await response.json();
  if (response.status === 409 && list?.error === "reset") return "reset";
  if (response.status !== 200 || list?.run !== run || list.key !== null || list.changed !== null ||
      list.clientPartition != null || !Array.isArray(list.board) || list.lookup != null ||
      (!list.board.length && (list.previous || list.next))) throw new Error("Unverified game list");
  const matches = list.board.filter((item: { id: string }) => item.id === from);
  if (matches.length && (matches.length !== 1 || list.board[0] !== matches[0] || !sameCreation(matches[0], command)))
    throw new Error("Unverified game");
  if (!current()) return;
  const access = await requestClub("admin");
  if (access.error === "denied") return "denied";
  if (access.error === "reset" || access.run !== run) return "reset";
  if (!access.calendar || (!matches.length && command.date >= access.calendar.days[0]))
    throw new Error("Missing current game");
  return { list, calendar: access.calendar, past: !matches.length };
}
