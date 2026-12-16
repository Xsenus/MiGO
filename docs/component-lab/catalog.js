"use strict";
const catalogue = [
 [
  "actions",
  "Действия и навигация",
  [
   [
    "button",
    "Кнопки",
    "<button class='primary' type='button'>Продолжить</button> <button type='button'>Назад</button> <button class='quiet' type='button'>Подробнее</button> <button class='danger' type='button'>Удалить</button> <button disabled>Недоступно</button>",
    "Основная, вторичная, текстовая, опасная, блокировка; ожидание обозначать aria-busy и подписью."
   ],
   [
    "icon-button",
    "Иконка-кнопка",
    "<button type='button' aria-label='Обновить'>↻</button> <button type='button' aria-label='Закрыть'>×</button>",
    "Название обязательно, цель 44 px, не требовать hover."
   ],
   [
    "link",
    "Ссылки",
    "<a href='#calendar'>Перейти к календарю</a> · <a href='#catalog'>К каталогу</a>",
    "Локальную навигацию делать ссылкой; действие — кнопкой."
   ],
   [
    "breadcrumb",
    "Хлебные крошки",
    "<nav aria-label='Путь'><a href='#catalog'>Главная</a> / <span aria-current='page'>Расписание</span></nav>",
    "Сжимать промежуточные, текущую страницу оставлять."
   ],
   [
    "tabs",
    "Вкладки / сегменты",
    "<fieldset class='inline'><legend>Вид</legend><label><input type='radio' name='view' checked> День</label><label><input type='radio' name='view'> Неделя</label></fieldset>",
    "Если меняются панели, использовать полноценный tabs-паттерн; демо — выбор одного режима."
   ],
   [
    "pagination",
    "Пагинация",
    "<nav class='inline' aria-label='Страницы демо'><button type='button' data-page='prev' disabled>Назад</button><button aria-current='page' type='button' data-page='1'>1</button><button type='button' data-page='2'>2</button><button type='button' data-page='next'>Далее</button></nav><output data-page-status>Страница 1 из 2</output>",
    "Для CRM — явный итог, если он известен; для длинной истории — назад/далее по курсору."
   ],
   [
    "stepper",
    "Шаги",
    "<ol class='steps'><li>Время</li><li aria-current='step'>Подтверждение</li><li>Оплата</li></ol>",
    "Не обещать пройденный платёж, пока не подтверждён."
   ],
   [
    "menu",
    "Меню действий",
    "<details><summary>Действия</summary><ul><li>Открыть запись</li><li>Перенести</li><li>Отменить</li></ul></details>",
    "В production меню с клавиатурным управлением; форма не должна скрывать основную команду."
   ]
  ]
 ],
 [
  "fields",
  "Поля, выбор и фильтры",
  [
   [
    "text",
    "Поле и подсказка",
    "<label>Имя <input placeholder='Как к вам обращаться?' aria-describedby='hint-name'></label><small id='hint-name'>Укажите имя для записи</small>",
    "Постоянный label, подсказка не заменяет label."
   ],
   [
    "search",
    "Поиск",
    "<label>Поиск <input type='search' placeholder='Ресурс или услуга'></label>",
    "Отмена предыдущего поиска и игнорирование устаревшего ответа."
   ],
   [
    "invalid",
    "Валидация",
    "<label>Почта <input type='email' aria-invalid='true' aria-describedby='bad-mail' value='client'></label><small class='tone-danger' id='bad-mail'>Добавьте домен после @</small>",
    "Короткая причина и способ исправления; values не стирать."
   ],
   [
    "password",
    "Пароль / код",
    "<label>Пароль <input type='password' autocomplete='new-password'></label><label>Код <input inputmode='numeric' autocomplete='one-time-code' maxlength='6'></label>",
    "Поддерживать вставку, менеджеры паролей и клавиатуру."
   ],
   [
    "textarea",
    "Комментарий",
    "<label>Комментарий <textarea rows='2' placeholder='Необязательно'></textarea></label>",
    "Длина и ошибки до отправки; не собирать лишние данные."
   ],
   [
    "number",
    "Число и единица",
    "<label>Гостей <input type='number' min='1' max='6' value='2'></label>",
    "Единица и границы явные, дроби и запятая проверяются отдельно."
   ],
   [
    "select",
    "Select",
    "<label>Услуга <select><option>Аренда</option><option>Тренировка</option></select></label>",
    "Небольшой фиксированный список — нативный select."
   ],
   [
    "combobox",
    "Combobox с поиском",
    "<label>Тренер <input list='people' placeholder='Начните вводить'></label><datalist id='people'><option value='Тренер A'><option value='Тренер B'></datalist>",
    "Демо нативное; production — один ARIA-combobox, отмена, пусто, загрузка и ошибка."
   ],
   [
    "multiselect",
    "Несколько значений",
    "<fieldset><legend>Услуги</legend><label><input type='checkbox' checked> Аренда</label> <label><input type='checkbox'> Тренировка</label></fieldset>",
    "Выбранные значения доступны для чтения и удаления; число и очистка фильтров видимы."
   ],
   [
    "check",
    "Чекбоксы",
    "<label><input type='checkbox' checked> Подтверждённые</label> <label><input type='checkbox' data-mixed> Все группы</label>",
    "Неопределённое состояние для частичного выбора; объём «выбрать всё» подписан."
   ],
   [
    "radio",
    "Радиогруппа",
    "<fieldset><legend>Длительность</legend><label><input type='radio' name='duration' checked> 60 мин</label> <label><input type='radio' name='duration'> 90 мин</label></fieldset>",
    "Одна группа с легендой, выбор стрелками и Tab."
   ],
   [
    "switch",
    "Переключатель",
    "<label class='switch'><input type='checkbox' role='switch' checked> Напоминания включены</label>",
    "Только настройка немедленного действия; ошибка возвращает предыдущее состояние."
   ],
   [
    "range",
    "Шкала",
    "<label>Горизонт расписания <input type='range' min='1' max='14' value='7'></label>",
    "В продукте продублировать значение числом и полем ввода."
   ],
   [
    "upload",
    "Файл",
    "<label>Файл для проверки <input type='file' accept='.csv'></label>",
    "Приём и серверная проверка отдельно; эскиз ничего не читает и не отправляет."
   ],
   [
    "chips",
    "Фильтры и чипы",
    "<span class='badge'>Сегодня</span> <button type='button' aria-label='Убрать фильтр корт A'>Корт A ×</button> <button type='button'>Очистить</button>",
    "Отдельно выбранное состояние и отложенное применение фильтров."
   ]
  ]
 ],
 [
  "records",
  "Карточки, списки и данные",
  [
   [
    "card",
    "Карточка услуги",
    "<article class='record'><p class='eyebrow'>АРЕНДА</p><strong>Корт A</strong><p>60 минут · тренер по выбору</p><button type='button'>Посмотреть время</button></article>",
    "Иерархия название → параметры → одно основное действие."
   ],
   [
    "profile",
    "Профиль / аватар",
    "<div class='inline'><span class='avatar' aria-hidden='true'>А</span><div><strong>Тренер A</strong><p>Расписание и занятия</p></div></div>",
    "Инициалы — запасной вариант, без выдачи контактов."
   ],
   [
    "tile",
    "Загрузка / KPI",
    "<div class='stats'><div><span>Брони</span><strong>04</strong></div><div><span>Удержано</span><strong>01</strong></div><div><span>Отменено</span><strong>00</strong></div></div>",
    "У каждой метрики смысл, период и единица."
   ],
   [
    "table",
    "Таблица",
    "<div class='table-wrap'><table><caption>Записи за период</caption><thead><tr><th scope='col' aria-sort='ascending'>Время</th><th scope='col'>Ресурс</th><th scope='col'>Итог</th></tr></thead><tbody><tr><th scope='row'>16:00</th><td>Корт A</td><td><span class='badge success'>Оплачено</span></td></tr><tr><th scope='row'>18:00</th><td>Корт B</td><td><span class='badge hold'>Удержание</span></td></tr></tbody></table></div>",
    "Семантика и сортировка; на телефоне сохранять смысл полей при карточном виде."
   ],
   [
    "selection",
    "Мультивыбор таблицы",
    "<label><input type='checkbox' data-mixed> Выбрано частично</label> <button type='button'>Снять выбор</button>",
    "Не выдавать выбор видимой страницы за весь фильтр."
   ],
   [
    "list",
    "Список / действия строки",
    "<ul class='rows'><li>Запись A <button type='button' aria-label='Открыть запись A'>Открыть</button></li><li>Запись B <button type='button' aria-label='Открыть запись B'>Открыть</button></li></ul>",
    "Задать уникальные доступные имена кнопок в production."
   ],
   [
    "group",
    "Группа полей",
    "<fieldset class='record'><legend>Параметры брони</legend><label>Ресурс <select><option>Корт A</option></select></label><label>Дата <input type='date'></label></fieldset>",
    "Визуальная и семантическая группировка совпадают."
   ],
   [
    "chart",
    "График с подписью",
    "<label>Загрузка площадки <meter min='0' max='100' value='65'>65%</meter></label> <strong>65%</strong>",
    "График не единственный источник: текстовое/табличное резюме."
   ],
   [
    "timeline",
    "Лента изменений",
    "<ol class='steps'><li>Создано 14:30</li><li>Оплачено 14:34</li></ol>",
    "Указывать время площадки, автора и состояние, не выводить секреты."
   ]
  ]
 ],
 [
  "calendar",
  "Расписание и временные элементы",
  [
   [
    "date",
    "Дата / время",
    "<label>Дата <input type='date'></label><label>Время <input type='time' value='16:00'></label>",
    "Локаль, ограничения min/max и самостоятельный текст ошибки."
   ],
   [
    "date-range",
    "Диапазон дат",
    "<div class='inline'><label>С <input type='date'></label><label>По <input type='date'></label></div>",
    "Состояния некорректного диапазона, границы суток и локальная зона."
   ],
   [
    "calendar-grid",
    "Сетка даты",
    "<div class='daygrid' aria-label='Демонстрационная неделя'><button type='button'>Пн 12</button><button type='button'>Вт 13</button><button type='button' aria-pressed='true'>Ср 14</button><button disabled>Чт 15</button><button type='button'>Пт 16</button><button type='button'>Сб 17</button><button type='button'>Вс 18</button></div>",
    "В production стрелки/фокус/сегодня/выбрано, не путать локальную и UTC дату."
   ],
   [
    "resource-grid",
    "Сетка ресурсов",
    "<div class='table-wrap'><table><caption>Время площадки</caption><thead><tr><th>Время</th><th>Корт A</th><th>Корт B</th></tr></thead><tbody><tr><th scope='row'>16:00</th><td><button type='button'>Выбрать</button></td><td><span class='badge hold'>Занято</span></td></tr></tbody></table></div>",
    "День/неделя/список, индикатор «сейчас», операции доступны без drag."
   ],
   [
    "availability",
    "Доступный и занятый слот",
    "<div class='inline'><button class='primary' type='button'>16:00 · Свободно</button><button disabled>17:00 · Занято</button></div>",
    "При конфликте предложить альтернативу, сохранять дату/фильтр."
   ],
   [
    "countdown",
    "Отсчёт удержания",
    "<p><strong>02:14</strong> до окончания удержания</p><small>После истечения проверим свободное время снова</small>",
    "Серверный срок; не озвучивать каждую секунду; подтверждение не зависит от анимации."
   ]
  ]
 ],
 [
  "feedback",
  "Состояния, слои и служебные элементы",
  [
   [
    "status",
    "Статусы",
    "<span class='badge success'>✓ Оплачено</span> <span class='badge hold'>◷ Удержание</span> <span class='badge issue'>! Ошибка</span> <span class='badge'>Отменено</span>",
    "У брони, платежа, чека и уведомления разные словари; значок + текст + цвет."
   ],
   [
    "banner",
    "Баннер и offline",
    "<div class='message'>Нет сети. Выбор сохранён на этом экране.</div>",
    "Отдельно offline, устаревшие данные и ошибка сервера."
   ],
   [
    "toast",
    "Ненавязчивое уведомление",
    "<button type='button' data-demo-toast>Показать уведомление</button><p role='status' data-toast></p>",
    "Озвучить один раз; существенная ошибка остаётся в контексте, а не только в toast."
   ],
   [
    "empty",
    "Пусто / нет результатов",
    "<div class='record'><strong>Свободных слотов нет</strong><p>Выберите другую дату или ресурс.</p><button type='button'>Изменить фильтр</button></div>",
    "Пусто — не ошибка сети и не отсутствие прав."
   ],
   [
    "skeleton",
    "Загрузка и прогресс",
    "<div class='skeleton' aria-hidden='true'></div><label>Подготовка отчёта <progress max='100' value='45'>45%</progress></label>",
    "Отличать известный прогресс от ожидания, не сдвигать макет."
   ],
   [
    "dialog",
    "Диалог",
    "<button type='button' data-show-dialog>Открыть диалог</button>",
    "Вход/возврат фокуса, закрытие Escape и сохранение черновика по правилам."
   ],
   [
    "sheet",
    "Нижняя панель",
    "<button type='button' data-show-sheet>Открыть панель</button>",
    "В компактном WebView учитывать клавиатуру и кнопку назад."
   ],
   [
    "tooltip",
    "Подсказка / раскрытие",
    "<details><summary>Что входит?</summary><p>Срок удержания и условия отмены.</p></details>",
    "Не прятать существенное только в tooltip; работать на touch и клавиатуре."
   ],
   [
    "permissions",
    "Нет доступа",
    "<div class='message'><strong>Нет доступа к отчёту</strong><p>Откройте расписание или обратитесь к администратору.</p></div>",
    "Не раскрывать защищённый объект даже в подсказке или кэше."
   ],
   [
    "typography",
    "Текст, код и числа",
    "<p><strong>Заголовок</strong> · основной текст</p><small>Вторичная подпись</small><p class='numeric'>1 234,50 ₽ · 16:00</p>",
    "Дата, часовой пояс, валюта, число и длинный русский текст."
   ],
   [
    "icons",
    "Словарь иконок",
    "<div class='inline'><span class='badge'>+ Добавить</span><span class='badge'>✓ Подтвердить</span><span class='badge'>× Закрыть</span><span class='badge'>◷ Истекает</span><span class='badge'>! Внимание</span></div>",
    "Глифы эскиза, в приложении единый набор Lucide, без смешения стилей."
   ],
   [
    "mascot",
    "Маскот и движение",
    "<div class='inline'><span class='mascot' aria-hidden='true'>••</span><button type='button' data-mascot>Показать движение</button></div>",
    "Нейтральный геометрический образец, не исходный арт клиента; reduced motion — статично."
   ]
  ]
 ]
];

