# Карта сервисов и владение данными

| Команда | Сервис | Владеет данными | События |
|---|---|---|---|
| Booking | Booking Service | поездка, статус заказа, точки маршрута, зафиксированная цена | BookingCreated, BookingConfirmed, BookingCancelled (с платой за позднюю отмену), TripStarted, TripCompleted; команда DebtPaymentRequested в `payment-debt__v1__command` (пассажир оплачивает долг картой на выбор) |
| Driver | Driver Service | профиль водителя, доступность, геопозиция, назначение | DriverLocationUpdated, DriverAssigned, DriverApproachChanged, DriverAssignmentCancelled, DriverNotFound |
| Pricing | Pricing Service | тариф, котировка, политика надбавки | FareQuoted, SurgeChanged, TariffSnapshot |
| Payments | Payments Service | денежное состояние поездки, ledger, очередь разбора | PaymentHeld, PaymentHoldFailed, PaymentCaptured, PaymentRefunded, PaymentRefundFailed, PaymentReleased, PaymentCaptureFailed, PaymentReviewRequired, PaymentReviewResolved |
| Payments | Payouts Service | начисления водителям за завершённые поездки и плату за позднюю отмену, выплаты | PayoutSent, PayoutFailed |
| Поддержка (бэк-офис) | Support Service | заявки пассажиров на возврат за 30 дней, правило автоматического возврата двойного списания, решения операторов; своя БД | команда RefundRequested в `payment-refund__v1__command`; читает PaymentReviewRequired(double_charge), PaymentReviewResolved, PaymentRefunded и PaymentRefundFailed |
| Notification | Notification Service | шаблоны и статус доставки | читает факты, публикует PushRequested в Notification Integration |
| Geography | Geography Service | зоны обслуживания, города, геоиндексы | ZoneSnapshot |
| Fraud | Fraud Service | решения по риску и признаки фрода | FraudCheckPassed, FraudCheckFailed |
| Платформенная команда | Bank, Maps и Notification Integration | журнал внешних операций, квоты и ключи провайдеров, проекция адресов | ProviderOperation*, MapSearchCompleted/Failed, PushDelivered/Failed |
| Платформенная команда | Tenant Registry, Provisioner, Partner Integration | партнёры, договор, ячейка, состояние подключения, потоки партнёров | PartnerOnboardingRequested, PartnerReady, PartnerOnboardingFailed, TenantProvision*, PartnerStreamEvent |
| Analytics | Data Platform | агрегаты и признаки для моделей | ZoneDemandSupplyUpdated, CityAggregateUpdated |

Команда «Поддержка» — девятая, сверх восьми доменных команд кейса; это допущение.
Оператор поддержки не инженер Payments: решение «вернуть или нет» принимает бэк-офис, а
команда Payments только исполняет возврат. Support Service строится на этапе 7 вместе с
Payments ([очерёдность](extraction-order.md)).

Бухгалтер в AS-IS контролировал выплаты в админ-панели Django. В To-Be он работает в
бэк-офис-портале с ролью `FinanceController`: читает выплаты Payouts и ledger-отчёты
Payments, сверяет выплаты с выпиской банка, но деньги не меняет
([матрица доступа](../Task5/access-matrix.md)). Django Admin выводится вместе с переносом
Payouts на этапе 8.

Каждый сервис имеет собственную схему хранения. Обмен идёт через Kafka. `tenantId`,
`cellId`, `cellEpoch`, `aggregateId` и `correlationId` входят в конверт каждого
сообщения ([каталог событий](../Task2/event-catalog.md)). SQL к чужой базе запрещён.

Driver не выбирает ближайшую машину только по расстоянию. Он получает версии
спроса и свободной ёмкости зоны из `ZoneDemandSupplyUpdated`, оценивает ETA,
доступность и риск образования горячей зоны, а затем либо назначает подходящего
кандидата, либо держит поиск до таймаута и публикует `DriverNotFound`. Если водитель
отказался после назначения, Driver ищет замену до `reassignDeadline`.
