import { useEffect, useLayoutEffect, useRef, useState, type FormEvent } from "react";
import { checkedClientOriginal, checkedOriginal, clubFetch, receiptBooking, receiptNumber, staffView } from "./contract";
import type { Booking, OriginalReceipt, ReceiptQuery } from "./contract";
import { BookingCost, period, price } from "./club-schedule";
import s from "./club.module.css";
import r from "./receipt-finder.module.css";

type Client = { actor: "player" | "guest"; partition: string };
type Props = ({ view: string; client?: never } | { view?: never; client: Client }) & {
  run: string; bookings: Booking[];
  statuses: Record<Booking["status"], string>; locked: boolean; chosenDay?: string;
  reveal: (row: Booking) => void; refresh: () => void;
};
const dateLabel = new Intl.DateTimeFormat("ru-RU", { dateStyle: "long", timeZone: "UTC" });
const hours = Array.from({ length: 12 }, (_, i) => String(i + 9).padStart(2, "0") + ":00");
type Answer = { run: string; receipt: OriginalReceipt | null } | { error: string; retry?: boolean };
const unavailable = "Не удалось получить ответ. Проверьте соединение и повторите поиск.";

export function ReceiptFinder(props: Props) {
  const [open, setOpen] = useState(false);
  // Native toggle events may coalesce when an operator closes and immediately reopens.
  return <details className={s.finder} data-receipt-finder="" open={open}>
    <summary tabIndex={0} onClick={event => {
      event.preventDefault();
      setOpen(value => !value);
    }}>Мои квитанции</summary>
    {open && <Search {...props}/>}
  </details>;
}

function Search(props: Props) {
  const { view, run, locked } = props;
  const [slot, setSlot] = useState(false);
  const [state, setState] = useState<Answer | "loading">();
  const loading = state === "loading";
  const answer = state === "loading" ? undefined : state;
  const current = useRef<AbortController | null>(null);
  const result = useRef<HTMLDivElement>(null);
  const form = useRef<HTMLFormElement>(null);
  const focusReply = useRef(false);

  function clear() {
    current.current?.abort();
    current.current = null;
    setState(undefined);
  }
  useEffect(() => {
    window.addEventListener("pagehide", clear);
    return () => {
      current.current?.abort();
      window.removeEventListener("pagehide", clear);
    };
  }, []);
  useLayoutEffect(() => {
    const node = result.current;
    if (answer && focusReply.current && node) {
      // Some browsers reveal only the first line of the focused status. Keep
      // the outline in view, or start at the title if large text fills the screen.
      node.focus({ preventScroll: true });
      const { top, bottom, height } = node.getBoundingClientRect();
      if (top < 12 || bottom > window.innerHeight - 12) {
        node.scrollIntoView({ block: height + 24 > window.innerHeight ? "start" : "center", behavior: "instant" });
      }
    }
    focusReply.current = false;
  }, [answer]);

  async function find(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (locked || current.current || !run || staffView() !== view) return;
    const fields = new FormData(event.currentTarget);
    const number = receiptNumber(String(fields.get("reference") ?? ""));
    if (!slot && !number) {
      focusReply.current = true;
      setState({ error: "Введите полный номер, например MG-0042 или 0042." });
      return;
    }
    const query: ReceiptQuery = slot
      ? { date: String(fields.get("original-date")), court: Number(fields.get("original-court")), start: String(fields.get("original-time")) }
      : { number: number! };
    const controller = new AbortController();
    current.current = controller;
    setState("loading");
    const next = await requestOriginal(run, query, controller.signal, props.client);
    if (current.current !== controller) return;
    current.current = null;
    if (staffView() !== view || !form.current?.closest("details")?.open) {
      setState(undefined);
      return;
    }
    focusReply.current = form.current.contains(document.activeElement);
    setState(next);
  }

  const original = answer && "receipt" in answer && answer.run === run ? answer.receipt : undefined;
  return <form ref={form} autoComplete="off" role="search" aria-label="Поиск своей квитанции" className={r.search} onSubmit={find}>
    <p>{props.client ? "Здесь можно найти бронь, которую вы сами оформили в этом профиле. Если её перенесли, укажите первоначальное время."
      : "Только брони и ремонт, которые вы оформили в этом клубе."}</p>
    <div role="group" aria-label="Способ поиска" className={r.modes}>
      <button type="button" aria-pressed={!slot} onClick={() => { if (slot) { clear(); setSlot(false); } }}>По номеру</button>
      <button type="button" aria-pressed={slot} onClick={() => { if (!slot) { clear(); setSlot(true); } }}>По времени</button>
    </div>
    <div hidden={slot}>
      <label htmlFor="receipt-ref">Номер на квитанции</label>
      <input id="receipt-ref" name="reference" type="search" autoComplete="off" disabled={slot} required
        onChange={clear} maxLength={32} placeholder="Например, MG-0042…" spellCheck={false}/>
    </div>
    <div hidden={!slot}>
      <label htmlFor="receipt-date">Дата при оформлении</label>
      <input id="receipt-date" name="original-date" type="date" disabled={!slot} required onChange={clear}/>
      <div className={r.pair}>
        <label>Начало
          <select name="original-time" disabled={!slot} required defaultValue="" onChange={clear}>
            <option value="" disabled>Час</option>
            {hours.map(time => <option key={time}>{time}</option>)}
          </select>
        </label>
        <label>Корт
          <select name="original-court" disabled={!slot} required defaultValue="" onChange={clear}>
            <option value="" disabled>Номер</option>
            {[1, 2, 3].map(n => <option key={n} value={n}>Корт {n}</option>)}
          </select>
        </label>
      </div>
      <p>Время клуба · Новосибирск</p>
    </div>
    <button className={s.primary} type="submit" disabled={locked} aria-disabled={loading} aria-busy={loading}>
      {loading ? "Ищем квитанцию…" : answer && "error" in answer && answer.retry ? "Повторить поиск" : "Найти квитанцию"}
    </button>
    {loading && <button type="button" onClick={() => {
      clear();
      form.current?.querySelector<HTMLButtonElement>('[type="submit"]')?.focus();
    }}>Отменить поиск</button>}
    {answer && <div className={r.result} tabIndex={-1} ref={result} role="status">
      {"error" in answer ? <p className={r.problem}>{answer.error}</p> :
        original === null ? <p>Однозначного совпадения нет. Проверьте номер или исходные дату, время и корт.</p> :
        original && <ReceiptCard {...props} original={original}/>}
    </div>}
  </form>;
}

