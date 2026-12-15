# Мониторинг событийной платформы

## Методы и метрики

| Слой | Метрика | Начальный порог | Действие |
|---|---|---:|---|
| RED | rate/error/duration API | error > 1% за 5 мин | on-call сервиса |
| Kafka | consumer lag по topic/partition | > 30 с критического потока | scale consumers, затем incident |
| Kafka | under-replicated partitions | > 0 за 2 мин | SRE page |
| Kafka | DLQ rate | > 0 для payment/bank | остановить rollout, ручной replay |
| Stream | event-time watermark delay | > 10 с Pricing | деградация quote и alert |
| Business | booking confirmation rate | < 97% за 15 мин | Booking + Driver review |
| Business | driver assignment p95 | > 20 с | Dispatch capacity |
| Business | payment unknown rate | > 0,1% | Payments incident |
| Data | schema rejection | > 0 | owner должен исправить контракт |
| Infra | CPU/memory/disk Kafka | > 70/75/70% | capacity planning |

Трассировка использует OpenTelemetry `traceId` и `correlationId`, которые проходят HTTP edge, Kafka headers, outbox и Bank Integration. Логи структурированы и содержат `regionId`, `tenantIdHash`, `aggregateId`, `eventId`, `topic`, `partition`, `offset`.

## Инструменты на C2

Prometheus собирает метрики приложений, Kafka Exporter и PostgreSQL Exporter. Grafana хранит SLO-панели. Alertmanager маршрутизирует paging и ticket alerts. Loki хранит структурированные логи. OpenTelemetry Collector экспортирует traces в Tempo. Flink exposes checkpoint and watermark metrics. ClickHouse/DataLens получает обезличенные бизнес-агрегаты.
