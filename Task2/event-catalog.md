# Каталог событий

Envelope всех сообщений: `eventId`, `eventType`, `schemaVersion`, `occurredAt`, `regionId`, `tenantId`, `aggregateId`, `correlationId`, `causationId`, `producer`, `dataClassification`.

| Событие | Источник истины | Потребители | Kafka key | Версия |
|---|---|---|---|---|
| `BookingCreated` | Booking | Pricing, Driver, Fraud, Analytics | region:trip | v1 |
| `FareQuoted` | Pricing | Booking, Passenger API, Analytics | region:trip | v1 |
| `DriverLocationUpdated` | Driver | Geography, Dispatch, Analytics | region:driver | v1 |
| `DriverAssigned` | Driver | Booking, Notification, Analytics | region:trip | v1 |
| `FraudCheckRequested` | Fraud policy | Fraud | region:trip | v1 |
| `FraudDecisioned` | Fraud | Booking, Payments | region:trip | v1 |
| `TripStarted` | Booking | Payments, Notification, Analytics | region:trip | v1 |
| `TripCompleted` | Booking | Payments, Pricing, Analytics | region:trip | v1 |
| `PaymentAuthorizationRequested` | Payments | Bank Integration | region:payment | v1 |
| `BankAuthorizationCompleted` | Bank Integration | Payments | region:payment | v1 |
| `BankAuthorizationUnknown` | Bank Integration | Payments, SRE | region:payment | v1 |
| `PaymentCaptured` | Payments | Payouts, Notification, Analytics | region:payment | v1 |
| `PaymentFailed` | Payments | Booking, Notification, Fraud | region:payment | v1 |
| `PayoutRequested` | Payouts | Bank Integration | region:payout | v1 |
| `NotificationRequested` | domain owner | Notification | region:aggregate | v1 |
| `RegionResolved` | Geography | Booking, Edge | region:passenger | v1 |

PII поля проходят классификацию в Schema Registry. Поля `phone`, точные координаты и платёжные реквизиты имеют `restricted` и не публикуются в глобальный cross-cell topic.
