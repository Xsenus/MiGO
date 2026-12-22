export type Actor = "player" | "guest" | "admin" | "coach";
export type Slot = {
  date: string; // YYYY-MM-DD
  start: string; // HH:mm, club time
  court: number; // 1, 2, 3
  available: boolean;
  elapsed: boolean;
  withCoach: boolean; // can book WITH the coach
  price: number; // kopecks
  coachedPrice: number;
};
export type Booking = {
  id: string;
  number: string;
  date: string;
  start: string;
  court: number;
  coach: boolean;
  player: string;
  price: number;
  version: number;
  status: "confirmed" | "cancelled" | "attended" | "maintenance";
  canChange: boolean;
  canAttend: boolean;
  payment: "unpaid" | "paid" | "refunded" | "review";
  fullRefund: boolean;
};
export type Calendar = {
  days: string[];
  slots: Slot[];
  bookings: Booking[];
  coachName: string;
  zone: string;
};
export type Command = {
  key: string; // crypto.randomUUID(), keep across retries
  action: "book" | "move" | "cancel" | "repair" | "attend" | "pay";
  id?: string;
  version?: number;
  date?: string;
  start?: string;
  court?: number;
  coach?: boolean;
  price?: number;
  customer?: "player" | "guest";
};
export type Reply = {
  calendar?: Calendar;
  result?: { id: string; number: string; version: number };
  error?: "busy" | "stale" | "invalid" | "denied" | "unavailable";
};

export async function requestClub(actor: Actor, command?: Command): Promise<Reply> {
  const response = await fetch("/club/gateway", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ actor, command }),
    cache: "no-store",
    signal: AbortSignal.timeout(10000),
  });
  if (response.status >= 500) throw new Error("unavailable");
  return response.json();
}
