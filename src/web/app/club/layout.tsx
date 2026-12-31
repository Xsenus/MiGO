import { headers } from "next/headers";
import StaffShell from "./staff/shell";
import { LoginPolicy } from "./staff/login-policy";
import { receiptStand } from "../shell/receipt/stand";

export default async function ClubLayout({ children }: { children: React.ReactNode }) {
  const request = await headers();
  if (process.env.CLUB_MODE !== "staff") return children;
  if (receiptStand(request)) return <StaffShell receiptsOnly>{children}</StaffShell>;
  return <LoginPolicy enabled={process.env.CLUB_CHANNEL_SETTINGS === "1"}>
    <StaffShell>{children}</StaffShell>
  </LoginPolicy>;
}
