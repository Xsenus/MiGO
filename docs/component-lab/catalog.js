"use strict";
const catalogue = [
 [
  "actions",
  "Действия и навигация",
  [
   [
    "button",
    "Кнопки",
    "<div class=\"inline\"><button class=\"primary\" type=\"button\" data-jump=\"sample-availability\">Выбрать время</button><button class=\"quiet\" type=\"button\" data-jump=\"sample-link\">Условия отмены</button><button class=\"danger\" type=\"button\" data-show-dialog data-dialog-kind=\"cancel\">Отменить бронь</button></div><p class=\"hint\">Подтверждение отмены открывается отдельно.</p>",
    "Одна главная команда. Опасная требует подтверждения."
   ],
   [
    "icon-button",
    "Иконка-кнопка",
    "<div class=\"inline\"><button class=\"action-icon\" aria-label=\"Обновить расписание\" type=\"button\" data-result=\"Доступность сверена в демо\"><svg class=\"glyph\" aria-hidden=\"true\" viewBox=\"0 0 24 24\"><use href=\"#i-refresh\"></use></svg></button><button class=\"action-icon quiet\" aria-label=\"Закрыть детали\" type=\"button\" data-result=\"Детали закрыты в демо\"><svg class=\"glyph\" aria-hidden=\"true\" viewBox=\"0 0 24 24\"><use href=\"#i-close\"></use></svg></button><span role=\"status\" data-result-target>Расписание</span></div>",
    "Единый штрих. Доступное имя описывает действие, не форму иконки."
   ],
   [
    "link",
    "Ссылки",
    "<div class=\"inline\"><a href=\"#sample-calendar-grid\" data-jump=\"sample-calendar-grid\">Открыть сетку недели</a><a href=\"#catalog\" data-jump=\"catalog\">К началу каталога</a></div>",
    "Ссылка ведёт к разделу даже при активном фильтре."
   ],
   [
    "breadcrumb",
    "Хлебные крошки",
    "<nav aria-label=\"Путь к странице\"><ol class=\"trail\"><li><a href=\"#demo\" data-jump=\"demo\">Клуб</a></li><li><a href=\"#calendar\" data-jump=\"calendar\">Расписание</a></li><li aria-current=\"page\">Запись</li></ol></nav>",
    "Текущая страница не ссылка. Разделители декоративные."
   ],
   [
    "tabs",
    "Вкладки / сегменты",
    "<fieldset class=\"inline\"><legend>Вид расписания</legend><label><input type=\"radio\" name=\"view\" value=\"День · 12 октября\" checked> День</label><label><input type=\"radio\" name=\"view\" value=\"Неделя · 12–18 октября\"> Неделя</label></fieldset><output data-view>День · 12 октября</output>",
    "Выбор одного режима; стрелки работают нативно."
   ],
   [
    "pagination",
    "Пагинация",
    "<nav class=\"inline\" aria-label=\"Страницы демо\"><button type=\"button\" data-page=\"prev\" disabled>Назад</button><button type=\"button\" data-page=\"1\" aria-current=\"page\">1</button><button type=\"button\" data-page=\"2\">2</button><button type=\"button\" data-page=\"next\">Далее</button></nav><output data-page-status>Страница 1 из 2</output><p class=\"hint\" data-page-range>Записи 1–3 из 6</p>",
    "Текущая страница явная; на границе фокус переходит на неё."
   ],
   [
    "stepper",
    "Шаги",
    "<p class=\"hint\">Шаг 2 из 4</p><ol class=\"steps\"><li>Время</li><li aria-current=\"step\">Проверка</li><li>Оплата</li><li>Готово</li></ol>",
    "Успех возможен только после подтверждения сервером."
   ],
   [
    "menu",
    "Меню действий",
    "<details><summary>Действия с записью</summary><div class=\"inline\"><button type=\"button\" data-result=\"Открыты детали записи на 16:00\">Открыть</button><button type=\"button\" data-show-sheet>Перенести</button><button type=\"button\" data-show-dialog data-dialog-kind=\"cancel\" class=\"danger\">Отменить</button></div><p role=\"status\" data-result-target></p></details>",
    "Это раскрытие, а не ARIA-меню: обычный Tab, без ложной роли."
   ]
  ]
 ],
 [
  "fields",
  "Поля и выбор",
  [
   [
    "text",
    "Поле и подсказка",
    "<label>Имя для записи <input autocomplete=\"given-name\" placeholder=\"Алекс\"></label>",
    "Подпись остаётся видимой после ввода."
   ],
   [
    "search",
    "Поиск",
    "<label>Найти корт или услугу <input type=\"search\" placeholder=\"Например, тренировка\" data-mini-search></label><p class=\"hint\" data-mini-results>Корт А · Корт Б · Тренировка</p>",
    "Пример локального поиска с понятным пустым состоянием."
   ],
   [
    "invalid",
    "Валидация",
    "<label>Электронная почта <input type=\"email\" data-demo-email required aria-invalid=\"true\" aria-describedby=\"bad-mail\" value=\"player\"></label><p class=\"ui-field-note\" data-kind=\"error\" id=\"bad-mail\">Добавьте @ и домен, например player@example.com</p>",
    "Ошибка показывает способ исправления и сохраняет введённое."
   ],
   [
    "password",
    "Пароль / код",
    "<div class=\"inline\"><label>Пароль для входа <input type=\"password\" autocomplete=\"current-password\" data-demo-password value=\"demo\"></label><button type=\"button\" class=\"quiet\" data-toggle-password>Показать пароль</button></div><label>Код из сообщения <input inputmode=\"numeric\" autocomplete=\"one-time-code\" maxlength=\"6\" placeholder=\"6 цифр\"></label>",
    "Код — текстовое поле: ведущий ноль сохраняется."
   ],
   [
    "textarea",
    "Комментарий",
    "<label>Заметка для администратора <textarea rows=\"2\" maxlength=\"160\" placeholder=\"Необязательно\" data-counter></textarea></label><small class=\"hint\" data-counter-output>0 из 160 символов</small>",
    "Необязательное поле. Счётчик не озвучивает каждый символ."
   ],
   [
    "number",
    "Число и единица",
    "<label>Игроков, включая вас <input type=\"number\" min=\"1\" max=\"6\" step=\"1\" value=\"2\" aria-describedby=\"players-hint\"></label><small id=\"players-hint\">От 1 до 6 игроков</small>",
    "Целое число, понятны единица и диапазон."
   ],
   [
    "select",
    "Select",
    "<label>Услуга <select><option>Аренда корта</option><option>Тренировка с тренером</option></select></label>",
    "Список в теме. Название и выбранный пункт остаются читаемыми на узком экране."
   ],
   [
    "combobox",
    "Combobox с поиском",
    "<label>Тренер <input list=\"people\" placeholder=\"Начните вводить имя\"></label><datalist id=\"people\"><option value=\"Без тренера\"><option value=\"Тренер А\"><option value=\"Тренер Б\"></datalist><small>Стрелки двигают выбор, Enter применяет, Escape закрывает.</small>",
    "Поиск, список и пустой результат видны в одной теме."
   ],
   [
    "multiselect",
    "Несколько значений",
    "<fieldset class=\"inline\" data-multi><legend>Услуги</legend><label><input type=\"checkbox\" checked> Аренда</label><label><input type=\"checkbox\"> Тренировка</label><label><input type=\"checkbox\"> Открытая игра</label></fieldset><output data-multi-out>Выбрано: 1</output>",
    "Показываем число выбранных, а не замещаем им подписи."
   ],
   [
    "check",
    "Чекбоксы",
    "<fieldset data-checks><legend>Группы на этой странице</legend><label><input type=\"checkbox\" data-mixed data-all> Выбрать все группы</label><div class=\"inline\"><label><input type=\"checkbox\" data-child checked> Утро</label><label><input type=\"checkbox\" data-child> Вечер</label></div></fieldset>",
    "Частичное состояние вычисляется из выбора, а не рисуется."
   ],
   [
    "radio",
    "Радиогруппа",
    "<fieldset class=\"inline\"><legend>Длительность игры</legend><label><input type=\"radio\" name=\"duration\" checked> 60 мин</label><label><input type=\"radio\" name=\"duration\"> 90 мин</label></fieldset>",
    "Один выбор, доступный с клавиатуры и касанием."
   ],
   [
    "switch",
    "Переключатель",
    "<label class=\"switch\"><input type=\"checkbox\" role=\"switch\" data-demo-switch checked> Напоминания о записи</label><output data-switch-out>Включены в демо</output>",
    "Метка постоянна; состояние вынесено отдельно."
   ],
   [
    "range",
    "Шкала",
    "<label>Горизонт расписания <input type=\"range\" min=\"1\" max=\"14\" value=\"7\" data-range aria-valuetext=\"7 дней\"></label><output data-range-out>7 дней</output>",
    "Значение видно и доступно скринридеру."
   ],
   [
    "upload",
    "Файл",
    "<label>CSV со списком записей <input type=\"file\" accept=\".csv\" data-demo-file></label><p class=\"hint\" data-file-out>Файл не будет отправлен</p>",
    "Эскиз показывает имя, но не читает содержимое и не отправляет файл."
   ],
   [
    "chips",
    "Фильтры и чипы",
    "<div class=\"inline\" data-chips><span class=\"badge\">Сегодня</span><button type=\"button\" data-remove-chip aria-label=\"Убрать фильтр Корт А\">Корт А <svg class=\"glyph\" aria-hidden=\"true\" viewBox=\"0 0 24 24\"><use href=\"#i-close\"></use></svg></button><button type=\"button\" class=\"quiet\" data-clear-chips>Сбросить все фильтры</button></div><p class=\"hint\" data-chips-out>Применено два фильтра</p>",
    "Сброс и удаление меняют выбор, фокус остаётся внутри фильтра."
   ]
  ]
 ],
 [
  "records",
  "Карточки и данные",
  [
   [
    "card",
    "Карточка услуги",
    "<article class=\"record\"><p class=\"kicker\">Услуга</p><strong>Аренда корта</strong><p>60 минут · стоимость после выбора времени</p><button class=\"quiet\" type=\"button\" data-jump=\"sample-availability\">Посмотреть свободное время</button></article>",
    "Следующий шаг выбирает слот, а не создаёт запись."
   ],
   [
    "profile",
    "Профиль / аватар",
    "<div class=\"inline\"><span class=\"avatar\" aria-hidden=\"true\">А</span><div><strong>Тренер А</strong><p class=\"hint\">Индивидуальные занятия</p></div><a href=\"#sample-resource-grid\" data-jump=\"sample-resource-grid\">Расписание</a></div>",
    "Специализация отдельно, личные контакты не нужны."
   ],
   [
    "tile",
    "Загрузка / KPI",
    "<p class=\"hint\">Сегодня · площадка клуба</p><div class=\"stats\"><div><span>Подтверждены</span><strong>4</strong></div><div><span>Удерживаются</span><strong>1</strong></div><div><span>Отменены</span><strong>0</strong></div></div>",
    "Показатели одного периода, без ведущих нулей и ложной загрузки."
   ],
   [
    "table",
    "Таблица",
    "<div class=\"table-wrap\" tabindex=\"0\" aria-label=\"Записи площадки\"><table><caption>12 октября · время площадки</caption><thead><tr><th scope=\"col\">Время</th><th scope=\"col\">Ресурс</th><th scope=\"col\">Бронь</th><th scope=\"col\">Платёж</th></tr></thead><tbody><tr><th scope=\"row\">16:00</th><td>Корт А</td><td data-column=\"Бронь\"><span class=\"badge\">Подтверждена</span></td><td data-column=\"Платёж\"><span class=\"badge success\">Оплачен</span></td></tr><tr><th scope=\"row\">18:00</th><td>Корт Б</td><td data-column=\"Бронь\"><span class=\"badge hold\">Удерживается</span></td><td data-column=\"Платёж\">Ожидается</td></tr></tbody></table></div>",
    "Бронь и платёж в разных колонках. Сортировку не изображаем без управления."
   ],
   [
    "selection",
    "Мультивыбор таблицы",
    "<fieldset data-select-rows><legend>Строки текущей страницы</legend><div class=\"inline\"><label><input type=\"checkbox\" checked> 16:00</label><label><input type=\"checkbox\"> 18:00</label><button type=\"button\" class=\"quiet\" data-clear-rows>Снять выбор</button></div></fieldset><output data-rows-out>Выбрано 1 из 2</output>",
    "Число относится к странице, не ко всем результатам."
   ],
   [
    "list",
    "Список / действия строки",
    "<ul class=\"rows\"><li><span><strong class='numeric'>16:00–17:00</strong> · Корт А</span><button class=\"quiet\" type=\"button\" aria-label=\"Открыть запись A\" data-result=\"Открыта запись: 16:00, корт А\">Открыть</button></li><li><span><strong class=\"numeric\">18:00–19:00</strong> · Корт Б</span><button class=\"quiet\" type=\"button\" aria-label=\"Открыть запись B\" data-result=\"Открыта запись: 18:00, корт Б\">Открыть</button></li></ul><p role=\"status\" data-result-target></p>",
    "Строка сама не кликабельна; действие и контекст явные."
   ],
   [
    "group",
    "Группа полей",
    "<fieldset class=\"record\"><legend>Параметры брони</legend><div class=\"inline\"><label>Ресурс <select><option>Корт А</option><option>Корт Б</option></select></label><label>Дата <input type=\"date\" value=\"2026-10-12\"></label></div></fieldset>",
    "Смена ресурса не стирает дату."
   ],
   [
    "chart",
    "График с подписью",
    "<label>Загрузка сегодня <meter min=\"0\" max=\"40\" value=\"26\">26 из 40 ч</meter></label><p class=\"hint\">Занято 26 из 40 доступных корт-часов</p>",
    "Подпись объясняет знаменатель, а не дублирует другой KPI."
   ],
   [
    "timeline",
    "Лента изменений",
    "<p class=\"hint\">12 октября · время площадки</p><ol class=\"journal\"><li><time>14:30</time><span>Удержание создано<small>Клиент</small></span></li><li><time>14:34</time><span>Платёж подтверждён<small>Провайдер</small></span></li></ol>",
    "Время, событие и источник отдельно. Оплата не равна записи в календаре."
   ]
  ]
 ],
 [
  "calendar",
  "Расписание",
  [
   [
    "date",
    "Дата / время",
    "<div class=\"inline\"><label>Дата площадки <input type=\"date\" value=\"2026-10-12\"></label><label>Начало для администратора <select><option>15:00</option><option selected>16:00</option><option>17:00</option><option>18:00</option></select></label></div><p class=\"hint\">Время площадки</p>",
    "Календарь и список времени оформлены в теме. Игрок выбирает из свободных слотов."
   ],
   [
    "date-range",
    "Диапазон дат",
    "<div class=\"inline\"><label>С даты <input type=\"date\" value=\"2026-10-12\" data-start></label><label>По дату включительно <input type=\"date\" value=\"2026-10-18\" data-end aria-describedby=\"range-date-note\"></label></div><p class=\"ui-field-note\" id=\"range-date-note\" role=\"status\" data-date-error>Обе даты относятся к зоне площадки</p>",
    "Неверный порядок не меняется молча; обе даты сохраняются."
   ],
   [
    "calendar-grid",
    "Сетка даты",
    "<p class=\"hint\">12–18 октября · время площадки</p><div class=\"calendar-strip\" aria-label=\"День недели\"><button type=\"button\" data-day=\"12\" aria-label=\"Пн 12 октября\" aria-pressed='false'>Пн 12</button><button type=\"button\" data-day=\"13\" aria-label=\"Вт 13 октября\" aria-pressed='false'>Вт 13</button><button type=\"button\" data-day=\"14\" aria-label=\"Ср 14 октября\" aria-pressed='true'>Ср 14</button><button type=\"button\" data-day=\"15\" aria-label=\"Чт 15 октября, закрыто\" disabled>Чт 15</button><button type=\"button\" data-day=\"16\" aria-label=\"Пт 16 октября\" aria-pressed='false'>Пт 16</button><button type=\"button\" data-day=\"17\" aria-label=\"Сб 17 октября\" aria-pressed='false'>Сб 17</button><button type=\"button\" data-day=\"18\" aria-label=\"Вс 18 октября\" aria-pressed='false'>Вс 18</button></div><output data-day-out>Выбрано 14 октября</output>",
    "Четверг закрыт. Выбранная дата меняется, это не бронь."
   ],
   [
    "resource-grid",
    "Сетка ресурсов",
    "<div class=\"table-wrap\" tabindex=\"0\" aria-label=\"Сетка кортов\"><table><caption>Время площадки</caption><thead><tr><th scope=\"col\">Время</th><th scope=\"col\">Корт А</th><th scope=\"col\">Корт Б</th></tr></thead><tbody><tr><th scope=\"row\">16:00</th><td><button type=\"button\" data-result=\"16:00, корт А: выбран в демо\" aria-label=\"Выбрать 16:00, корт А\">Выбрать</button></td><td><span class=\"badge hold\">Занят</span></td></tr></tbody></table></div><p role=\"status\" data-result-target></p>",
    "Занятость без чужих деталей, не нужен drag."
   ],
   [
    "availability",
    "Доступный и занятый слот",
    "<div class=\"inline\"><button type=\"button\" class=\"primary\" data-result=\"Выбрано 16:00. Бронь не создана\" aria-pressed=\"false\" data-slot>16:00 · Свободно</button><button type=\"button\" disabled>17:00 · Занято</button></div><p role=\"status\" data-result-target>Выбери удобное время</p>",
    "Выбор показывает намерение; не выдаём его за удержание или оплату."
   ],
   [
    "countdown",
    "Отсчёт удержания",
    "<div class=\"inline\"><strong class=\"numeric\">02:14</strong><span>до окончания удержания</span><button class=\"quiet\" type=\"button\" data-result=\"Удержание истекло. Выбери время снова\">Показать истечение</button></div><p role=\"status\" data-result-target>Демонстрация, отсчёт не запущен</p>",
    "Озвучивается только смена статуса, не каждая секунда."
   ]
  ]
 ],
 [
  "feedback",
  "Состояния и слои",
  [
   [
    "status",
    "Статусы",
    "<div class=\"inline\"><span class=\"badge hold\"><svg class=\"glyph\" aria-hidden=\"true\" viewBox=\"0 0 24 24\"><use href=\"#i-clock\"></use></svg>Бронь удерживается</span><span class=\"badge success\"><svg class=\"glyph\" aria-hidden=\"true\" viewBox=\"0 0 24 24\"><use href=\"#i-check\"></use></svg>Платёж подтверждён</span><span class=\"badge\">Чек готовится</span><span class=\"badge issue\"><svg class=\"glyph\" aria-hidden=\"true\" viewBox=\"0 0 24 24\"><use href=\"#i-alert\"></use></svg>Уведомление не доставлено</span></div>",
    "Состояния разных объектов не объединяем в одну «ошибку»."
   ],
   [
    "banner",
    "Баннер и offline",
    "<div data-notice-demo></div><div class=\"inline\"><button type=\"button\" class=\"quiet\" data-notice=\"offline\">Нет сети</button><button type=\"button\" class=\"quiet\" data-notice=\"error\">Ошибка запроса</button><button type=\"button\" class=\"quiet\" data-notice=\"success\">Восстановлено</button></div>",
    "Офлайн не равен пустому расписанию."
   ],
   [
    "toast",
    "Ненавязчивое уведомление",
    "<div class=\"inline\"><button type=\"button\" data-demo-toast=\"success\">Успех</button><button type=\"button\" data-demo-toast=\"info\">Информация</button><button type=\"button\" data-demo-toast=\"warning\">Предупреждение</button><button type=\"button\" data-demo-toast=\"error\">Ошибка</button></div><p class=\"hint\">Сверху на телефоне, справа внизу на ПК. Важные сообщения остаются до закрытия.</p>",
    "Некритичное сообщение не прерывает текущую работу."
   ],
   [
    "empty",
    "Пусто / нет результатов",
    "<div class=\"record\"><strong>На эту дату нет свободного времени</strong><p>Выбери другой день. Текущие фильтры сохранятся.</p><button class=\"quiet\" type=\"button\" data-jump=\"sample-calendar-grid\">Изменить дату</button></div>",
    "Пустое состояние даёт следующий шаг."
   ],
   [
    "skeleton",
    "Загрузка и прогресс",
    "<div class=\"skeleton\" aria-hidden=\"true\"></div><label>Подготовка выгрузки <progress max=\"100\" value=\"45\">45%</progress></label><small>Готово 45% · демонстрация</small>",
    "Данные не скачут при загрузке, прогресс не бесконечный."
   ],
   [
    "dialog",
    "Диалог",
    "<div class=\"inline\"><button type=\"button\" data-show-dialog>Открыть диалог</button><button type=\"button\" data-show-dialog data-dialog-kind=\"cancel\" class=\"danger\">Проверить отмену</button></div>",
    "Escape и отмена закрывают слой, фокус возвращается."
   ],
   [
    "sheet",
    "Нижняя панель",
    "<button type=\"button\" data-show-sheet>Открыть панель</button>",
    "Панель остаётся в пределах видимой области."
   ],
   [
    "tooltip",
    "Подсказка / раскрытие",
    "<details><summary>Как долго держится время?</summary><p>Проверь срок перед подтверждением. Если он истечёт, выбери время снова.</p></details>",
    "Существенное не спрятано за hover."
   ],
   [
    "permissions",
    "Нет доступа",
    "<div class=\"message\"><strong>Отчёт недоступен</strong><p>Для просмотра нужна роль финансового сотрудника.</p><a href=\"#sample-resource-grid\" data-jump=\"sample-resource-grid\">Вернуться к расписанию</a></div>",
    "Нет доступа не означает отсутствия данных."
   ],
   [
    "typography",
    "Текст, код и числа",
    "<div class=\"reading type-sheet\"><p class=\"kicker\">Роль текста · размер 13</p><strong class=\"type-display\">Бронирование корта</strong><p>Проверь время и стоимость до оплаты.</p><small class=\"hint\">Время площадки · <strong class='numeric'>16:00–17:00</strong></small><p class=\"numeric\">1 234,50 ₽</p></div>",
    "Один формат денег, время выровнено табличными цифрами."
   ],
   [
    "icons",
    "Словарь иконок",
    "<div class=\"inline\"><span class=\"badge\"><svg class=\"glyph\" aria-hidden=\"true\" viewBox=\"0 0 24 24\"><use href=\"#i-plus\"></use></svg>Добавить</span><span class=\"badge\"><svg class=\"glyph\" aria-hidden=\"true\" viewBox=\"0 0 24 24\"><use href=\"#i-check\"></use></svg>Готово</span><span class=\"badge\"><svg class=\"glyph\" aria-hidden=\"true\" viewBox=\"0 0 24 24\"><use href=\"#i-close\"></use></svg>Закрыть</span><span class=\"badge\"><svg class=\"glyph\" aria-hidden=\"true\" viewBox=\"0 0 24 24\"><use href=\"#i-clock\"></use></svg>Истекает</span><span class=\"badge\"><svg class=\"glyph\" aria-hidden=\"true\" viewBox=\"0 0 24 24\"><use href=\"#i-alert\"></use></svg>Проверить</span></div>",
    "Одинаковая сетка и штрих; значение дублируется текстом."
   ],
   [
    "mascot",
    "Маскот и движение",
    "<div class=\"inline\"><span class=\"mascot\" aria-hidden=\"true\"><svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.5\"><circle cx=\"12\" cy=\"12\" r=\"8\"/><path d=\"M7 8a7 7 0 0 1 9 8\"/><circle cx=\"10\" cy=\"13\" r=\".65\"/><circle cx=\"14\" cy=\"13\" r=\".65\"/></svg></span><button type=\"button\" class=\"quiet\" data-mascot>Показать движение</button></div>",
    "Лёгкая подсказка, не финальный арт и не фоновый цикл."
   ]
  ]
 ]
];

