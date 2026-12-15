# Доставка и отказовые режимы

| Отказ | Механизм | Наблюдаемый результат |
|---|---|---|
| сервис записал БД, упал до публикации | transactional outbox + relay | событие публикуется после восстановления |
| producer упал после отправки | idempotent producer, eventId | consumer dedupe, один бизнес-эффект |
| consumer упал до commit offset | inbox unique(eventId), повтор | handler безопасно повторяется |
| consumer упал после внешнего эффекта | idempotency key у Bank Integration и ledger | повтор возвращает прежний reference |
| Kafka broker недоступен | retry с backoff, alert на lag | заказ остаётся в состоянии pending |
| poison message | retry topic → DLQ | ручной replay после исправления |
| schema несовместима | Registry compatibility `BACKWARD` | публикация блокируется до совместимой версии |
| ячейка недоступна | geo health routing | новые запросы идут в разрешённую standby policy |
| ответ банка потерян | `unknown` + status query | повторного списания нет, инцидент виден |

## Различающая пара

Позитивный прогон: `PaymentAuthorizationRequested` записан, ответ банка получен, offset commit завершён.

Отличающий прогон: после ответа банка процесс завершается до commit offset. Сообщение доставляется повторно. В обоих случаях ledger содержит одну authorization, `eventId` закрыт inbox, а второй вызов банка использует тот же idempotency key и не создаёт новый эффект.

Гарантия распространяется на семантику платежа и шлюза. Kafka сама по себе не даёт транзакцию с внешним банком.
