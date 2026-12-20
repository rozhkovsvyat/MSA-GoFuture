# Машина состояний Payments

Payments — владелец денежного состояния поездки, а не оркестратор саги. Операция
провайдера `hold` замораживает деньги параллельно с проверкой риска и поиском водителя,
`capture` списывает их после поездки или списывает только плату за позднюю отмену. Внешний вызов делает только шлюз платёжной системы
([протокол срока](payment-gateways.md#протокол-executebefore)).

| Состояние | Событие | Следующее состояние | Публикует |
|---|---|---|---|
| — | `BookingCreated` | `AUTHORIZING` | команда `hold`, ключ `<paymentId>:hold`, `paymentEpoch` = `cellEpoch` события, `executeBefore` = `BookingCreated` + 60 с ([сроки шагов](saga.md#сроки-шагов)) |
| `AUTHORIZING` | `ProviderOperationCompleted(hold)` | `AUTHORIZED` | `PaymentHeld` |
| `AUTHORIZING` | `ProviderOperationCompleted(hold)`, отмена уже запомнена | `RELEASE_PENDING` | команда `release` |
| `AUTHORIZING` | `ProviderOperationDeclined` или `ProviderOperationNotExecuted` | `FAILED` | `PaymentHoldFailed` |
| `AUTHORIZING`, `CAPTURE_PENDING`, `RELEASE_PENDING` | `ProviderOperationUnknown` | `UNKNOWN`, исходная операция сохраняется | шлюз сам повторяет `status`; Payments ждёт определённый ответ |
| `UNKNOWN` | определённый ответ по исходной операции | состояние после исходной операции | событие исходной операции |
| `UNKNOWN` | нет определённого ответа: по `hold` и `release` — 1 час, по `capture` — 24 часа ([сроки шагов](saga.md#сроки-шагов)) | `REVIEW` | `PaymentReviewRequired(unknown_timeout)` |
| `REVIEW` по `unknown_timeout` | ещё один `ProviderOperationUnknown` по операции разбора | без изменения | ничего: разбор открыт ровно потому, что исход неизвестен; шлюз продолжает `status` |
| `REVIEW` по `hold` | поздний `ProviderOperationCompleted(hold)` | как после подтверждённого `hold`: `AUTHORIZED`; при запомненном завершении — `CAPTURE_PENDING`; при запомненной отмене — `RELEASE_PENDING` или `CAPTURE_PENDING` платы | `PaymentReviewResolved(held)` и события обычного пути |
| `REVIEW` по `hold` | поздний `ProviderOperationDeclined(hold)` или `ProviderOperationNotExecuted(hold)` | `FAILED`; при запомненном завершении — `REVIEW` с новой причиной | `PaymentHoldFailed` и `PaymentReviewResolved(hold_failed)`; при запомненном завершении — `PaymentReviewRequired(trip_without_hold)` |
| `REVIEW` по `capture` | поздний `ProviderOperationCompleted(capture)` | `CAPTURED` | `PaymentCaptured`, `PaymentReviewResolved(captured)` |
| `REVIEW` по `capture` | поздний `ProviderOperationDeclined(capture)` или `ProviderOperationNotExecuted(capture)` | `REVIEW` с новой причиной | `PaymentCaptureFailed` и `PaymentReviewRequired(capture_declined)` или `PaymentReviewRequired(capture_not_executed)`: денег не списано, дежурный решает `DEBT` или `WRITTEN_OFF` по порогу города |
| `REVIEW` по `release` | поздний `ProviderOperationCompleted(release)` или `ProviderOperationDeclined(release)` с причиной `no_active_hold` | `RELEASED` | `PaymentReleased`, `PaymentReviewResolved(released)` |
| `REVIEW` по `release` | поздний `ProviderOperationDeclined(release)` с другой причиной или `ProviderOperationNotExecuted(release)` | `REVIEW` с новой причиной | `PaymentReviewRequired(release_declined)` или `PaymentReviewRequired(release_not_executed)`: заморозка на месте |
| `AUTHORIZED` | `BookingCancelled` без платы | `RELEASE_PENDING` | команда `release` |
| `AUTHORIZED` | `BookingCancelled` с `cancellationFeeMinor` > 0 | `CAPTURE_PENDING` | команда `capture` на сумму платы, ключ `<paymentId>:capture`; остаток заморозки провайдер освобождает сам |
| `AUTHORIZING`, `UNKNOWN`, `REVIEW` по `hold` | `BookingCancelled` | без изменения, отмена и плата запоминаются | после подтверждённого `hold` — `release` или `capture` платы |
| `AUTHORIZED` | `TripCompleted` | `CAPTURE_PENDING` | команда `capture` на итоговую сумму, не больше замороженной |
| `AUTHORIZING`, `UNKNOWN` или `REVIEW` по `hold` | `TripCompleted` | без изменения, завершение запоминается, как отмена | `capture` после подтверждённого `hold`, в том числе позднего ответа после разбора; при отказе — `trip_without_hold` (PoC `review-late-hold`) |
| `AUTHORIZING`, `UNKNOWN` по `hold`, завершение запомнено | `ProviderOperationCompleted(hold)` | `CAPTURE_PENDING` | `PaymentHeld` и команда `capture` |
| `AUTHORIZING`, `UNKNOWN` по `hold`, завершение запомнено | `ProviderOperationDeclined` или `ProviderOperationNotExecuted` | `REVIEW` | `PaymentReviewRequired(trip_without_hold)` |
| `CAPTURE_PENDING` | `ProviderOperationCompleted(capture)` | `CAPTURED` | `PaymentCaptured`; после отмены — с причиной `cancellation_fee` |
| `CAPTURE_PENDING` | `ProviderOperationDeclined(capture)` | `REVIEW` | `PaymentCaptureFailed`, `PaymentReviewRequired(capture_declined)` |
| `CAPTURE_PENDING`, `RELEASE_PENDING` | `ProviderOperationNotExecuted`, первый или второй подряд | без изменения | повтор команды с тем же ключом и новым `executeBefore` |
| `CAPTURE_PENDING`, `RELEASE_PENDING` | третий `ProviderOperationNotExecuted` подряд | `REVIEW` | `PaymentReviewRequired(not_executed_limit)` |
| `RELEASE_PENDING` | `ProviderOperationCompleted(release)` | `RELEASED` | `PaymentReleased` |
| `RELEASE_PENDING` | `ProviderOperationDeclined(release)` с причиной `no_active_hold` | `RELEASED` | `PaymentReleased`: снимать уже нечего |
| `RELEASE_PENDING` | `ProviderOperationDeclined(release)` с другой причиной | `REVIEW` | `PaymentReviewRequired(release_declined)`: заморозка есть, а снять её провайдер отказал |
| `FAILED` | поздний `ProviderOperationCompleted(hold)` | `RELEASE_PENDING` | команда `release`, `PaymentReviewRequired(late_effect)` |
| `REVIEW`, кроме `unknown_timeout` | решение дежурного команды Payments; после отказа списания — по порогу суммы города | `CAPTURED`, `RELEASED`, `DEBT` или `WRITTEN_OFF` | `PaymentReviewResolved` с итогом; у `debt` сумма и валюта долга обязательны: сумма долга — сумма несостоявшегося списания, то есть итог поездки или плата за позднюю отмену (PoC `cancel-fee-debt`) |
| `REVIEW` по `unknown_timeout` | решение дежурного без ответа провайдера | без изменения | ничего: исход внешней операции знает только провайдер. Если `status` долго недоступен, дежурный узнаёт ответ у провайдера вне API и вносит его в журнал шлюза со второй подписью; шлюз публикует его результатом с `resolvedBy=operator`, и Payments применяет его по строкам `REVIEW` выше ([ADR-007](ADR-007-payment-gateways.md)) |
| `DEBT` без открытой попытки, `WRITTEN_OFF` или `CAPTURED` — итог ответа по списанию, внесённого дежурным | ежедневная сверка: у провайдера по этому ключу другой исход | `REVIEW` | `PaymentReviewRequired(reconciliation_mismatch)` с ключом и ссылкой провайдера; решение дежурного — по строке «`REVIEW`, кроме `unknown_timeout`»: списание у провайдера есть — `captured`, и Booking снимает долг; списания нет — `debt` на сумму несостоявшегося списания или `WRITTEN_OFF` по порогу города. После `debt` исход последней попытки больше не её итог: тот же номер уже не повтор, а `debt_attempt_stale` (PoC `debt-unknown-review`) |
| `DEBT`, попытки нет | `DebtPaymentRequested` от Booking: пассажир в приложении выбрал карту, в том числе новую; номер попытки больше последнего | `DEBT`, попытка открыта | команда `debt_capture` на сумму долга с этой картой, ключ `<paymentId>:debt:<attempt>`; ключ и карта хранятся в платеже; повтор той же попытки с новым `eventId` второго списания не создаёт |
| `DEBT` | `DebtPaymentRequested` с номером и картой последней попытки, новый `eventId`; после неё долг не возвращала сверка | без изменения | ничего нового: это повтор доставки той же попытки; исход открытой придёт сам, исход закрытой публикуется ещё раз |
| `DEBT` с открытой попыткой или `REVIEW` — по попытке долга или по сверке платежа в долге | `DebtPaymentRequested`, кроме повтора последней попытки | без изменения | `PaymentCaptureFailed(debt_attempt_in_progress)` с номером запрошенной попытки: второго списания нет, Booking закрывает свою открытую попытку |
| `DEBT` | `DebtPaymentRequested` с номером меньше последнего или равным ему, но с другой картой — номер, выданный заново после переключения региона; после возврата долга сверкой — любой номер не больше последнего, и с той же картой | без изменения | `PaymentCaptureFailed(debt_attempt_stale)` с последним номером, который видел Payments: второго списания нет, Booking закрывает свою открытую попытку и следующую нумерует после номера из события |
| `DEBT`, попытка открыта | `ProviderOperationCompleted(debt_capture)` | `CAPTURED` | `PaymentCaptured(debt_collected)` с номером попытки: Booking снимает этот долг |
| `DEBT`, попытка открыта | `ProviderOperationNotExecuted(debt_capture)`, первый или второй подряд | без изменения | повтор той же попытки: тот же ключ `<paymentId>:debt:<attempt>`, та же карта, новый `executeBefore` |
| `DEBT`, попытка открыта | `ProviderOperationDeclined(debt_capture)` или третий `ProviderOperationNotExecuted` подряд | `DEBT`, попытка закрыта | `PaymentCaptureFailed(debt_collection)` с номером попытки: приложение предлагает другую карту |
| `DEBT`, попытка открыта | `ProviderOperationUnknown(debt_capture)` | без изменения | шлюз повторяет `status` по точному ключу попытки |
| `DEBT`, попытка открыта | нет определённого ответа 1 час | `REVIEW` | `PaymentReviewRequired(unknown_timeout)` по попытке; попытка остаётся открытой, новая не начинается |
| `REVIEW` по попытке долга | поздний `ProviderOperationCompleted(debt_capture)` | `CAPTURED` | `PaymentCaptured(debt_collected)`, `PaymentReviewResolved(captured)`: Booking снимает этот долг |
| `REVIEW` по попытке долга | поздний `ProviderOperationDeclined(debt_capture)` или `ProviderOperationNotExecuted(debt_capture)` | `DEBT`, попытка закрыта | `PaymentCaptureFailed(debt_collection)`, `PaymentReviewResolved(debt)` с суммой: долг остаётся, пассажир может выбрать другую карту |
| любое | `ProviderOperation*(debt_capture)` не с ключом открытой попытки | без изменения | ключ прошлой попытки этого платежа — ответ устарел, его исход уже применён; другой номер попытки или ответ, пока платёж ждёт обычный `capture`, — DLQ с причиной `result_envelope_mismatch` до изменения ledger |

`WRITTEN_OFF` — терминальное состояние разбора: убыток платформы. `DEBT` — долг
пассажира: Booking до взыскания не принимает его новые заказы, а погасить долг может
только сам пассажир ([долг пассажира](#долг-пассажира)). Отказ списания закрывается
долгом, если сумма не ниже порога города, иначе — убытком. Порог — допущение: эквивалент
1 USD в валюте города; ради меньшей суммы блокировать заказы и тратить обращение в
поддержку дороже самой суммы. Цена поездки зафиксирована котировкой, поэтому `capture` не
больше замороженной суммы. Изменение маршрута в пути — новая котировка и отдельная
заморозка, это вне саги первой версии. Плата за позднюю отмену — частичный `capture` из
той же заморозки: сумму считает Booking по правилам города и передаёт в `BookingCancelled`
([ADR-011](ADR-011-payouts-cancellation.md)).

В обычной работе поездка не завершается раньше `hold`: `BookingConfirmed` публикуется
после `PaymentHeld`. Такой порядок возникает после переключения региона, когда реплики
Booking и Payments догнали источник на разный момент окна RPO
([сценарии отказа](../Task3/failover-scenarios.md)). Обратный случай — бывшая площадка
уже списала деньги, а реплика осталась в `AUTHORIZED` — закрывает шлюз: по платежу
прошлой эпохи он начинает со `status` ([протокол срока](payment-gateways.md#протокол-executebefore)).

Технический разбор `unknown_timeout` не поглощает поздний ответ провайдера. Шлюз продолжает
`status` и после открытия разбора, и определённый ответ по операции разбора применяется по
строкам `REVIEW` выше: платёж приходит к согласованному итогу с `PaymentReviewResolved` или
получает новый разбор со своей причиной, если деньги по-прежнему решает дежурный (PoC
`review-late-hold`, `review-late-capture`, `review-late-release`, `review-late-debt`, у
возвратов — `refund-late`). Догадкой такой разбор не закрывается: решение дежурного
принимается только по разбору с известным исходом операции. Ответ провайдера, полученный
вне API, дежурный вносит в журнал шлюза, и дальше он идёт тем же путём, что `status`;
записанный исход журнал не переписывает, поэтому позже другой ответ по тому же ключу уже
не придёт (PoC `review-operator-outcome`). Поэтому ввод идёт со второй подписью: второй
дежурный сверяет ключ, исход и ссылку провайдера. Ошибку, прошедшую обе подписи, ловит
ежедневная сверка с отчётом провайдера. Если введено «не исполнено», а деньги списаны,
сверка находит списание без строки учёта и открывает `reconciliation_mismatch`: платёж из
`DEBT` или `WRITTEN_OFF` уходит в разбор, новые попытки оплаты долга получают
`debt_attempt_in_progress`, дежурный закрывает разбор `captured`, и Booking снимает долг.
Если пассажир уже оплатил долг, сверка находит второе списание по платежу (`double_charge`),
и оно возвращается автоматически; если попытка оплаты в этот момент открыта, разбор
открывается после её исхода. Обратная ошибка — введено «исполнено», а списания у
провайдера нет — оставляет платёж в `CAPTURED` без денег. Её находит та же сверка, и
дежурный закрывает разбор `debt` на сумму несостоявшегося списания или `written_off` по
порогу города. Варианты ввода ответа в журнал — в [ADR-007](ADR-007-payment-gateways.md).

Предел в три `NotExecuted` подряд — допущение. При сроке команды 60 секунд это около
трёх минут: дольше шлюз отстаёт уже как при аварии, и судьбу денег надёжнее решит
дежурный, чем бесконечный повтор. У попытки оплаты долга те же пределы — три
`NotExecuted` подряд и час неизвестного исхода, тоже допущение.

## Долг пассажира

Пассажир гасит долг сам, как у Uber
([справка Uber](https://help.uber.com/h/bc89e5b1-20d0-4c79-a157-396cec3c673b)): при
следующем заказе приложение показывает долг и предлагает оплатить его картой на выбор,
в том числе новой. Повторов списания по расписанию нет
([ADR-011](ADR-011-payouts-cancellation.md)). Booking API принимает запрос с ключом
идемпотентности, выдаёт номер попытки и через outbox публикует команду
`DebtPaymentRequested` в `payment-debt__v1__command`: ссылка на карту идёт только к
Payments, а не всем читателям событий поездки. Payments отправляет шлюзу `debt_capture` с
ключом `<paymentId>:debt:<номер попытки>` и хранит ключ и карту в платеже: `status`,
повтор после `NotExecuted` и поздний ответ идут только по этому ключу. Ответ шлюза по долгу
Payments принимает только с точным ключом открытой попытки, ответ с другим номером попытки
уходит в DLQ (PoC `debt-attempt-key`); повтор после `NotExecuted` идёт тем же ключом и той
же картой (PoC `debt-retry-key`). Отказ карты — `PaymentCaptureFailed(debt_collection)`, и
пассажир может выбрать другую карту.

Заморозки к этому моменту уже нет, поэтому взыскание — отдельная операция шлюза
`debt_capture` со своим ключом на каждую попытку: повтор `capture` по прежнему ключу вернул
бы из журнала шлюза прежний отказ (PoC `debt-collect`). `debt_capture` — платёжная операция
по `paymentId`: она несёт `paymentEpoch`, и после переключения региона по попытке прошлой
эпохи шлюз начинает со `status`, как по остальным платежам.

Долг ведётся по платежу: у пассажира их может быть несколько, например второй разбор
закрыт как `debt`, пока первый ещё не взыскан. Booking ведёт долги по `paymentId` и снимает
запрет, только когда не осталось ни одного, а приложение показывает каждый долг и
оплачивает его отдельной попыткой. Долг гостя (поездка в чужой ячейке) запрещает заказы
только в ячейке поездки и в домашнюю ячейку не передаётся: данные поездки не покидают
страну, риск должника-туриста принят ([ADR-012](../Task3/ADR-012-cross-cell-trips.md)).

Номера попыток. Пока попытка по долгу открыта, Booking API на новый запрос отвечает
`409 debt_payment_in_progress`, а повтор с тем же ключом идемпотентности получает ту же
попытку. Попытку закрывает исход с её номером: `PaymentCaptured(debt_collected)`,
`PaymentCaptureFailed` или итог разбора по этому платежу. Если после переключения региона
Booking выдал номер, который Payments уже видел (меньший последнего или тот же, но с другой
картой; тот же номер с той же картой — просто повтор доставки), Payments второго списания не
делает и отвечает `PaymentCaptureFailed(debt_attempt_stale)` с последним виденным номером;
Booking закрывает свою открытую попытку и продолжает счёт после этого номера. Если же
реплика выдала тот же номер заново и пассажир выбрал ту же карту, Payments не отличит запрос
от повтора доставки: пассажир получит прежний исход без нового списания и оплатит ещё раз —
Booking по этому исходу уже поднял счётчик, и следующая попытка идёт со следующим номером.
Если сверка вернула долг после ошибочно внесённого «списано», исход последней попытки больше
не её итог: тот же номер, даже с той же картой, получает `debt_attempt_stale`, и Booking
нумерует дальше. Переходы — строки `DEBT` в таблице в начале. Модели — сценарии
`debt-blocks-order`, `debt-collect`, `debt-two-debts`, `debt-attempt-guards`,
`debt-unknown-review`, `review-late-debt`, `debt-attempt-key` и `debt-retry-key` в
[PoC](../PoC/README.md).

Сумма долга — сумма несостоявшегося списания: итог поездки, а после поздней отмены — плата
за отмену. Её публикует `PaymentReviewResolved(debt)`, на неё идёт `debt_capture`, и её
приложение показывает пассажиру (PoC `cancel-fee-debt`).

## Возвраты

Возврат после списания начинает только команда `RefundRequested` из топика
`payment-refund__v1__command`. Писать в него может только Support Service: оператор по
заявке пассажира (`initiator=support`) или правило автоматического возврата
(`initiator=refund_rules`) ([сага](saga.md#возврат-денег)). Автоматически возвращается
только двойное списание, и доказывает его сам Payments по своим данным: сверка с отчётом
провайдера нашла второе списание по тому же платежу и открыла
`PaymentReviewRequired(double_charge)` с лишней суммой. Правило Support Service по этому
событию отправляет возврат с `refundId` = номер разбора.
Сверка записывает лишнее списание отдельной строкой учёта платежа со своей суммой и
`providerReference`. Возврат по разбору `double_charge` идёт по этой строке: команда
`refund` несёт её `providerReference`, сумма не больше лишнего списания, а предел
исходного списания для будущих заявок пассажира не тратится. Итог такого возврата
закрывает и разбор (PoC `double-charge-refund`). Каждый возврат — отдельная запись
платежа с ключом `refundId` заявки или решения правила; состояние самого платежа
остаётся `CAPTURED`. Если оператор подтвердил вину водителя, команда несёт `driverRef`:
Payments его не толкует, хранит в записи возврата и передаёт в `PaymentRefunded`, а сумму из
начисления водителя удерживает Payouts ([ADR-011](ADR-011-payouts-cancellation.md),
PoC `driver-fault-withhold`).

| Состояние возврата | Событие | Следующее состояние | Публикует |
|---|---|---|---|
| — | `RefundRequested` с `initiator` не из `support`, `refund_rules` | возврат не создаётся | команда уходит в DLQ с причиной `refund_sender_not_allowed` |
| — | `RefundRequested` с уже известным `refundId` | без изменения | ничего: повтор решения по той же заявке |
| — | сверка нашла второе списание по платежу | строка учёта лишнего списания | `PaymentReviewRequired(double_charge)` с лишней суммой и номером разбора |
| — | `RefundRequested` с `refundId` вне формата схемы: латиница, цифры, `.`, `_`, `-`, до 64 символов, без двоеточия | возврат не создаётся | команда уходит в DLQ с причиной `refund_id_invalid`: `refundId` — последняя часть ключа `<paymentId>:refund:<refundId>`, и с двоеточием результат не нашёл бы свой возврат (PoC `refund-id-colon`) |
| — | `RefundRequested`, платёж не `CAPTURED` или сумма больше остатка своей строки учёта: исходного списания за вычетом прошлых возвратов по нему или лишнего списания разбора | `FAILED` | `PaymentRefundFailed(not_captured)` или `PaymentRefundFailed(amount_exceeds_captured)` |
| — | `RefundRequested`, проверки пройдены | `PENDING` | команда `refund`, ключ `<paymentId>:refund:<refundId>` |
| `PENDING` | `ProviderOperationCompleted(refund)` | `REFUNDED` | `PaymentRefunded`; если `refundId` — номер разбора `double_charge`, ещё и `PaymentReviewResolved(refunded)` |
| `PENDING` | `ProviderOperationDeclined(refund)` | `FAILED` | `PaymentRefundFailed(declined)`; заявку дальше решает Support Service; у разбора `double_charge` — ещё и `PaymentReviewResolved(refund_failed)`, оператор возвращает вручную |
| `PENDING` | `ProviderOperationNotExecuted`, первый или второй подряд | без изменения | повтор `refund` с тем же ключом и новым `executeBefore` |
| `PENDING` | третий `ProviderOperationNotExecuted` подряд | `FAILED` | `PaymentRefundFailed(not_executed_limit)`; у разбора `double_charge` — ещё и `PaymentReviewResolved(refund_failed)` |
| `PENDING` | `ProviderOperationUnknown` | `UNKNOWN` | шлюз повторяет `status` |
| `UNKNOWN` | нет определённого ответа 1 час | `REVIEW` | `PaymentReviewRequired(unknown_timeout)` с `refundId` и своим `caseId`: технический разбор исхода, не решение о возврате. У автовозврата по разбору `double_charge` открыты оба разбора, и поздний ответ закрывает каждый своим `PaymentReviewResolved` с его `caseId` |
| `UNKNOWN` | поздний `ProviderOperationCompleted(refund)` | `REFUNDED` | `PaymentRefunded` |
| `REVIEW` | ещё один `ProviderOperationUnknown(refund)` | без изменения | ничего: разбор `unknown_timeout` по этому `refundId` уже открыт, шлюз продолжает `status` |
| `REVIEW` | поздний `ProviderOperationCompleted(refund)`: от `status` или ответ провайдера, внесённый дежурным в журнал шлюза | `REFUNDED` | `PaymentRefunded`, `PaymentReviewResolved(refunded)`; у автовозврата — ещё одно по разбору `double_charge` (PoC `double-charge-refund`) |
| `REVIEW` | поздний `ProviderOperationDeclined(refund)` или `ProviderOperationNotExecuted(refund)` тем же путём | `FAILED` | `PaymentRefundFailed(declined)` или `PaymentRefundFailed(not_executed)`, `PaymentReviewResolved(refund_failed)`, у автовозврата — и по разбору `double_charge`; денег не вернули, заявку дальше решает Support Service |

Отказ возврата не открывает разбор у дежурного: решение «вернуть или нет» принадлежит
поддержке, и `PaymentRefundFailed` возвращает заявку оператору.

## Инварианты

- Каждый переход проверяет пару `(cellEpoch, aggregateVersion)` и `eventId` во inbox в
  одной транзакции с ledger и outbox. Новое событие со старым `eventId` отсекается
  inbox, а новое `eventId` со старой парой отсекается условием версии. Повтор результата
  с тем же ключом не создаёт второй ledger effect.
- `UNKNOWN` — не успех и не отказ. Он не основание для разморозки, списания или
  `PaymentHoldFailed`.
- Результат, который противоречит терминальному состоянию, не переписывает итог саги:
  он запускает компенсацию внешнего эффекта и разбор. Остальные неподходящие результаты
  попадают в audit projection.
- Компенсация идемпотентна. Повторный `BookingCancelled` отсекает inbox, повторный
  `release` — журнал шлюза и ключ `<paymentId>:release`. `refund` использует тот же
  журнал и ключ `<paymentId>:refund:<refundId>`: повтор решения по заявке второго
  возврата не создаёт, а разные заявки — разные возвраты.
- Результат шлюза принимается, только если его `eventId` ещё не встречался, операция,
  ключ и `paymentEpoch` совпадают с записью платежа, `executeBefore` относится к текущей
  попытке, а пара (`cellEpoch`, `aggregateVersion`) результата больше последней
  принятой по этому ключу. Иначе результат пропускается или уходит в DLQ
  (`result_envelope_mismatch`). У `debt_capture` ключ сверяется с ключом открытой попытки,
  записанным в платеже, а не с префиксом `<paymentId>:debt:`. Ответ по ключу, исход
  которого уже применён, — копия из журнала шлюза или из зеркала после переключения: если
  его пара не новее или операция уже не текущая (`hold`, когда платёж ждёт `capture`), он
  пропускается как устаревший, а не уходит в DLQ и не поднимает алерт (PoC `result-envelope`).
- Технический разбор не поглощает определённый ответ провайдера: поздний ответ по операции
  разбора закрывает его итогом или открывает новый разбор со своей причиной.

## Разбор и сверка

Разбор ведёт дежурный команды Payments: она владеет и Payments, и Payouts, поэтому
решает и судьбу списания. Очередь разбора — часть Payments, отдельного процесса-оркестратора
нет.

| Источник | Что видит дежурный | Действие по runbook |
|---|---|---|
| `capture_declined` | отказ провайдера и код причины | повторить `status`; при снятой заморозке — `DEBT`, если сумма не ниже порога города, иначе `WRITTEN_OFF` |
| `unknown_timeout` | все попытки `status` и их ответы; у возврата — `refundId` | запросить провайдера по ключу вручную и внести его ответ в журнал шлюза со второй подписью (`resolvedBy=operator`); итог даёт таблица поздних ответов, решения без ответа провайдера нет |
| `capture_not_executed` | поздний ответ: списания по ключу не было | проверить заморозку у провайдера; `DEBT`, если сумма не ниже порога города, иначе `WRITTEN_OFF` |
| `release_declined`, `release_not_executed` | заморозка не снята: провайдер отказал или команда не исполнена | снять заморозку в кабинете провайдера или дождаться срока авторизации, затем `released` |
| `late_effect` | эффект после `NotExecuted` или отмены | убедиться, что `release` прошёл; передать случай владельцу шлюза |
| `not_executed_limit` | три команды подряд дошли до шлюза после срока | проверить отставание шлюза; после восстановления повторить операцию вручную или закрыть исходом |
| `trip_without_hold` | поездка завершена, а `hold` отклонён или не исполнен | `DEBT` на итог поездки, если он не ниже порога города, иначе `WRITTEN_OFF`: списания без заморозки по решению дежурного у шлюза нет, долг пассажир гасит сам через `debt_capture` |
| `reconciliation_mismatch` | расхождение ledger с отчётом провайдера | сверить по `idempotencyKey` и `providerReference`. Если расходится ответ, внесённый дежурным: списание у провайдера есть — `captured`, Booking снимает долг; списания нет — `DEBT` на сумму несостоявшегося списания, если она не ниже порога города, иначе `WRITTEN_OFF` |
| `double_charge` | сверка нашла второе списание по тому же платежу: лишняя сумма и обе ссылки провайдера | ничего вручную: правило Support Service отправляет возврат; итог разбора — `refunded` или `refund_failed`, при отказе заявку решает оператор поддержки |

Ежедневная сверка сравнивает ledger с отчётом провайдера, который шлюз получает
по своей команде. Расхождение открывает `PaymentReviewRequired(reconciliation_mismatch)`.
Итог разбора на начисление водителю не влияет: Payouts начисляет за завершённую поездку
по `TripCompleted`, а плату за позднюю отмену — по `BookingCancelled`, не дожидаясь
списания. Риск неоплаты несёт платформа ([ADR-011](ADR-011-payouts-cancellation.md)).
