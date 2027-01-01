import { headers } from "next/headers";
import { notFound } from "next/navigation";
import { receiptStand } from "../../../shell/receipt/stand";
import { CabinetReceipts } from "./cabinet-receipts";

export const metadata = { title: "Мои квитанции · MiGO" };

export default async function StaffReceipts() {
  if (receiptStand(await headers())?.lessons !== false) notFound();
  return <CabinetReceipts />;
}
