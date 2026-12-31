// D5 stand only. A partition is a stable, opaque, non-authorizing ID for one club and profile.
// Never use a login token as a partition. The server independently checks the active session.
type TabStore = Pick<Storage, "getItem" | "setItem" | "removeItem">;
type Lookup = (document: string, signal: AbortSignal) => Promise<string | null>;
type Outcome =
  | { status: "confirmed"; booking: string; minorUnits: string; currency: string; cleared: boolean }
  | { status: "empty" | "damaged" | "unavailable" | "unknown" | "busy" | "inactive" };

function id(value: unknown): value is string {
  return typeof value === "string" && /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/.test(value) &&
    value !== "00000000-0000-0000-0000-000000000000";
}

// Keep the original local text, including both offsets and sub-millisecond digits.
function instant(text: unknown) {
  if (typeof text !== "string") return null;
  const match = /^((?!0000)\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)\.(\d{6})0([+-])(\d\d):([0-5]\d)$/.exec(text);
  if (!match) return null;
  const [, local, fraction, sign, hours, minutes] = match;
  const offset = Number(hours) * 60 + Number(minutes);
  const wall = Date.parse(local + "Z");
  if (offset > 840 || (sign === "-" && !offset) || !Number.isFinite(wall) ||
      new Date(wall).toISOString().slice(0, 19) !== local) return null;
  const utc = wall - (sign === "-" ? -offset : offset) * 60000;
  if (utc < -62135596800000 || (utc === -62135596800000 && fraction === "000000") ||
      utc >= 253402300800000) return null;
  return { utc, fraction };
}

function choice(raw: string, expectedVenue: string) {
  if (typeof raw !== "string" || !raw.length || raw.length > 640) return null;
  try {
    const { format, key, venue, service, edition, court, coach, start, end, minutes, quote, currency, minorUnits }
      = JSON.parse(raw);
    const from = instant(start), to = instant(end);
    if (format !== 1 || typeof key !== "string" || !/^[A-Za-z0-9_-]{1,64}$/.test(key) ||
        venue !== expectedVenue || !id(service) || !id(edition) || !id(court) ||
        (coach !== null && (!id(coach) || coach === court)) || !id(quote) ||
        !from || !to || from.fraction !== to.fraction || !Number.isInteger(minutes) ||
        minutes <= 0 || minutes > 2147483647 || to.utc - from.utc !== minutes * 60000 ||
        typeof currency !== "string" || !/^[A-Z]{3}$/.test(currency) ||
        typeof minorUnits !== "string" || !/^(?:0|[1-9]\d{0,18})$/.test(minorUnits) ||
        (minorUnits.length === 19 && minorUnits > "9223372036854775807")) return null;
    const canonical = { format, key, venue, service, edition, court, coach, start, end, minutes, quote, currency, minorUnits };
    return JSON.stringify(canonical) === raw ? canonical : null;
  } catch {
    return null;
  }
}

function matchedBooking(reply: string | null, raw: string) {
  if (typeof reply !== "string" || reply.length > 720) return null;
  try {
    const { booking, choice } = JSON.parse(reply);
    return id(booking) && JSON.stringify(choice) === raw && JSON.stringify({ booking, choice }) === reply
      ? booking : null;
  } catch {
    return null;
  }
}

export function bookingRecovery(partition: string, venue: string, storage: () => TabStore = () => sessionStorage) {
  const slot = "migo.d5.pending." + partition + "." + venue;
  const current = new AbortController();
  const active = () => !current.signal.aborted && id(partition) && id(venue);
  let busy = false;

  // Only "saved" allows the caller to start its first submission. There is no resend operation.
  function stage(raw: string) {
    if (!active()) return "inactive";
    if (!choice(raw, venue)) return "invalid";
    if (busy) return "pending";
    try {
      const tab = storage();
      const prior = tab.getItem(slot);
      if (prior !== null) return choice(prior, venue) ? "pending" : "damaged";
      tab.setItem(slot, raw);
      return tab.getItem(slot) === raw ? "saved" : "unavailable";
    } catch {
      return "unavailable";
    }
  }

  async function check(lookup: Lookup): Promise<Outcome> {
    if (!active()) return { status: "inactive" };
    if (busy) return { status: "busy" };
    busy = true;
    try {
      const tab = storage();
      const raw = tab.getItem(slot);
      if (raw === null) return { status: "empty" };
      const pending = choice(raw, venue);
      if (!pending) return { status: "damaged" };
      let reply;
      try {
        reply = await lookup(raw, current.signal);
      } catch {
        reply = null;
      }
      if (!active() || tab.getItem(slot) !== raw) return { status: "inactive" };
      const booking = matchedBooking(reply, raw);
      if (!booking) return { status: "unknown" };
      let cleared = false;
      try {
        tab.removeItem(slot);
        cleared = tab.getItem(slot) === null;
      } catch {
        // The authorized answer remains valid. A retained entry can only be checked again.
      }
      return { status: "confirmed", booking, minorUnits: pending.minorUnits, currency: pending.currency, cleared };
    } catch {
      return { status: "unavailable" };
    } finally {
      busy = false;
    }
  }

  // Dispose on any change of profile, club, venue or authorization, even when reselecting the same club.
  return { stage, check, dispose: () => current.abort() };
}
