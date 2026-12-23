import { headers } from "next/headers";
import { notFound } from "next/navigation";

export const metadata = { title: "Кабинет сотрудника · MiGO" };

export default async function StaffPage() {
  if (process.env.CLUB_MODE !== "staff" || !process.env.CLUB_KEY || !process.env.CLUB_WEB_PORT ||
      (await headers()).get("host") !== "127.0.0.1:" + process.env.CLUB_WEB_PORT) notFound();
  // StaffShell also handles direct links to protected modules.
  return null;
}
