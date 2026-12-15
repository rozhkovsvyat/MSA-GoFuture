# ADR-005. Tiered isolation для партнёров

## Контекст

GoFuture запускает локальные службы такси, банки и e-commerce партнёров в новых регионах. Партнёрам нужна кастомизация без доступа к данным соседей, а платформе нужен быстрый onboarding.

## Требования

Изоляция должна быть видна в IAM, API, Kafka и БД. Нужно поддержать шумного соседа, legal hold, аудит и разные уровни регулирования.

## Решение

Используются три tier:

- `shared`: одна региональная БД и Kafka-кластер, обязательные `tenant_id` в каждой таблице и PostgreSQL RLS. Все сервисы получают tenant context из проверенного токена.
- `isolated-schema`: отдельная schema и Kafka ACL для партнёров со строгими требованиями. Миграции выполняются шаблоном.
- `dedicated-cell`: отдельная ячейка и ключи для regulated или high-volume партнёра.

Новый tenant создаётся через onboarding flow. IAM policy и database policy генерируются из Tenant Registry. Пользовательский `tenantId` из тела запроса игнорируется, используется claim и server-side route.

## Альтернативы

| Модель | Последствие |
|---|---|
| shared tables без RLS | низкая цена, высокий риск cross-tenant утечки |
| database per tenant | сильная граница, операционная стоимость и длительный onboarding |
| tiered isolation | сложнее каталог и миграции, позволяет связать риск с ценой |

## Компромиссы

Shared tier требует строгих тестов policy и запрета raw SQL. Dedicated tier требует capacity planning. Перевод между tier выполняется как отдельная миграция с freeze и reconciliation.
