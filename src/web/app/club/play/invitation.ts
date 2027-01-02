import { requestClub, type Pending } from "../contract";
import type { Actor } from "./queue";

// Only a lookup can use the run from a freshly authenticated board or a previous empty check.
export type InvitationCheck = boolean | { run: string; finish?: true };

export async function requestInvitation(actor: Actor, saved: Pending, check: InvitationCheck,
  partition: string | null | undefined, active: () => boolean) {
  const observed = partition && typeof check === "object" ? check.run : saved.run;
  const request = { run: observed, command: saved.command };
  let reply = await requestClub(actor, request, !!check, partition);
  if (!active()) return;
  if (partition && reply.error === "reset" && reply.run && observed === saved.run) {
    // The restart raced the first call. Never update the saved command or repeat a write.
    reply = await requestClub(actor, { ...request, run: reply.run }, true, partition);
    if (!active()) return;
  }
  if (partition && reply.error === "reset") throw new Error("Club restarted again during receipt lookup");
  const restarted = !!partition && !!reply.run && reply.run !== saved.run;
  const finish = restarted && typeof check === "object" && check.finish && reply.run === check.run;
  return { reply, restarted, finish };
}
