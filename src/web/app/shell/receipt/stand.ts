import "server-only";

// This private launcher uses the SAME staff gateway, port, cookie and D2 issuer
// for the cabinet and its receipts. Never project a LocalClub profile into a second database.
export function receiptStand(headers: Pick<Headers, "get">) {
  const { CLUB_MODE, CLUB_KEY: key, CLUB_WEB_PORT: web, CLUB_API_PORT: api } = process.env;
  const port = (s?: string) => !!s && /^[1-9]\d{0,4}$/.test(s) && Number(s) <= 65535;
  const host = "127.0.0.1:" + web;
  if (CLUB_MODE !== "staff" || !port(web) || !port(api) || web === api ||
      process.env.MIGO_D5_WEB !== web || process.env.MIGO_D5_API !== api ||
      !key || !/^[0-9a-f]{64}$/.test(key) || headers.get("host") !== host) return null;
  return { api, web, key, origin: "http://" + host };
}
