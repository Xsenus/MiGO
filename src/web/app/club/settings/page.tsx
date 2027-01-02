import { headers } from "next/headers";
import { notFound } from "next/navigation";
import Options from "../settings/options";

export const metadata = { title: "Настройки клуба · MiGO" };

export default async function SettingsPage() {
  const request = await headers();
  if (!process.env.CLUB_KEY || !process.env.CLUB_WEB_PORT ||
      request.get("host") !== "127.0.0.1:" + process.env.CLUB_WEB_PORT) notFound();
  return <Options login={false} />;
}
