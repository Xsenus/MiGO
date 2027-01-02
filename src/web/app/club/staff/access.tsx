"use client";

import { createContext, useContext } from "react";
import { Wordmark } from "../club-art";
import c from "../club.module.css";

export const roles = { owner: "Владелец", admin: "Администратор", coach: "Тренер", finance: "Финансы" };
export type Staff = { actor: keyof typeof roles; name: string; view: string; calendarPartition?: string;
  lessonPartition?: string; lessonRecovery?: string;
  personalDevices?: true; staffReissue?: true; staffRecovery?: true; simulatedChannels?: true; roles?: (keyof typeof roles)[] };

// Undefined is the legacy role demo. Null is a visitor of the staff-enabled club.
export const StaffContext = createContext<Staff | null | undefined>(undefined);
export const useStaff = () => useContext(StaffContext);

export function StaffHeader({ user }: { user: Staff }) {
  return <header className={c.top}>
    <div className={c.brand}><Wordmark/><span>Тестовый клуб</span></div>
    <a className={c.jump} href="/club/staff">{user.name} · {roles[user.actor]} · Кабинет</a>
  </header>;
}
