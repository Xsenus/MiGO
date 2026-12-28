import { headers } from "next/headers";
import { notFound } from "next/navigation";
import Channels from "./channels";

export const metadata = { title: "Каналы уведомлений · MiGO" };

export default async function ChannelsPage({ searchParams }: { searchParams: Promise<{ role?: string }> }) {
  const request = await headers();
  if (!process.env.CLUB_KEY || !process.env.CLUB_WEB_PORT ||
      request.get("host") !== "127.0.0.1:" + process.env.CLUB_WEB_PORT) notFound();
  const { role } = await searchParams;
  return <Channels initial={role === "admin" || role === "owner" || role === "guest" ? role : "player"}/>;
}
