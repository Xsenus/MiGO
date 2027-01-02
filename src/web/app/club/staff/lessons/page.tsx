import { headers } from "next/headers";
import { notFound } from "next/navigation";
import { receiptStand } from "../../../shell/receipt/stand";
import { LessonDesk } from "./lesson-desk";

export const metadata = { title: "Выбор занятия · MiGO" };

export default async function Lessons() {
  const stand = receiptStand(await headers());
  if (!stand?.lessons) notFound();
  return <LessonDesk confirm={stand.confirm} />;
}
