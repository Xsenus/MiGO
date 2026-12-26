import { headers } from "next/headers";
import { notFound } from "next/navigation";
import Play from "./play";

export const metadata = { title: "Открытые игры · MiGO" };

export default async function PlayPage() {
  const request = await headers();
  if (!process.env.CLUB_KEY || !process.env.CLUB_WEB_PORT ||
      request.get("host") !== "127.0.0.1:" + process.env.CLUB_WEB_PORT) notFound();
  return <Play />;
}
