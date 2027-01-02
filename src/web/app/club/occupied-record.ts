import type { Actor, Calendar, Command } from "./contract";

// This is a link to the current occupant in a 409 response, never a receipt for the rejected command.
export function occupiedRecord(actor: Actor, calendar?: Calendar, command?: Command) {
  if (actor !== "admin" || !calendar || !command) return;
  const { action, date, start, court } = command;
  if (action !== "book" && action !== "repair" && action !== "move") return;
  const matches = (row: { date: string; start: string; court: number }) =>
    row.date === date && row.start === start && row.court === court;
  const slots = calendar.slots.filter(matches);
  if (slots.length !== 1 || slots[0].elapsed || slots[0].available) return;

  const active = calendar.bookings.filter(row => matches(row) && row.status !== "cancelled");
  if (active.length !== 1 || active[0].id === command.id) return;
  const { id } = active[0];
  if (calendar.bookings.filter(row => row.id === id).length !== 1) return;
  const outcome = action === "move" ? "Перенос не выполнен." :
    action === "repair" ? "Ремонт не назначен." : "Бронь не создана.";
  return { id, text: outcome + " Корт уже занят." };
}
