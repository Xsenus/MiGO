import { headers } from "next/headers";
import { notFound } from "next/navigation";
import People from "./people";

export const metadata = { title: "Люди клуба · MiGO" };

export default async function PeoplePage({ searchParams }: { searchParams: Promise<{ role?: string }> }) {
  const request = await headers();
  if (!process.env.CLUB_KEY || !process.env.CLUB_WEB_PORT ||
      request.get("host") !== "127.0.0.1:" + process.env.CLUB_WEB_PORT) notFound();
  return <People initialRole={(await searchParams).role === "owner" ? "owner" : "admin"}/>;
}