const root=document.documentElement;
const get=(id)=>document.getElementById(id);
const catalog=get("catalog"), query=get("component-filter"), dialog=get("demo-dialog");
const themes={court:"Club Court",night:"Urban Night",soft:"Soft Arena"};
const messages={
  loading:"Проверяем доступное время.",
  empty:"На выбранную дату нет свободных слотов.",
  error:"Не удалось обновить расписание. Выбор сохранён.",
  offline:"Подключись к сети, чтобы проверить свободное время.",
  readonly:"Доступен только просмотр расписания.",
  disabled:"Сначала выбери дату.",
  success:"Расписание обновлено в демо.",
};
const ranges=["Записи 1–3 из 6","Записи 4–6 из 6"];
const feedback=window.MiGOFeedback;
const notices={
  offline:{kind:"warning",title:"Нет сети",detail:"Выбранное время осталось на экране. Подключись к сети, чтобы проверить доступность."},
  error:{kind:"error",title:"Не удалось загрузить расписание",detail:"Выбор не пропал. Повтори запрос после восстановления сети."},
  success:{kind:"success",title:"Связь восстановлена",detail:"Можно снова проверять свободное время."},
};
const toasts={
  success:{kind:"success",title:"Расписание обновлено",detail:"Изменения видны в демо."},
  info:{kind:"info",title:"Фильтры сохранены",detail:"Выбор останется при возврате на экран."},
  warning:{kind:"warning",title:"Удержание истекло",detail:"Выбери другое время. Оплата не начата.",persistent:true},
  error:{kind:"error",title:"Не удалось сохранить бронь",detail:"Данные не отправлены. Проверь сообщение рядом с формой.",persistent:true},
};
const forms={
  move:{title:"Перенести занятие?",detail:"Корт А · сегодня в 16:00. Реальная бронь не изменится.",action:"Перенести в демо",toast:"Перенос проверен в демо"},
  cancel:{title:"Отменить бронь?",detail:"Корт А · сегодня в 16:00. Настоящая бронь и платёж не изменятся.",action:"Отменить бронь",back:"Оставить бронь",toast:"Отмена проверена в демо"},
  sheet:{title:"Детали записи",detail:"Корт А · сегодня в 16:00. Бронь подтверждена, оплата ожидается.",action:"Понятно",toast:null},
};
let activeForm=forms.move;
function showNotice(key){
  const box=catalog.querySelector("[data-notice-demo]"), notice=notices[key];
  if(feedback?.notice)box.replaceChildren(feedback.notice(notice));
  else box.textContent=notice.title+": "+notice.detail;
}
let trigger=null;
let pageNumber=1;
const sections=catalogue.map(([id,title,items],i)=>'<section class="group" id="'+id+'"><header class="group-title"><span>'+String(i+1).padStart(2,"0")+'</span><h2>'+title+'</h2></header>'
  +items.map(([key,label,html,note])=>'<article class="specimen" id="sample-'+key+'"><div><h3>'+label+'</h3><p class="rule">'+note+'</p></div><div class="example">'+html+'</div></article>').join("")+'</section>').join("");