async function requestOriginal(run: string, query: ReceiptQuery, signal: AbortSignal, client?: Client): Promise<Answer> {
  try {
    const selector = { run, ...query };
    const response = await clubFetch(client ? "/club/receipt" : "/club/staff/receipt", {
      method: "POST", cache: "no-store", redirect: "error",
      signal: AbortSignal.any([signal, AbortSignal.timeout(10000)]),
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(client ? { actor: client.actor, query: selector } : selector),
    });
    if (response.status === 200) {
      try {
        const reply = await response.json();
        return { run, receipt: client ? checkedClientOriginal(reply, run, query, client.partition)
          : checkedOriginal(reply, run, query) };
      } catch {
        return { error: "Не удалось сверить квитанцию. Повторите поиск.", retry: true };
      }
    }
    if (response.status === 403 || response.status === 409)
      return { error: client ? "Не удалось подтвердить доступ. Войдите в свой профиль ещё раз."
        : "Не удалось подтвердить доступ. Откройте кабинет и войдите снова." };
    if (response.status === 400) return { error: "Проверьте данные для поиска и попробуйте ещё раз." };
    return { error: unavailable, retry: true };
  } catch {
    return { error: unavailable, retry: true };
  }
}

function ReceiptCard({ original, bookings, statuses, locked, chosenDay, reveal, refresh }: Props & { original: OriginalReceipt }) {
  const row = receiptBooking(original, bookings);
  const changed = row &&
    (row.date !== original.date || row.start !== original.start || row.court !== original.court);
  return <>
    <strong>{original.kind === "repair" ? "Ремонт" : "Бронь"} № <span translate="no">{original.number}</span></strong>
    <div>
      <b>При оформлении</b>
      <p>{dateLabel.format(new Date(original.date))}</p>
      <p>{period(original.start)} · Корт {original.court}</p>
    </div>
    {original.price && <div className={r.amounts}>
      <b>Стоимость по квитанции</b>
      <BookingCost {...original.price}/>
      <p>Оплату проверяйте отдельно.</p>
    </div>}
    {row ? <>
      <div className={r.now}>
        <b>В расписании · {statuses[row.status]}</b>
        {changed && <p>Запись перенесли.</p>}
        <p>{dateLabel.format(new Date(row.date))}</p>
        <p>{period(row.start)} · Корт {row.court}</p>
        {original.price && row.version > 1 && row.status !== "cancelled" && row.price !== original.price.total &&
          <p>Стоимость в расписании · <b>{price(row.price)}</b></p>}
      </div>
      {chosenDay && chosenDay !== row.date && <p>Откроется другой день. Время нужно будет выбрать заново.</p>}
      {!locked && <a tabIndex={0} href={"#booking-" + row.id} onClick={() => reveal(row)}>Открыть текущую запись</a>}
    </> : <>
      <p>Карточка недоступна в загруженном расписании.</p>
      <button type="button" disabled={locked} onClick={refresh}>Обновить расписание</button>
    </>}
  </>;
}
