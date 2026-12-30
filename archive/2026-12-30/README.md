# MiGO · Архив разработки от 30 декабря 2026 года

Рабочая версия перед очисткой локального стенда находится в [черновике #116](https://github.com/Xsenus/MiGO/pull/116), коммит [bb88f38](https://github.com/Xsenus/MiGO/commit/bb88f386018cb596d0c447b0dff690003819e2f6). На этой ревизии прошли [проверки стенда](https://github.com/Xsenus/MiGO/actions/runs/52662870869), G0 и Foundation. Основная ветка на момент сверки — `c308c49`. Слияния с основной веткой и выкладки не было.

## Что сохранено

Дерево приложения, тестов и рабочих процессов совпадает с `bb88f38`. Дополнительные материалы сосредоточены в этой папке. Архивный коммит сохраняет через дополнительные родительские коммиты 60 исторических ревизий в 13 цепочках. Это прежние варианты интеграции, в том числе проверки общей авторизации D2, расписаний, восстановления доступа и отчётов. Для изучения отдельного варианта откройте нужную ревизию по ссылке. Изменения из дополнительных родителей автоматически в приложение не включены.

В каталоге samples лежат текстовые копии отдельных исследовательских файлов, включая варианты проверок занятого корта, тарифов, состава сотрудников, запросов к отчётам и сравнений квитанций. У части из них есть зависимости от прежних тестовых сред. Перед использованием сопоставьте их с текущим API. Запускать код допускается только после проверки, на вымышленных данных изолированного стенда.

## Незакоммиченные ранее проверки

В таблице приведены патчи к конкретным исходным ревизиям. Каждая отличающаяся версия исходного файла сохранена. Одинаковые наборы файлов объединены. Патчи независимы, их не следует применять подряд. В отдельной рабочей копии нужной базы можно использовать `git apply --check` с путём к выбранному патчу. Для каждого патча при архивации проверено совпадение дерева после применения в отдельном индексе. Сами экспериментальные тесты в этом архиве заново не запускались.

| База | Патч | Файлы |
|---|---|---|
| [180877efa1](https://github.com/Xsenus/MiGO/commit/180877efa138925180252d9087291b165d31bcf7) | [180877efa1-41eaa54.patch](patches/180877efa1-41eaa54.patch) | ColdPriceFixture.cs |
| [375dfce304](https://github.com/Xsenus/MiGO/commit/375dfce304de02784f512b9d1e8c65505472d591) | [375dfce304-6c0b9c4.patch](patches/375dfce304-6c0b9c4.patch) | Program.cs, OpenPlayLoadProof.cs |
| [375dfce304](https://github.com/Xsenus/MiGO/commit/375dfce304de02784f512b9d1e8c65505472d591) | [375dfce304-772d82a.patch](patches/375dfce304-772d82a.patch) | ConcurrentReloadTests.cs, OfferMatrixTests.cs, VenueDayTests.cs |
| [375dfce304](https://github.com/Xsenus/MiGO/commit/375dfce304de02784f512b9d1e8c65505472d591) | [375dfce304-a0042f9.patch](patches/375dfce304-a0042f9.patch) | Program.cs, OpenPlayLoadProof.cs |
| [50cebc2b5e](https://github.com/Xsenus/MiGO/commit/50cebc2b5eada70bdefe947617a0f51f7e67b3cb) | [50cebc2b5e-80124bd.patch](patches/50cebc2b5e-80124bd.patch) | Program.cs, OpenPlayLoadProof.cs |
| [68f2fb9a06](https://github.com/Xsenus/MiGO/commit/68f2fb9a0674939f67166681e7113f0e6b0d5479) | [68f2fb9a06-6ecf221.patch](patches/68f2fb9a06-6ecf221.patch) | PricedServiceStartsTests.cs |
| [68f2fb9a06](https://github.com/Xsenus/MiGO/commit/68f2fb9a0674939f67166681e7113f0e6b0d5479) | [68f2fb9a06-978d0c3.patch](patches/68f2fb9a06-978d0c3.patch) | PricedServiceStartsTests.cs |
| [76e406aff8](https://github.com/Xsenus/MiGO/commit/76e406aff8f1856e5df257f0786351ebe3283143) | [76e406aff8-bae0491.patch](patches/76e406aff8-bae0491.patch) | OfferMatrixTests.cs |
| [8ad51067a0](https://github.com/Xsenus/MiGO/commit/8ad51067a05bfe121aaf1341bd954a32f550b5ad) | [8ad51067a0-32382c9.patch](patches/8ad51067a0-32382c9.patch) | Program.cs, OpenPlayLoadProof.cs |
| [b05b7c7468](https://github.com/Xsenus/MiGO/commit/b05b7c7468a8d7fccae2a68ccb32cb3ad791e4e8) | [b05b7c7468-a553fa1.patch](patches/b05b7c7468-a553fa1.patch) | ConcurrentReloadTests.cs, OfferMatrixTests.cs |
| [bf8fcb1cec](https://github.com/Xsenus/MiGO/commit/bf8fcb1cecf311b5b964a6a9d7e193970ce8aff0) | [bf8fcb1cec-e466230.patch](patches/bf8fcb1cec-e466230.patch) | ColdPriceFixture.cs |
| [ead5a55e9b](https://github.com/Xsenus/MiGO/commit/ead5a55e9bb341efa3daa81073bccb3e6268b89c) | [ead5a55e9b-3ba6531.patch](patches/ead5a55e9b-3ba6531.patch) | ConcurrentReloadTests.cs, OfferMatrixTests.cs |
| [eb36c99e19](https://github.com/Xsenus/MiGO/commit/eb36c99e199785b01aa4cdb8ff7310a8b090a1e7) | [eb36c99e19-903e026.patch](patches/eb36c99e19-903e026.patch) | PricedServiceStartsTests.cs |

## Исторические ревизии

- [083f3a16bb7e](https://github.com/Xsenus/MiGO/commit/083f3a16bb7e031572a9d4097d778e47a521aa4e) · Промежуточная интеграция учебного клуба
- [0c41b9a958a3](https://github.com/Xsenus/MiGO/commit/0c41b9a958a306af2e8f8b5ae6e9f486bfe73d46) · Промежуточная интеграция учебного клуба
- [19d800024960](https://github.com/Xsenus/MiGO/commit/19d80002496043aacd1d4def81f7d0ac3e501022) · Промежуточная интеграция учебного клуба
- [3dcd4604e377](https://github.com/Xsenus/MiGO/commit/3dcd4604e3777993ca5c1ec5fbdee41bb4a62a36) · Проверка старой ветки PR
- [692e2e797fa1](https://github.com/Xsenus/MiGO/commit/692e2e797fa1d4733ae4ebf1ae74c108c19015d2) · Проверка D2 и восстановления
- [6c17373a6e95](https://github.com/Xsenus/MiGO/commit/6c17373a6e9552b405cd5079f849060595b0048e) · Проверка старой ветки PR
- [8f67a7631a50](https://github.com/Xsenus/MiGO/commit/8f67a7631a50fef7b1a5ccaa196133579628ff5b) · Сверка отчётов и выгрузки CSV
- [aa89bcc95aad](https://github.com/Xsenus/MiGO/commit/aa89bcc95aad449cd84a413489b268da9e1f8f48) · Проверка старой ветки PR
- [b5ad8c655015](https://github.com/Xsenus/MiGO/commit/b5ad8c65501501f87721cc0d00a0d50a8330967d) · Промежуточная интеграция учебного клуба
- [c3730afb8e50](https://github.com/Xsenus/MiGO/commit/c3730afb8e505ea6e3221167f872166035ce35ab) · Проверка старой ветки PR
- [dbec8d13fa8c](https://github.com/Xsenus/MiGO/commit/dbec8d13fa8cd54a49442365f0a3f50050bf2184) · Проверка старой ветки PR
- [f8f323bb23d6](https://github.com/Xsenus/MiGO/commit/f8f323bb23d686dab11a92e01def1261cc10312b) · Промежуточная интеграция учебного клуба
- [ff9d4c2442d7](https://github.com/Xsenus/MiGO/commit/ff9d4c2442d770e91814396c8a5935e0fb2e19b5) · Промежуточная интеграция учебного клуба

Локальные базы, данные входа, журналы и зависимости не входят в эту подборку. Архивная ветка служит для восстановления и просмотра, её не следует вливать в main.
