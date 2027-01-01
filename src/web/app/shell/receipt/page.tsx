import { headers } from "next/headers";
import { notFound, redirect } from "next/navigation";
import { receiptStand } from "./stand";

export default async function ReceiptPage() {
  if (receiptStand(await headers())?.lessons !== false) notFound();
  redirect("/club/staff/receipts");
}
