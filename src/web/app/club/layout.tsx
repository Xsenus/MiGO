import { headers } from "next/headers";
import StaffShell from "./staff/shell";
import { ChannelOptions } from "./staff/device";

export default async function ClubLayout({ children }: { children: React.ReactNode }) {
  await headers();
  if (process.env.CLUB_MODE !== "staff") return children;
  const rules: unknown = JSON.parse(process.env.CLUB_CHANNEL_SIGNIN ?? "[]");
  const options = Array.isArray(rules) ? rules.filter((item): item is string =>
    typeof item === "string" && /^(Max|Telegram)\/(owner|admin|coach|finance)\/(code|linked)$/.test(item)) : [];
  return <ChannelOptions rules={options}><StaffShell>{children}</StaffShell></ChannelOptions>;
}
