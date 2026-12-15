# Хореографическая Saga поездки

| Шаг | Событие | Реакция | Компенсация/источник истины |
|---:|---|---|---|
| 1 | `BookingCreated` | Pricing считает quote, Driver ищет кандидата, Fraud проверяет риск | Booking хранит статус заявки |
| 2 | `FareQuoted` | Booking публикует подтверждение тарифа | новая quoteVersion, старая истекает по TTL |
| 3 | `DriverAssigned` | Booking подтверждает поездку, Notification отправляет push | `DriverAssignmentReleased` при отмене |
| 4 | `TripStarted` | Payments создаёт authorization intent | Payments ledger |
| 5 | `PaymentAuthorizationRequested` | Bank Integration вызывает банк | `PaymentAuthorizationReleaseRequested` при отмене |
| 6 | `TripCompleted` | Payments запрашивает capture, Pricing фиксирует итог | повтор с тем же idempotency key |
| 7 | `PaymentCaptured` | Payouts создаёт выплату, Notification сообщает результат | Payouts отклоняет повторный payout |
| 8 | `PaymentFailed` | Booking переводит поездку в `PAYMENT_REVIEW`, Notification сообщает | ручная сверка по ledger и bank reference |

Компенсационные события публикует владелец исходного эффекта. Таймер лишь переводит состояние в `UNKNOWN` и создаёт сигнал для владельца операции. Он не утверждает, что внешний эффект не произошёл.

Bank Integration нормализует результаты в `completed`, `declined`, `unknown`. Payments повторяет статусную проверку и закрывает ledger только после определённого ответа. Отдельный глобальный process manager отсутствует.
