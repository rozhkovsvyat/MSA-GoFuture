# Дорожная карта на год

| Период | Результат | Критерий перехода |
|---|---|---|
| Месяцы 1–2 | стабилизация монолита, API facade, tracing, outbox для Booking и Driver | инцидентов на 70% меньше, MTTR 1 ч, 200 тыс. поездок |
| Месяцы 3–4 | Geography, Driver Location и Booking в первой региональной ячейке | location lag в SLO, старые клиенты обслуживаются через ACL |
| Месяцы 5–6 | Pricing, Fraud и Kafka event platform | quote p95 и fraud decision p95 измерены, DLQ пуст для критических topics |
| Месяцы 7–8 | Payments и Bank Integration Service, затем Payouts | ledger reconciliation и неизвестный банковский результат покрыты runbook |
| Месяцы 9–10 | Notification, Analytics pipeline и Flink/Spark | ClickHouse сверяется с источниками, модель pricing проходит shadow |
| Месяцы 11–12 | SEA-SG, SEA-ID, LATAM-BR, tenant onboarding и failover game days | >3 ячеек, 500 тыс. поездок на нагрузочном прогоне, SLO достигнут |

Каждый месяц содержит архитектурный гейт, migration watermark, контрактные тесты и отдельное окно rollback. Новая страна запускается шаблоном ячейки после юридического и capacity review.
