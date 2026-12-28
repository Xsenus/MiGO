import { headers } from "next/headers";
import { notFound } from "next/navigation";
import Report from "./report";

export const metadata = { title: "Отчёты клуба · MiGO" };

export default async function ReportPage() {
  const request = await headers();
  if (!process.env.CLUB_KEY || !process.env.CLUB_WEB_PORT ||
      request.get("host") !== "127.0.0.1:" + process.env.CLUB_WEB_PORT) {
    notFound();
  }
  return <Report />;
}
