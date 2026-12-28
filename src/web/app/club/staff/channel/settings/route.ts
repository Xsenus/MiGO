import { forwardLocal } from "../../../local-request";

export function POST(request: Request) {
  if (process.env.CLUB_CHANNEL_SETTINGS === "1")
    return forwardLocal(request, "/local/club/staff/channel/settings");
  return Response.json({ error:"denied" },{ status:404 });
}
