import type { Provider } from "../contract";

export type SeatIntent = { action: string; fee?: number; provider?: Provider };
type SeatCharge = { currency: "RUB"; amount: number; provider: Provider };

// Past terms must match this tab's request even when the club has since disabled that provider.
export function checkedSeatCharge(command: SeatIntent, value: SeatCharge | undefined) {
  const purchase = command.action === "join" || command.action === "accept";
  if (!purchase || command.fee === 0) {
    if (value !== undefined || command.provider !== undefined || !purchase && command.fee !== undefined)
      throw new Error("Unexpected charge");
    return;
  }
  if (!value || Object.keys(value).length !== 3 || value.currency !== "RUB" ||
      !Number.isSafeInteger(value.amount) || value.amount <= 0 || value.amount > 100_000_000 ||
      value.amount !== command.fee || value.provider !== (command.provider ?? "local") ||
      !["local", "yookassa", "tbank"].includes(value.provider)) throw new Error("Unverified seat charge");
  return value;
}
