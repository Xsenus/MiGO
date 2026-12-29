import { clubFetch } from "../contract";
import { checkedReasons, checkedReport, checkedSummary, type OwnerSummary, type ReasonReport } from "./consistency";

export type Role = "owner" | "finance";

type Period = {
  days: string[]; // YYYY-MM-DD
  date: string | null; // null = all seven days
  csv?: string | null;
};

type Usage = {
  booked: number; // hours, confirmed + attended
  attended: number;
  maintenance: number;
  cancelled: number; // cancelled reservations, excluding repairs
  capacity: number; // hours excluding repairs
};

type Money = {
  collected: number; // simulated payments including subsequently refunded
  refunded: number;
  review: number; // manual refund review
  requested: number; // pending test refunds for paid reservations and seats
  net: number; // collected - refunded
  discrepancies: number;
};

export type ReportData = Period & (
  | {
      actor: "owner";
      total: Usage;
      rows: (Usage & { court: number; date: string })[];
    }
  | {
      actor: "finance";
      start?: string;
      total: Money;
      rows: {
        number: string;
        date: string;
        start: string;
        price: number;
        status: "confirmed" | "cancelled" | "attended";
        payment: "paid" | "unpaid" | "refunded" | "review" | "requested";
        provider: import("../contract").Provider | null;
        seat: boolean;
        matched: boolean; // entry vs event journal, NOT provider
      }[];
    }
);

async function requestReport(actor: Role, date: string | null, signal: AbortSignal,
  mode?: "discrepanciesOnly" | "discrepancySummary", start?: string) {
  const res = await clubFetch("/club/reports/data", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(mode ? { actor, date, start, [mode]: true } : { actor, date, start }),
    cache: "no-store",
    signal: AbortSignal.any([signal, AbortSignal.timeout(10000)]),
  });
  if (mode === "discrepancySummary" && res.status === 409) throw new Error("unsupported");
  if (!res.ok) throw new Error(res.status === 413 ? "limit" : res.status === 403 ? "denied" : "unavailable");
  return res.json();
}

export async function loadReport(actor: Role, date: string | null, signal: AbortSignal, start?: string): Promise<ReportData> {
  return checkedReport(await requestReport(actor, date, signal, undefined, start), actor, date, start);
}

export async function loadReasons(date: string | null, signal: AbortSignal, start?: string): Promise<ReasonReport> {
  return checkedReasons(await requestReport("finance", date, signal, "discrepanciesOnly", start), date, start);
}

export async function loadSummary(date: string | null, signal: AbortSignal): Promise<OwnerSummary> {
  return checkedSummary(await requestReport("owner", date, signal, "discrepancySummary"), date);
}

// checkedReport removes the CSV if any field differs from the verified rows.
export function hasCsv(report: ReportData): report is ReportData & { csv: string } {
  return typeof report.csv === "string" && report.csv.length > 0;
}

export function downloadReport(report: ReportData) {
  if (!hasCsv(report)) throw new Error("incomplete");
  const parts = ["MiGO", report.actor, report.date ?? report.days[0] + "_week"];
  if (report.actor === "finance" && report.start) parts.push(report.start.replace(":", ""));
  downloadCsv(report.csv, parts.join("-") + ".csv");
}

export function downloadCsv(csv: string, filename: string) {
  const link = document.createElement("a");
  const href = URL.createObjectURL(new Blob(["\uFEFF", csv], { type: "text/csv;charset=utf-8" }));
  try {
    link.href = href;
    link.download = filename;
    link.click();
  } finally {
    // Let the browser start reading the file, even if the click handler throws.
    setTimeout(() => URL.revokeObjectURL(href), 1000);
  }
}
