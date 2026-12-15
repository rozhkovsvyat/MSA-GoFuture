# Карта сервисов и владение данными

| Команда | Сервис | Владеет данными | События |
|---|---|---|---|
| Booking | Booking Service | поездка, статус заказа, точки маршрута | BookingCreated, BookingConfirmed, BookingCancelled |
| Driver | Driver Service | профиль водителя, availability, location | DriverLocationUpdated, DriverAssigned |
| Pricing | Pricing Service | тариф, quote, surge policy | FareQuoted, SurgeChanged |
| Payments | Payments Service | payment state, authorization ledger | PaymentAuthorized, PaymentCaptured, PaymentFailed |
| Payments Operations | Payouts Service | выплаты партнёрам и продавцам | PayoutRequested, PayoutSettled |
| Notification | Notification Service | шаблон и delivery status | NotificationRequested, NotificationDelivered |
| Geography | Geography Service | зоны, города, geo indexes | RegionResolved, ServiceAreaChanged |
| Fraud | Fraud Service | risk decision и признаки фрода | FraudCheckRequested, FraudDecisioned |
| Platform | Bank Integration Service | банковский adapter state и audit | BankOperationRequested, BankOperationCompleted |
| Analytics | Analytics/Data Platform | агрегаты и ML features | FeatureUpdated, MetricReady |

Каждый сервис имеет собственную схему хранения. Обмен идёт через Kafka. `tenantId`, `regionId`, `aggregateId` и `correlationId` входят в envelope каждого сообщения. SQL к чужой базе запрещён.
