import { headers } from "next/headers";
import StaffShell from "./staff/shell";
import { LoginPolicy } from "./staff/login-policy";

export default async function ClubLayout({ children }: { children: React.ReactNode }) {
  await headers();
  if (process.env.CLUB_MODE !== "staff") return children;
  return <LoginPolicy enabled={process.env.CLUB_CHANNEL_SETTINGS === "1"}>
    <StaffShell>{children}</StaffShell>
  </LoginPolicy>;
}