const root = document.documentElement;
const catalog = document.getElementById("catalog");
const mode = document.getElementById("mode");
const state = document.getElementById("state");
const query = document.getElementById("component-filter");
const count = document.getElementById("count");
const get = (id) => document.getElementById(id);
const themeNames = {court:"Club Court",night:"Urban Night",soft:"Soft Arena"};
const stateText = {
  loading:"Данные загружаются, можно вернуться назад.",
  empty:"Элементов нет. Измените фильтр или создайте запись.",
  error:"Не удалось получить данные. Ваш выбор сохранён.",
  offline:"Сети нет. Другие действия требуют подключения.",
  readonly:"Доступен только просмотр. Обратитесь к администратору.",
  disabled:"Недоступно, пока не выполнено условие.",
  success:"Действие подтверждено в демонстрационном сценарии.",
};
function render() {
  let total=0;
  const selected = query.value.toLocaleLowerCase("ru").trim();
  catalog.innerHTML = catalogue.map(([id,title,items]) => {
    const visible=items.filter((item)=>item.slice(0,2).join(" ").toLocaleLowerCase("ru").includes(selected));
    total+=visible.length;
    if(!visible.length) return "";
    return '<section class="group" id="'+id+'"><p class="eyebrow">РАЗДЕЛ КАТАЛОГА</p><h2>'+title+'</h2><div class="samples">'+visible.map(([key,label,html,note]) =>
      '<article class="pane sample" id="sample-'+key+'"><h3>'+label+'</h3><div class="example">'+html+'</div><p class="rule">'+note+'</p></article>').join("")+'</div></section>';
  }).join("");
  catalog.querySelectorAll("[data-mixed]").forEach((el)=>{el.indeterminate=true;});
  count.textContent=total+" из "+catalogue.reduce((n,g)=>n+g[2].length,0)+" образцов";
  pageNumber=1;
  if(!total) catalog.innerHTML='<p class="message">Ничего не найдено. Смените запрос.</p>';
}
function controls(){
  root.dataset.theme=get("theme").value;
  root.dataset.mode=mode.value;
  const name=state.value;
  const area=get("state-preview");
  area.hidden=name==="default";
  area.dataset.state=name;
  get("state-copy").textContent=stateText[name]||"";
  get("theme-heading").textContent=themeNames[root.dataset.theme];
}
["theme","mode","state"].forEach(id=>get(id).addEventListener("change",controls));
query.addEventListener("input",render);
let trigger;
let pageNumber = 1;
const dialog=get("demo-dialog");
dialog.addEventListener("close",()=>trigger?.focus());
catalog.addEventListener("click",event=>{
  const target=event.target.closest("button");
  if(!target) return;
  if(target.hasAttribute("data-show-dialog")||target.hasAttribute("data-show-sheet")){
    trigger=target;
    dialog.dataset.surface=target.hasAttribute("data-show-sheet")?"sheet":"dialog";
    dialog.showModal();
  }
  if(target.dataset.page) {
    const nav=target.closest("nav");
    pageNumber=Math.max(1,Math.min(2,target.dataset.page==="prev"?pageNumber-1:target.dataset.page==="next"?pageNumber+1:Number(target.dataset.page)));
    nav.querySelector("[data-page=prev]").disabled=pageNumber===1;
    nav.querySelector("[data-page=next]").disabled=pageNumber===2;
    nav.querySelectorAll("[aria-current]").forEach(el=>el.removeAttribute("aria-current"));
    const current=nav.querySelector('[data-page="'+pageNumber+'"]');
    current.setAttribute("aria-current","page");
    if(target.disabled) current.focus();
    nav.parentElement.querySelector("[data-page-status]").textContent="Страница "+pageNumber+" из 2";
  }
  if(target.hasAttribute("data-demo-toast")) target.parentElement.querySelector("[data-toast]").textContent="Демонстрация: обновлено.";
  if(target.hasAttribute("data-mascot")){
    const mascot=target.parentElement.querySelector(".mascot");
    mascot.classList.remove("moving");
    requestAnimationFrame(()=>requestAnimationFrame(()=>mascot.classList.add("moving")));
  }
});
render();
controls();
if(/^#sample-[a-z-]+$/.test(location.hash)) requestAnimationFrame(()=>document.getElementById(location.hash.slice(1))?.scrollIntoView());
