# Task3. Высокая нагрузка, регионы и failover

## Результат

- [ADR региональных ячеек](ADR-003-regions.md)
- [Выбор регионов](regions.md)
- [Схема репликации](replication.puml)
- [Геомаршрутизация](geo-routing.puml)
- [C4 failover](failover-c4.puml)
- [C2 с WAF и Firewall](c2-security.puml)
- [Сценарии отказа](failover-scenarios.md)
- [Стратегия комплаенса](compliance.md)

Красный цвет на диаграммах обозначает добавленные в To-Be компоненты и связи. 99,99% относится к критическому пути «создать поездку → назначить водителя → подтвердить поездку», 99,95% — к вторичным функциям.

![Failover C4](failover-c4.png)
![Геомаршрутизация](geo-routing.png)
