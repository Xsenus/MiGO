# MIGO-103-02 · Предел occupancy на exact read scope (C3B2C2C3)

База [#76](https://github.com/Xsenus/MiGO/pull/76) `965224308c80c6b6f41efe326aec73d98155dd6f`. Новый режим отдельного disposable PG18 кластера под **тем же** [C2C2 SQL/ACL](BOOKING_HOLD_SHARED_COACH_C3B2C2C2.md). Никаких новых схем, таблиц, грантов, entrypoint в продукте, LOGIN, release, успешных операций, платежей, доставки или выкладки. Актора, C1 и Confirm bridge нет. Новый сценарий только A1; соседний A2 подтверждён отдельно прежним C2C2.

До baseline используется та же bulk-заготовка #68: 258 синтетических confirmed D3 пар, 30 секунд на каждую с началом по последовательным минутам, без пересечения одного ресурса и без отключения GiST. Старый #68 по-прежнему засевает 257. Действующая SplitOpening редакция покрывает весь выбранный интервал и буферы, вне перерывов. Одна строка private demand на каждый новый native xid8 после canonical tenant gate и сортированных ресурсных locks. Чтение выполняют прежние раздельные NOLOGIN policy/occupancy scopes, внутри того же PID/xid8. Транзакция не PostgreSQL READ ONLY: private pin создаётся до чтения и всегда откатывается.

| Реальные пересечения (court, coach), независимо подсчитанные без LIMIT | Результат exact SQL и обычного AvailabilityGate | Фактические вызовы policy / occupancy в каждой ветви |
|---|---|---:|
| 256, 256 | Busy на court | 1 / 1 |
| 257, 257 | Unavailable на court | 1 / 1 |
| 256, 257 | Busy на court, переполненный coach не запрашивается | 1 / 1 |
| 0, 256 | Busy на достигнутом coach | 2 / 2 |
| 0, 257 | Unavailable на достигнутом coach | 2 / 2 |
| 0, 258 | Unavailable на достигнутом coach; отдельная exact SQL выборка под occupancy scope возвращает sentinel **257**, а не физические 258 | 2 / 2 до дополнительного контроля |

Oracle читает actual PG rows, не SQL count. Базовое решение court→coach и threshold не менялись; проверяем отдельно ранний выход до обоих coach calls. После каждого явного rollback independent точный снимок книги, квитанций и D5 прежний; никакой смены demand в текущем xid8, persisted pin или locks. Нет обещания живой доступности, полного допуска 103-05/105-05 или повторов под неопределённым COMMIT.

После Release: `python3 scripts/probe_shared_coach_availability.py --capacity --pg-bin /usr/lib/postgresql/18/bin`. Локальный PG18.7 single-user префлайт проверяет фактический SQL/каталог/границы; actual RLS, физические backend и .NET oracle подтверждает hosted Stand точной ревизии.
