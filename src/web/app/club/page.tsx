import { headers } from "next/headers";
import { notFound } from "next/navigation";
import Club from "./club";

export const metadata = { title: "Бронирование корта · MiGO" };

export default async function ClubPage() {
  const request = await headers();
  if (!process.env.CLUB_KEY || !process.env.CLUB_WEB_PORT ||
      request.get("host") !== "127.0.0.1:" + process.env.CLUB_WEB_PORT) {
    notFound();
  }
  return <Club />;
}
