import s from "./staff.module.css";

export function ClientRequest({ request, service }: { request: string; service: string }) {
  return <details className={s.approval}>
    <summary>Номер для тестового клиента {service}</summary>
    <p>Скопируйте номер в окно учебного стенда. Затем вернитесь сюда и проверьте результат.</p>
    <textarea className={s.request} readOnly rows={3} dir="ltr" spellCheck={false} autoComplete="off"
      aria-label={"Номер запроса для "+service} translate="no" value={request}
      onFocus={event => {
        // WebKit resets the selection at the end of keyboard focus navigation.
        const field = event.currentTarget;
        requestAnimationFrame(() => {
          if (document.activeElement !== field) return;
          field.select();
          field.scrollIntoView({ block: "center", behavior: "instant" });
        });
      }}
      onClick={event => event.currentTarget.select()}/>
  </details>;
}
