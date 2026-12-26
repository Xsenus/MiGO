import { forwardLocal } from "../../local-request";

export function POST(request: Request) {
  return forwardLocal(request, "/local/club/staff/recovery");
}
