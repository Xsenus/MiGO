import { headers } from "next/headers";
import { notFound } from "next/navigation";
import CoachPay from "./coach-pay";

export const metadata = { title: "Начисления тренерам · MiGO" };

export default async function CoachPayPage() {
  if (process.env.CLUB_MODE !== "staff" || !process.env.CLUB_KEY || !process.env.CLUB_WEB_PORT ||
      (await headers()).get("host") !== "127.0.0.1:" + process.env.CLUB_WEB_PORT) notFound();
  return <CoachPay/>;
}
