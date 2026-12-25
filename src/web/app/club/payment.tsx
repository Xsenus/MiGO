import type { Provider } from "./contract";

export const providers = { local: "Симулятор клуба", yookassa: "ЮKassa", tbank: "Т-Банк" };

export function Payment({ options, value, choose }: {
  options: Provider[]; value?: Provider; choose: (value: Provider) => void;
}) {
  if (!options.length) return <p>Клуб приостановил тестовую оплату.</p>;
  if (options.length === 1) return <p>Тестовая оплата · {providers[options[0]]}</p>;
  return <label>Тестовая оплата{" "}
    <select value={value} onChange={event => choose(event.target.value as Provider)}>
      {options.map(id => <option key={id} value={id}>{providers[id]}</option>)}
    </select>
  </label>;
}
