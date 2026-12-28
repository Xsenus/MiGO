import { forwardLocal } from "../../local-request";

export function POST(request: Request) {
  if (process.env.CLUB_CHANNEL_SETTINGS === "1") {
    switch (request.headers.get("x-club-operation")) {
      case "request": return forwardLocal(request,"/local/club/staff/channel/request");
      case "approve": return forwardLocal(request,"/local/club/staff/channel/start");
      case "login": return forwardLocal(request,"/local/club/staff/channel");
    }
  }
  return Response.json({ error:"denied" },{ status:404 });
}
