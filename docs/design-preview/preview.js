"use strict";
const concepts = {
  court: ["01 · БАЗОВОЕ НАПРАВЛЕНИЕ", "Club Court", "Светлый спортивный интерфейс, графит и энергичный лаймовый акцент."],
  night: ["02 · СОВРЕМЕННОЕ НАПРАВЛЕНИЕ", "Urban Night", "Тёмный спорт-tech: спокойная графика и холодный синий для ключевых действий."],
  soft: ["03 · КЛУБНОЕ НАПРАВЛЕНИЕ", "Soft Arena", "Тёплый песочный фон, спокойная зелень и мягкая клубная типографика."],
};
const get = (id) => document.getElementById(id);
document.querySelectorAll('input[name="theme"]').forEach((option) => {
  option.addEventListener("change", () => {
    if (!option.checked || !Object.hasOwn(concepts, option.value)) return;
    document.documentElement.dataset.theme = option.value;
    ["edition", "direction", "lead"].forEach((id, index) => {
      get(id).textContent = concepts[option.value][index];
    });
  });
});
const shownTime = () => new FormData(get("slots")).get("slot");
get("slots").addEventListener("change", () => {
  get("chosen").textContent = shownTime() + " · 60 мин";
  get("notice").textContent = "";
});
get("slots").addEventListener("submit", (event) => {
  event.preventDefault();
  get("notice").textContent = "Демо подтверждения на " + shownTime() + ". Данные не отправлены.";
});
