import { clubFetch } from "../contract";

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

export async function loadReport(actor: Role, date: string | null, signal: AbortSignal): Promise<ReportData> {
  const res = await clubFetch("/club/reports/data", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ actor, date }),
    cache: "no-store",
    signal: AbortSignal.any([signal, AbortSignal.timeout(10000)]),
  });
  if (!res.ok) throw new Error(res.status === 413 ? "limit" : res.status === 403 ? "denied" : "unavailable");
  const report: ReportData = await res.json();
  if (report.actor !== actor || report.date !== date) throw new Error("unavailable");
  return report;
}

// Both LocalClub exports contain a header followed by one line per row.
export function hasCsv(report: ReportData): report is ReportData & { csv: string } {
  if (typeof report.csv !== "string" || !report.csv.trim()) return false;
  const lines = report.csv.trimEnd().split(/\r?\n/);
  const columns = report.actor === "owner" ? 7 : 9;
  return lines.length === report.rows.length + 1 && lines.every(line => line.split(";").length === columns);
}

export function downloadReport(report: ReportData) {
  if (!hasCsv(report)) throw new Error("incomplete");
  downloadCsv(report.csv, ["MiGO", report.actor, report.date ?? report.days[0] + "_week"].join("-") + ".csv");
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
