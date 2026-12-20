# Проверка пакета

Команды выполняются из корня репозитория. У каждой проверки есть контрольный прогон,
который обязан покраснеть: без него зелёный результат ничего не доказывает.

| Проверка | Команда | Критерий | Контроль, который краснеет |
|---|---|---|---|
| PlantUML | `plantuml -checkonly $(find . -name '*.puml')` | нет ошибок разбора | — |
| PNG и SVG | `plantuml -charset UTF-8 -tpng` и `-tsvg` для каждого `.puml` | исходник, который PlantUML вкладывает в PNG и SVG, совпадает с текущим `.puml` (время файла после клона ничего не доказывает) | проверка `renders` ниже: правка `.puml` без перерисовки краснеет |
| Структура и инварианты | `python3 tools/verify.py` (нужен PyYAML) | обязательные файлы, ссылки и якоря, каталог ↔ AsyncAPI, шаблон ADR, Flink через Kafka, отдельные резервы ID и SG, C2 Task3 наследует C2 Task1, бизнес-метрики, ключевые правила (определение партнёра, границы Maps Integration, протокол срока), совместимость контракта v1, денежный контракт (`paymentEpoch` в ветке `paymentId` и запрет его в ветке выплаты, обязательный `executeBefore` в результате шлюза, команда возврата только от Support Service, `refundId` и номер разбора с `pattern` без двоеточия), агрегат аналитики только с `tenantIdHash`, ACL топиков против издателей и читателей AsyncAPI, сумма партиций Kafka и её сверка с декларациями топиков, трасса к пунктам кейса | `python3 tools/verify.py --self-test`: каждая из 15 проверок краснеет на внесённом нарушении |
| AsyncAPI | `npx --yes @asyncapi/cli validate Task2/asyncapi.yaml` | файл валиден, governance issues нет | — |
| Совместимость схем | проверка `schema_compat` в `python3 tools/verify.py` против [отпечатка контракта v1](Task2/contracts/v1-fingerprint.json) | контракт не потерял сообщений и полей; обязательные поля, типы, перечисления, ограничения значения (`pattern`, `format`, границы, `const`) и условия `if`/`then`, `not` не изменились, включая ветки `oneOf` | в самопроверке краснеют смена типа `amountMinor`, ослабленный `pattern` у `refundId` и расширенное условие `not_executed`; новое необязательное поле остаётся зелёным |
| Трасса к тексту кейса | `GOFUTURE_CASE_SOURCE=<путь к тексту урока> python3 tools/verify.py` | SHA-256 текста совпадает с записанным в [case/README.md](case/README.md); каждая строка «стр. N» есть в тексте и не пуста, строка «задание N» начинает задание N, числа из пересказа и цели (от двух цифр) стоят в указанных строках; без переменной проверяются только формат хеша и заполненный столбец «Пункт кейса» | в самопроверке пустой пункт кейса у R-07 краснеет; с переменной — ещё и сдвиг номера строки у R-01 |
| PoC | `dotnet build PoC/GoFuture.Poc.csproj --nologo` и `dotnet run --project PoC/GoFuture.Poc.csproj --no-build` | 0 предупреждений и 0 ошибок; вывод `PoC OK: сценариев — 70; без своей защиты каждый краснеет` | цикл ниже: каждый сценарий в режиме `--sabotage` завершается с кодом 1 |
| Git | `git diff --check` | нет пробелов в конце строк и конфликтных маркеров | — |

Цикл контрольных прогонов PoC:

```bash
dotnet build PoC/GoFuture.Poc.csproj --nologo
for id in $(dotnet PoC/bin/Debug/net10.0/GoFuture.Poc.dll --list | cut -f1); do
  dotnet PoC/bin/Debug/net10.0/GoFuture.Poc.dll --sabotage "$id" > /dev/null 2>&1
  [ $? -eq 1 ] || echo "сценарий $id не краснеет"
done
```

## Архитектурные инварианты

- внешний банк вызывается только шлюзом платёжной системы, карты — только Maps Integration, push — только Notification Integration;
- `ProviderOperationNotExecuted` появляется только после подтверждённого провайдером `NOT_FOUND`;
- порядок событий защищён парой (`cellEpoch`, `aggregateVersion`), повтор — `eventId` и `idempotencyKey`;
- право записи ячейки — lease с текущей `cellEpoch`; запись писателя прошлой эпохи отклоняется на ingress, в Kafka и в БД, шлюз без lease не вызывает провайдера; данные прошлой эпохи, реплицированные до promotion, обрабатываются, а денежная команда по ним начинается со `status`;
- tenant context проверяется на edge, в сервисе, в пуле БД, кеше, поиске, файлах, фоновых задачах, Kafka и replay DLQ;
- read-model Maps сообщает `projectionVersion` и `asOf`, а устаревшие данные не участвуют в расчёте цены.

PoC и проверки выше не заменяют нагрузочный тест Kafka и game day: их сценарии и
критерии — в [топологии Kafka](Task2/kafka-topology.md#проверка-расчёта) и
[сценариях отказа](Task3/failover-scenarios.md#game-day).
