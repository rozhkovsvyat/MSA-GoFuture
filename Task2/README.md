# Task2. Event-Driven архитектура

## Результат

- [ADR Saga и Kafka](ADR-002-events.md)
- [Каталог доменных событий](event-catalog.md)
- [Топология Kafka и расчёт партиций](kafka-topology.md)
- [Saga и контракты компенсаций](saga.md)
- [Надёжная доставка и различающая пара](delivery-and-failure-modes.md)
- [Мониторинг и инструменты](monitoring.md)
- [C2 событийной платформы](c2-events.puml)

Поездка координируется полной хореографией. Payments содержит локальную state machine для ledger и взаимодействия с Bank Integration Service. Сквозного оркестратора нет.

![C2 событийной платформы](c2-events.png)
