import { headers } from "next/headers";
import { notFound } from "next/navigation";
import Play from "../play/play";

export const metadata = { title: "Очередь на корт · MiGO" };

export default async function CourtWaitPage() {
  const request = await headers();
  if (!process.env.CLUB_KEY || !process.env.CLUB_WEB_PORT ||
      request.get("host") !== "127.0.0.1:" + process.env.CLUB_WEB_PORT) notFound();
  return <Play courts/>;
}
