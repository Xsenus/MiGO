import { headers } from "next/headers";
import { notFound } from "next/navigation";
import Tariffs from "./tariffs";

export const metadata = { title: "Тарифы кортов · MiGO" };

export default async function TariffsPage() {
  const request = await headers();
  if (!process.env.CLUB_KEY || !process.env.CLUB_WEB_PORT ||
      request.get("host") !== "127.0.0.1:" + process.env.CLUB_WEB_PORT) notFound();
  return <Tariffs />;
}