catalog.innerHTML=sections+'<p class="message" id="lab-empty" hidden>Компоненты не найдены. Попробуй другое слово.</p>';
const samples=[...catalog.querySelectorAll(".specimen")], groups=[...catalog.querySelectorAll(".group")];
samples.forEach((sample,index)=>{
  const title=sample.querySelector("h3");
  title.id=sample.id+"-title";
  sample.setAttribute("aria-labelledby",title.id);
  const number=document.createElement("span");
  number.className="specimen-index"; number.textContent=String(index+1).padStart(2,"0");
  number.setAttribute("aria-hidden","true");
  title.before(number);
});
document.querySelectorAll("select").forEach(node=>node.setAttribute("data-migo-select",""));
catalog.querySelectorAll('input[type="date"]').forEach(node=>node.setAttribute("data-migo-date",""));
catalog.querySelector("input[list]").setAttribute("data-migo-combo","");
showNotice("offline");
function filter() {
  const q=query.value.toLocaleLowerCase("ru").trim();
  let total=0;
  samples.forEach(sample=>{
    sample.hidden=!sample.textContent.toLocaleLowerCase("ru").includes(q) && !sample.id.includes(q);
    if(!sample.hidden) total++;
  });
  groups.forEach(group=>{group.hidden=!group.querySelector(".specimen:not([hidden])");});
  get("lab-empty").hidden=total!==0;
  get("count").textContent=total+" из "+samples.length+" компонентов";
}
function controls(){
  root.dataset.theme=get("theme").value;
  root.dataset.mode=get("mode").value;
  const value=get("state").value, area=get("state-preview");
  area.hidden=value==="default";
  area.dataset.state=value;
  get("state-copy").textContent=messages[value]||"";
  get("theme-heading").textContent=themes[root.dataset.theme];
}
function jump(id){
  const target=get(id);
  if(!target)return;
  if(target.closest("[hidden]")){query.value="";filter();}
  if(!target.hasAttribute("tabindex"))target.tabIndex=-1;
  target.focus({preventScroll:true});
  target.scrollIntoView({block:"start"});
}
function syncChecks(){
  catalog.querySelectorAll("[data-checks]").forEach(group=>{
    const all=group.querySelector("[data-all]"), kids=[...group.querySelectorAll("[data-child]")];
    const n=kids.filter(item=>item.checked).length;
    all.checked=n===kids.length;
    all.indeterminate=n>0 && n<kids.length;
  });
}
function syncSelection(example){
  const set=example.querySelector("[data-select-rows]");
  if(!set)return;
  const boxes=set.querySelectorAll('input[type="checkbox"]');
  example.querySelector("[data-rows-out]").textContent="Выбрано "+set.querySelectorAll("input:checked").length+" из "+boxes.length;
}
function dateCheck(example){
  const start=example.querySelector("[data-start]").value,end=example.querySelector("[data-end]").value;
  const invalid=Boolean(start&&end&&end<start);
  const input=example.querySelector("[data-end]"), messageNode=example.querySelector("[data-date-error]");
  const message=invalid?"Конец раньше начала. Выбери дату не раньше начала.":"Обе даты относятся к зоне площадки.";
  if(feedback?.field)feedback.field(input,{messageNode,message,kind:invalid?"error":"info"});
  else{ input.setAttribute("aria-invalid",String(invalid)); messageNode.textContent=message; }
  window.MiGOPickers?.refresh?.(input);
}
["theme","mode","state"].forEach(id=>get(id).addEventListener("change",controls));
query.addEventListener("input",filter);
catalog.addEventListener("input",event=>{
  const t=event.target, ex=t.closest(".example");
  if(!ex)return;
  if(t.matches("[data-demo-email]")){
    const messageNode=get("bad-mail");
    const message=t.validity.valid?"Адрес имеет допустимый формат.":"Добавь @ и домен, например player@example.com.";
    if(feedback?.field)feedback.field(t,{messageNode,message,kind:t.validity.valid?"success":"error"});
    else{t.setAttribute("aria-invalid",String(!t.validity.valid));messageNode.textContent=message;}
  }
  if(t.matches("[data-mini-search]")){
    const items=["Корт А","Корт Б","Тренировка"].filter(s=>s.toLocaleLowerCase("ru").includes(t.value.toLocaleLowerCase("ru").trim()));
    ex.querySelector("[data-mini-results]").textContent=items.join(" · ")||"Ничего не найдено. Попробуй другое слово.";
  }
  if(t.matches("[data-counter]"))ex.querySelector("[data-counter-output]").textContent=t.value.length+" из 160 символов";
  if(t.matches("[data-range]")){
    const n=Number(t.value), suffix=n===1?"день":n>=2&&n<=4?"дня":"дней";
    t.setAttribute("aria-valuetext",n+" "+suffix);
    ex.querySelector("[data-range-out]").textContent=n+" "+suffix;
  }
});
catalog.addEventListener("change",event=>{
  const t=event.target, ex=t.closest(".example");
  if(!ex)return;
  if(t.name==="view")ex.querySelector("[data-view]").textContent=t.value;
  if(t.closest("[data-multi]"))ex.querySelector("[data-multi-out]").textContent="Выбрано: "+ex.querySelectorAll("[data-multi] input:checked").length;
  if(t.matches("[data-all]"))ex.querySelectorAll("[data-child]").forEach(box=>{box.checked=t.checked;});
  if(t.closest("[data-checks]"))syncChecks();
  if(t.matches("[data-demo-switch]"))ex.querySelector("[data-switch-out]").textContent=t.checked?"Включены в демо":"Выключены в демо";
  if(t.matches("[data-demo-file]")){const name=t.files?.[0]?.name;ex.querySelector("[data-file-out]").textContent=name?name+" · файл не отправлен":"Файл не будет отправлен";}
  if(t.closest("[data-select-rows]"))syncSelection(ex);
  if(t.matches("[data-start],[data-end]"))dateCheck(ex);
});
document.querySelectorAll(".section-nav a").forEach(link=>link.addEventListener("click",e=>{e.preventDefault();jump(link.hash.slice(1));}));
dialog.addEventListener("close",()=>{
  if(trigger?.isConnected&&!trigger.closest("[hidden]"))trigger.focus();
  if(dialog.returnValue==="confirm" && activeForm.toast)
    feedback?.toast?.({kind:"success",title:activeForm.toast,detail:"Рабочие данные не менялись."});
});
catalog.addEventListener("click",event=>{
  const jumpNode=event.target.closest("[data-jump]");
  if(jumpNode){event.preventDefault();jump(jumpNode.dataset.jump);return;}
  const t=event.target.closest("button"), ex=t?.closest(".example");
  if(!t||!ex)return;
  if(t.matches("[data-show-dialog],[data-show-sheet]")){
    trigger=t;
    dialog.dataset.surface=t.hasAttribute("data-show-sheet")?"sheet":"dialog";
    const key=t.hasAttribute("data-show-sheet")?"sheet":t.dataset.dialogKind==="cancel"?"cancel":"move";
    activeForm=forms[key]; dialog.dataset.kind=key; dialog.returnValue="";
    get("demo-title").textContent=activeForm.title;
    get("demo-detail").textContent=activeForm.detail;
    const confirm=get("demo-confirm");
    confirm.textContent=activeForm.action;
    get("demo-back").textContent=activeForm.back || "Назад";
    if(key==="cancel")dialog.setAttribute("role","alertdialog");
    else dialog.removeAttribute("role");
    confirm.classList.toggle("primary",key!=="cancel");
    confirm.classList.toggle("danger",key==="cancel");
    dialog.showModal();
  }
  if(t.dataset.page){
    const nav=t.closest("nav");
    pageNumber=Math.max(1,Math.min(2,t.dataset.page==="prev"?pageNumber-1:t.dataset.page==="next"?pageNumber+1:Number(t.dataset.page)));
    nav.querySelector("[data-page=prev]").disabled=pageNumber===1;
    nav.querySelector("[data-page=next]").disabled=pageNumber===2;
    nav.querySelectorAll("[aria-current]").forEach(el=>el.removeAttribute("aria-current"));
    const current=nav.querySelector('[data-page="'+pageNumber+'"]');
    current.setAttribute("aria-current","page");
    if(t.disabled)current.focus();
    ex.querySelector("[data-page-status]").textContent="Страница "+pageNumber+" из 2";
    ex.querySelector("[data-page-range]").textContent=ranges[pageNumber-1];
  }
  if(t.dataset.result){const output=ex.querySelector("[data-result-target]");if(output)output.textContent=t.dataset.result;}
  if(t.matches("[data-slot]"))t.setAttribute("aria-pressed","true");
  if(t.matches("[data-toggle-password]")){
    const input=ex.querySelector("[data-demo-password]");
    input.type=input.type==="password"?"text":"password";
    t.textContent=input.type==="password"?"Показать пароль":"Скрыть пароль";
  }
  if(t.matches("[data-remove-chip],[data-clear-chips]")){
    if(t.hasAttribute("data-remove-chip")){
      t.hidden=true;
      ex.querySelector("[data-chips-out]").textContent="Остался фильтр «Сегодня»";
      ex.querySelector("[data-clear-chips]").focus();
    }else{
      ex.querySelectorAll("[data-chips]>:not(button[data-clear-chips])").forEach(node=>{node.hidden=true;});
      ex.querySelector("[data-chips-out]").textContent="Фильтров нет";
    }
  }
  if(t.matches("[data-clear-rows]")){
    ex.querySelectorAll("[data-select-rows] input").forEach(box=>{box.checked=false;});
    syncSelection(ex);
  }
  if(t.dataset.day){
    ex.querySelectorAll("[data-day]:not([disabled])").forEach(button=>button.setAttribute("aria-pressed",String(button===t)));
    ex.querySelector("[data-day-out]").textContent="Выбрано "+t.dataset.day+" октября";
  }
  if(t.dataset.demoToast)feedback?.toast?.(toasts[t.dataset.demoToast]);
  if(t.dataset.notice)showNotice(t.dataset.notice);
  if(t.matches("[data-mascot]")&&!matchMedia("(prefers-reduced-motion: reduce)").matches){
    const mascot=ex.querySelector(".mascot");
    mascot.classList.remove("moving");
    requestAnimationFrame(()=>requestAnimationFrame(()=>mascot.classList.add("moving")));
  }
});
syncChecks();
filter();
controls();
dateCheck(get("sample-date-range"));
window.MiGOPickers?.enhance?.(document);
if(/^#sample-[a-z-]+$/.test(location.hash))requestAnimationFrame(()=>jump(location.hash.slice(1)));
