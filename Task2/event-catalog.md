# Каталог событий

Единственный источник имён событий, топиков, ключей и полей для Task2–Task5.
Нормативный контракт этих сообщений — [AsyncAPI](asyncapi.yaml): каждое событие и
каждый топик из таблиц ниже описаны там сообщением, каналом и операциями, а проверка
пакета сверяет оба файла. Настройки и расчёт топиков — в [топологии Kafka](kafka-topology.md).

## Конверт сообщения

Каждое сообщение — JSON со схемой в Schema Registry. Поля конверта:

| Поле | Что значит |
| :- | :- |
| `eventId` | UUID сообщения, по нему потребитель отсекает повтор того же сообщения |
| `eventType` | имя события из таблицы ниже |
| `schemaVersion` | минорная версия схемы внутри major-версии топика |
| `aggregateType`, `aggregateId` | сущность, о которой событие: `trip` и `tripId`, `payment` и `paymentId` и т. д. |
| `aggregateVersion` | номер версии сущности у сервиса, который ею владеет; растёт на 1 при каждом изменении |
| `occurredAt` | время изменения у источника |
| `cellId`, `countryCode`, `cityId` | ячейка (`ru`, `id`, `sg`, `br`), страна (ISO 3166-1), город |
| `cellEpoch` | эпоха ячейки, в которой записано событие (эпоха данных): растёт при переключении на резерв и отличает реплицированную историю от новых событий. От записи бывшей площадки защищает не это поле, а эпоха писателя — токены и ACL ([Task3](../Task3/failover-scenarios.md#эпоха-писателя-и-эпоха-данных)) |
| `tenantId` | партнёр, в контуре которого создан заказ; ставит сервис-владелец из серверного контекста ([Task5](../Task5/ADR-005-tenant-isolation.md)) |
| `correlationId` | идентификатор цепочки: для поездки — `tripId` |
| `causationId` | `eventId` сообщения, которое вызвало это |
| `idempotencyKey` | только у команд с внешним эффектом: ключ операции у внешней системы |
| `dataClassification` | `internal`, `personal` (персональные данные), `payment` |

Трасса передаётся в заголовке Kafka `traceparent` (W3C Trace Context).

## Правило версии

Отсечка по `eventId` убирает только повтор того же сообщения. Старое событие с другим `eventId` — повтор из `__dlq`, переигрывание после восстановления, опоздавший результат запроса статуса — она не остановит. Поэтому:

1. Сервис-владелец увеличивает `aggregateVersion` в той же транзакции, где меняет сущность и пишет outbox.
2. Потребитель хранит у себя последнюю применённую пару (`cellEpoch`, `aggregateVersion`) каждой сущности и применяет событие, только если его пара больше: сначала сравнивается эпоха, затем версия, `UPDATE … SET …, epoch = :e, version = :v WHERE id = :id AND (epoch, version) < (:e, :v)`. Иначе событие пропускается, счётчик `events_skipped_stale_total` растёт. Событие новой эпохи с уже виденным номером версии применяется: после переключения региона зеркало могло доставить версию, до которой реплика БД резерва не дошла, и резерв выпустит свою с тем же номером ([сценарии отказа](../Task3/failover-scenarios.md#пары-резервов)).
3. Снимки (`*__snapshot`) и витрины несут ту же пару: ClickHouse хранит их в `ReplacingMergeTree(version)`, где `version` = `cellEpoch` × 2³² + `aggregateVersion`, и повтор окна Flink после восстановления не перезаписывает более свежую строку.
4. Для геопозиции версия — счётчик приложения водителя внутри смены (`shiftId`, `seq`): позиция, пришедшая позже, но снятая раньше, не перезаписывает более свежую.

Как это сочетается с повторами и порядком — в [надёжной доставке](delivery-and-failure-modes.md).

## Эволюция схем

| Изменение | Как выпускается | Проверка |
| :- | :- | :- |
| Новое необязательное поле, новое значение в поле с пометкой «расширяемое» | минорная версия: `schemaVersion` +1 в том же топике, отпечаток контракта обновляется при выпуске | Schema Registry с режимом `FULL_TRANSITIVE` принимает схему; старый потребитель игнорирует незнакомое поле |
| Поле больше не нужно | поле помечается `deprecated` в AsyncAPI и схеме, издатель продолжает его заполнять до следующей major-версии | контрактный тест потребителя не читает устаревшее поле |
| Переименование, смена типа, новое обязательное поле (в том числе в одном из вариантов `oneOf`), удаление поля, изменение перечисления, новый смысл значения | новая major-версия — новый топик `<домен>__v2__<тип>` | сборка сравнивает AsyncAPI с отпечатком активного контракта [`v1-fingerprint.json`](contracts/v1-fingerprint.json) и падает; Schema Registry отклоняет такую схему при регистрации |

Переход на major-версию:

1. Схема `v2` регистрируется, топик `v2` создаётся по декларации.
2. Издатель публикует событие в `v1` и `v2` из одной транзакции outbox с одним `eventId`.
3. Потребители переходят по одному: группа читает `v2` с позиции, где начинается двойная
   публикация, и отсекает уже обработанное по `eventId` и паре (`cellEpoch`, `aggregateVersion`).
4. Публикация в `v1` прекращается, когда ни одна группа не читала `v1` 30 дней
   (стартовый срок поддержки) и lag всех групп `v2` в норме.
5. Топик `v1` удаляется после истечения хранения.

Значение в поле «расширяемое» потребитель обязан принимать как неизвестное и не падать:
так объявлены `reason` у событий отказа и `operation` у команд шлюза.

Отпечаток `v1-fingerprint.json` снят перед первым выпуском контракта v1. По каждому
сообщению он хранит обязательные поля, типы и перечисления полей, обязательные поля
вариантов `oneOf`, ограничения значения (`pattern`, `format`, границы чисел и длины,
`const`) и условия схемы (`if`/`then`, `not`): снятое регулярное выражение или условие
меняет отпечаток так же, как удалённое обязательное поле. Команда и результат шлюза по
`paymentId` требуют `paymentEpoch`, по `payoutId` — нет, и ветка выплаты его запрещает.
Перед выпуском в контракт добавлены правила, которые после выпуска потребовали бы
топика v2: `executeBefore` обязателен в результате шлюза; `not_executed` приходит только
с `resolvedBy=status` или `operator`; итоги разбора `held`, `hold_failed`, `refunded` и
`refund_failed` в `PaymentReviewResolved.decision`; плата за отмену приходит только
вместе с `currency`; сумма долга — сумма несостоявшегося списания — обязательна при итоге `debt`; `refundId` и номер
разбора — без двоеточия; агрегат аналитики несёт `tenantIdHash`, а сырой `tenantId`
схема запрещает. После выпуска v1 такое изменение уже потребует топика v2. Признака «контракт выпущен» в
репозитории нет: до первого выпуска отпечаток снимается заново вместе с изменением, и
проверка `schema_compat` в это время сверяет только то, что AsyncAPI не разошёлся с
отпечатком. Защитой совместимости она становится с выпуском, когда отпечаток замораживается.

## Отказы до старта саги

Команда пользователя приходит по HTTPS в API сервиса-владельца ([ADR-002](ADR-002-events.md)).
Ошибки проверки возвращаются синхронно и событий не создают:

| Код | Кто возвращает | Когда |
| :- | :- | :- |
| `409 quote_expired` | Booking | срок `quoteToken` истёк до создания заказа; клиент запрашивает новую котировку |
| `422 quote_invalid` | Booking | подпись, ячейка или tenant котировки не совпадают с заказом |
| `422 cross_cell_destination` | Pricing | точка назначения в другой ячейке; в первой волне такие поездки не продаются ([ADR-012](../Task3/ADR-012-cross-cell-trips.md)) |
| `403 tenant_mismatch` | API Gateway | tenant из заголовка или тела расходится с проверенным claim |
| `409 cell_fenced` | ingress ячейки | площадка потеряла право записи, клиент берёт новый адрес из каталога ячеек ([Task3](../Task3/failover-scenarios.md)) |

## События

Тип — по реестру саги: «Домен» — шаг процесса, «Отказ» — шаг не удался, «Компенсация» — отмена эффекта, «Срок» — истёк срок ожидания.

| Событие | Топик | Ключ | Издатель | Подписчики | Тип |
| :- | :- | :- | :- | :- | :- |
| `BookingCreated` | `booking__v1__event` | `tripId` | Booking | Fraud, Payments, Driver, Flink, Partner Integration | Домен, старт саги: заказ в статусе `PENDING`, цена зафиксирована котировкой |
| `BookingConfirmed` | `booking__v1__event` | `tripId` | Booking | Notification, Flink, Partner Integration | Домен: водитель назначен, деньги заморожены, риск проверен |
| `BookingCancelled` | `booking__v1__event` | `tripId` | Booking | Payments, Payouts, Driver, Notification, Flink, Partner Integration | Компенсация: причина `passenger`, `driver_cancelled`, `driver_not_found`, `fraud`, `payment_declined`, `payment_timeout`, `confirmation_timeout`; при поздней отмене пассажиром — `cancellationFeeMinor` и `driverRef` ([сага](saga.md#плата-за-позднюю-отмену)) |
| `TripStarted` | `booking__v1__event` | `tripId` | Booking | Driver, Notification, Flink, Partner Integration | Домен, точка невозврата: отмена дальше не публикуется |
| `TripCompleted` | `booking__v1__event` | `tripId` | Booking | Payments, Payouts, Driver, Notification, Flink, Partner Integration | Домен: итоговая сумма поездки и `driverRef`; Payouts начисляет водителю по этому событию |
| `DebtPaymentRequested` | `payment-debt__v1__command` | `paymentId` | Booking по запросу пассажира | Payments | Команда: оплатить долг картой на выбор; `attempt` выдаёт Booking, Payments отправляет `debt_capture` с ключом `<paymentId>:debt:<attempt>`. Ссылка на карту идёт только в этот топик ([сага](saga.md#долг-пассажира)) |
| `FraudCheckPassed` | `fraud__v1__event` | `tripId` | Fraud | Booking, Flink | Домен |
| `FraudCheckFailed` | `fraud__v1__event` | `tripId` | Fraud | Booking, Flink | Отказ |
| `DriverAssigned` | `driver__v1__event` | `tripId` | Driver | Booking, Notification, Flink, Partner Integration | Домен |
| `DriverApproachChanged` | `driver__v1__event` | `tripId` | Driver | Booking, Notification, Flink, Partner Integration | Домен: назначенный водитель едет к пассажиру (`approaching`), не движется (`stalled`, 3 минуты без приближения к точке подачи — допущение) или приехал (`arrived`); при `stalled` плата за отмену не берётся |
| `DriverAssignmentCancelled` | `driver__v1__event` | `tripId` | Driver | Booking, Notification, Flink | Отказ: причина `driver_cancelled` или `driver_unreachable`; Driver ищет замену до `reassignDeadline` |
| `DriverNotFound` | `driver__v1__event` | `tripId` | Driver | Booking, Notification, Flink | Срок: поиск или замена водителя не уложились в срок |
| `DriverLocationUpdated` | `driver-location__v1__event` | `driverId` | Driver | Flink | Поток геопозиции, версия — `shiftId` и `seq` |
| `FareQuoted` | `pricing__v1__event` | `quoteId` | Pricing | Flink | Котировка выдана пассажиру, срок — `validUntil` |
| `SurgeChanged` | `pricing__v1__event` | `zoneId` | Pricing | Driver, Flink | Надбавка в зоне изменилась |
| `ZoneDemandSupplyUpdated` | `demand-supply__v1__event` | `zoneId` | Flink (команда Analytics) | Pricing, Driver | Спрос и свободные водители по зоне за окно |
| `ZoneSnapshot` | `geography__v1__snapshot` | `zoneId` | Geography | Booking, Pricing, Driver | Снимок зоны обслуживания, compaction |
| `TariffSnapshot` | `tariff__v1__snapshot` | `tariffId` | Pricing (общий слой) | Pricing, Booking | Снимок тарифа, копируется во все ячейки |
| `PaymentHeld` | `payment__v1__event` | `paymentId` | Payments | Booking, Flink, Partner Integration | Домен: деньги заморожены |
| `PaymentHoldFailed` | `payment__v1__event` | `paymentId` | Payments | Booking, Notification, Flink | Отказ: провайдер отказал или подтвердил, что операция не исполнена |
| `PaymentReleased` | `payment__v1__event` | `paymentId` | Payments | Notification, Flink, Partner Integration | Компенсация: заморозка снята |
| `PaymentCaptured` | `payment__v1__event` | `paymentId` | Payments | Booking, Notification, Flink, Partner Integration | Домен: деньги списаны; причина `cancellation_fee` — только плата за позднюю отмену, `debt_collected` — взыскан долг, Booking снова принимает заказы пассажира |
| `RefundRequested` | `payment-refund__v1__command` | `paymentId` | Support Service: оператор по заявке пассажира или правило автоматического возврата | Payments | Команда: вернуть деньги после списания; ключ — `refundId` заявки или решения, без двоеточия: он последняя часть ключа операции шлюза; `driverRef` — водитель, вину которого подтвердила поддержка ([сага](saga.md#возврат-денег)) |
| `PaymentRefunded` | `payment__v1__event` | `paymentId` | Payments | Support Service, Notification, Flink, Partner Integration, Payouts | Компенсация: деньги по команде возврата вернулись пассажиру; с `driverRef` из команды Payouts удерживает сумму из начисления водителя один раз по `refundId` платежа ([ADR-011](ADR-011-payouts-cancellation.md)) |
| `PaymentRefundFailed` | `payment__v1__event` | `paymentId` | Payments | Support Service, Notification, Flink | Отказ: возврат не выполнен, Support Service сообщает пассажиру и решает заявку дальше |
| `PaymentCaptureFailed` | `payment__v1__event` | `paymentId` | Payments | Booking, Notification, Fraud, Flink | Отказ: списание не прошло, открыт разбор; причина `debt_collection` — карта, выбранная для оплаты долга, отклонена, долг остаётся; `debt_attempt_in_progress` и `debt_attempt_stale` — запрос оплаты долга не исполнен, потому что попытка уже открыта или её номер уже был (меньший последнего или тот же с другой картой, а после возврата долга сверкой — и с той же); у причин долга есть номер попытки |
| `PaymentReviewRequired` | `payment__v1__event` | `paymentId` | Payments | Support Service, Notification, Flink | Разбор: причина `capture_declined`, `capture_not_executed`, `release_declined`, `release_not_executed`, `unknown_timeout`, `late_effect`, `not_executed_limit`, `trip_without_hold`, `reconciliation_mismatch`, `double_charge`; по `double_charge` с лишней суммой правило Support Service отправляет возврат |
| `PaymentReviewResolved` | `payment__v1__event` | `paymentId` | Payments | Booking, Fraud, Support Service, Notification, Flink | Итог разбора: `captured`, `released`, `debt`, `written_off`; `held` и `hold_failed` — поздний ответ по `hold`; у разбора возврата — `refunded`, `refund_failed`. Разбор `unknown_timeout` закрывает только определённый ответ провайдера из журнала шлюза; при `debt` сумма обязательна, и Booking не принимает новые заказы пассажира, пока тот не оплатит долг; `captured` по разбору оплаты долга или по сверке, нашедшей списание по платежу в долге, снимает этот долг; `refunded` и `refund_failed` по разбору `double_charge` публикует Payments по итогу возврата |
| `PayoutSent` | `payout__v1__event` | `payoutId` | Payouts | Notification, Flink, Partner Integration | Банк принял выплату водителю; «проведена» ставит выписка или `status` |
| `PayoutFailed` | `payout__v1__event` | `payoutId` | Payouts | Notification, Flink | Выплата не прошла |
| `ProviderOperationRequested` | `<система>__v1__command` | `paymentId` или `payoutId` | Payments, Payouts | шлюз платёжной системы | Команда: `hold`, `capture`, `release`, `refund`, `debt_capture`, `payout`, `status` |
| `ProviderOperationCompleted` | `<система>__v1__operation-result` | как у команды | шлюз платёжной системы | Payments или Payouts | Результат: операция исполнена |
| `ProviderOperationDeclined` | `<система>__v1__operation-result` | как у команды | шлюз платёжной системы | Payments или Payouts | Результат: провайдер отказал |
| `ProviderOperationNotExecuted` | `<система>__v1__operation-result` | как у команды | шлюз платёжной системы | Payments или Payouts | Результат: срок истёк, и провайдер подтвердил, что ключ операции ему не известен; `resolvedBy` — `status` или `operator` |
| `ProviderOperationUnknown` | `<система>__v1__operation-result` | как у команды | шлюз платёжной системы | Payments или Payouts | Результат: исход не известен, шлюз продолжает запрашивать статус. Если `status` недоступен дольше срока разбора, ответ провайдера вносит в журнал шлюза дежурный Payments со второй подписью: результат с `resolvedBy=operator` ([ADR-007](ADR-007-payment-gateways.md)) |
| `MapSearchRequested` | `maps__v1__command` | `requestId` | Pricing, Booking, Geography | Maps Integration | Команда: маршрут, геокодирование или обновление проекции; `purpose` задаёт квоту |
| `MapSearchCompleted` | `maps__v1__operation-result` | `requestId` | Maps Integration | Pricing, Booking, Geography, Maps Integration (проекция) | Нормализованный адрес или маршрут, провайдер и версия источника |
| `MapSearchFailed` | `maps__v1__operation-result` | `requestId` | Maps Integration | Pricing, Booking, Geography | Отказ: `provider_error`, `quota_exhausted`, `expired`; устаревший результат не применяется |
| `PushRequested` | `notification__v1__command` | `notificationId` | Notification | Notification Integration | Команда: отправить push через FCM, APNs или Huawei Push Kit до `executeBefore` |
| `PushDelivered` | `notification__v1__operation-result` | `notificationId` | Notification Integration | Notification | Результат: провайдер принял push |
| `PushFailed` | `notification__v1__operation-result` | `notificationId` | Notification Integration | Notification | Результат: отказ провайдера или истёк `executeBefore` |
| `CityAggregateUpdated` | `analytics-aggregate__v1__event` | `cityId` | Flink (команда Analytics) | обменник сводной аналитики ([Task4](../Task4/data-pipeline.md)) | Сводные показатели города за час, без персональных данных; партнёр — только `tenantIdHash` в конверте агрегата, сырой `tenantId` схема запрещает |
| `PartnerOnboardingRequested` | `partner__v1__event` | `tenantId` | Tenant Registry | IAM, Partner Integration | Заявка партнёра прошла проверку критериев, подключение начато |
| `PartnerReady` | `partner__v1__event` | `tenantId` | Tenant Registry | IAM, Partner Integration | Ресурсы созданы, проверка изоляции пройдена |
| `PartnerOnboardingFailed` | `partner__v1__event` | `tenantId` | Tenant Registry | IAM, Partner Integration | Подключение остановлено, созданные ресурсы откатываются |
| `TenantProvisionRequested` | `partner-provisioning__v1__command` | `tenantId` | Tenant Registry | Provisioner | Команда: создать ресурс шага (`database`, `kafka`, `cache`, `search`, `storage`, `keys`, `dedicated_cell`) |
| `TenantProvisionCompleted` | `partner-provisioning__v1__operation-result` | `tenantId` | Provisioner | Tenant Registry | Результат: ресурс шага создан |
| `TenantProvisionFailed` | `partner-provisioning__v1__operation-result` | `tenantId` | Provisioner | Tenant Registry | Результат: шаг не выполнен |
| `PartnerStreamEvent` | `partner-<tenantId>__v1__event` | `aggregateId` | Partner Integration | система партнёра | Копия события только этого партнёра без лишних ПДн |
| `QualityRejected` | `quality__v1__event` | исходный | Контроль качества (Flink) | дежурный data-инженер | Сообщение не прошло проверку качества ([Task4](../Task4/data-quality.md)) |
| `DeadLetter` | `<топик>__dlq` | исходный | потребитель после лимита повторов | инструмент replay по тикету дежурного сервиса-читателя | Исходное сообщение с причиной и группой; replay — в [надёжной доставке](delivery-and-failure-modes.md#dlq-и-replay) |

`<система>` — имя внешней платёжной системы, у каждой свой шлюз ([ADR-007](ADR-007-payment-gateways.md)): в ячейке RU это `yandex-pay` для пассажира и `payout-bank` для выплат водителям, в зарубежных ячейках — местные платёжные провайдеры и банк выплат.

Notification не вызывает push-провайдеров сам. Он читает факты, публикует
`PushRequested`, а FCM, APNs и Huawei Push Kit вызывает только Notification
Integration. Повтор с тем же `notificationId` не отправляет второй push, если
результат уже записан в журнал шлюза.

## Поля, общие для всех файлов

- Поездка везде — `tripId`; заказ и поездка — одна сущность Booking, статусы `PENDING`, `CONFIRMED`, `STARTED`, `COMPLETED`, `CANCELLED`.
- Каждая поездка принадлежит ровно одному `tenantId` и одной ячейке: той, где создан заказ.
- Платёж — `paymentId`, один на поездку; статусы — в [машине состояний Payments](payments.md).
- Команда к внешней системе — `idempotencyKey` и `executeBefore`; протокол срока — в [шлюзах](payment-gateways.md#протокол-executebefore).
- Команда карты — `requestId`, `purpose` и `executeBefore`; результат после срока не меняет
  состояние поездки. Подсказки UI читаются через `Maps Query API` из
  `AddressSearchProjection` и получают `projectionVersion`, `asOf` и `expiresAt` ([ADR-008](ADR-008-maps-integration.md)).
- Деньги — `amountMinor` (целое число в минимальных единицах валюты) и `currency` (ISO 4217).
- Котировка — `quoteId` и подписанный токен котировки `quoteToken` с ценой, ячейкой, tenant и сроком действия.
