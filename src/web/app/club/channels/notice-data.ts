export type Reviewer = "admin" | "owner";
export type Policy = { run: string; revision: number; admin: boolean; permitted: boolean };
export const parties = { admin: "Администраторы", player: "Игрок", guest: "Гость" };
export const titles = {
  book: "Подтверждение брони", move: "Перенос брони", cancel: "Отмена брони", pay: "Оплата",
  seat_offer: "Предложение места", court_offer: "Предложение корта", decision: "Недобор участников",
  hold: "Игра состоится", game_cancelled: "Игра отменена", refund_requested: "Заявка на возврат",
};

export const results = {
  absent: "В ящике нет сообщения",
  present: "Сообщение уже в ящике",
  different: "Содержимое отличается. Нужна сверка",
  expired: "Срок предложения истёк",
  blocked: "Доступ получателя закрыт",
  repeated: "Сообщение восстановлено",
};
export type Item = {
  handle: string; recipient: keyof typeof parties; kind: keyof typeof titles; starts: string; court: number;
  created: string; expires: string | null; status: keyof typeof results; byRole: Reviewer | null;
  own: boolean; repeatedAt: string | null;
};
export const filters = {
  all: "Все задания", missing: "Нет в ящике", different: "Нужна сверка", repeated: "Восстановлены вручную",
};
export type Filter = keyof typeof filters;
export type Page = Pick<Policy, "run" | "revision"> & { items: Item[]; more: boolean; filter?: Exclude<Filter, "all"> };

function ensure(ok: unknown): asserts ok {
  if (!ok) throw new Error("incomplete");
}

export function checkedPolicy(value: Policy, actor: Reviewer, previous?: Policy) {
  ensure(value && Object.keys(value).length === 4 && typeof value.run === "string" &&
    /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/.test(value.run) &&
    Number.isSafeInteger(value.revision) && value.revision >= 0 && typeof value.admin === "boolean" &&
    value.permitted === (actor === "owner" || value.admin));
  if (previous) ensure(actor === "owner" && value.run === previous.run && value.admin !== previous.admin &&
    value.revision === previous.revision + 1);
  return value;
}

function time(text: string | null) {
  return typeof text === "string" && /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?\+07:00$/.test(text) &&
    Number.isFinite(Date.parse(text));
}

export function checkedPage(page: Page, policy: Policy, actor: Reviewer, selected?: Item, before?: string,
  filter: Filter = "all") {
  ensure(policy.permitted && page && Object.hasOwn(filters,filter) && page.run === policy.run &&
    (filter === "all" ? Object.keys(page).length === 4 && !Object.hasOwn(page,"filter") :
      !selected && Object.keys(page).length === 5 && page.filter === filter) &&
    page.revision === policy.revision && Array.isArray(page.items) && page.items.length <= 10 &&
    typeof page.more === "boolean" && (!page.more || page.items.length === 10));
  const seen = new Set([before]);
  let created = Infinity;
  for (const item of page.items) {
    ensure(item && Object.keys(item).length === 11 && typeof item.handle === "string" &&
      /^[a-f0-9]{64}$/.test(item.handle) && !seen.has(item.handle) &&
      typeof item.recipient === "string" && Object.hasOwn(parties,item.recipient) &&
      typeof item.kind === "string" && Object.hasOwn(titles,item.kind) &&
      typeof item.status === "string" && Object.hasOwn(results,item.status) &&
      time(item.created) && time(item.starts) && (item.expires === null || time(item.expires)) &&
      Number.isInteger(item.court) && item.court >= 1 && item.court <= 3 && typeof item.own === "boolean");
    if (filter === "missing") ensure(["absent","blocked","expired"].includes(item.status));
    else if (filter !== "all") ensure(item.status === filter);
    if (item.status === "repeated")
      ensure(time(item.repeatedAt) && (item.byRole === "admin" || item.byRole === "owner") &&
        (!item.own || item.byRole === actor));
    else ensure(item.repeatedAt === null && item.byRole === null && !item.own);
    seen.add(item.handle);
    ensure(Date.parse(item.created) <= created);
    created = Date.parse(item.created);
  }
  if (selected) {
    const row = page.items[0];
    ensure(page.items.length === 1 && !page.more && row.handle === selected.handle &&
      row.recipient === selected.recipient && row.kind === selected.kind && row.court === selected.court &&
      row.created === selected.created && row.starts === selected.starts && row.expires === selected.expires);
  }
  return page;
}
