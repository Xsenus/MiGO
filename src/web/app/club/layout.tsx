import { headers } from "next/headers";
import StaffShell from "./staff/shell";

export default async function ClubLayout({ children }: { children: React.ReactNode }) {
  await headers();
  return process.env.CLUB_MODE === "staff" ? <StaffShell>{children}</StaffShell> : children;
}
