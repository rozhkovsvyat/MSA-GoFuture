# Матрица ролей и доступа

| Роль | Booking | Driver | Payments | Analytics | Tenant Admin | Операции |
|---|---|---|---|---|---|---|
| `PartnerOwner` | read/write своего tenant | read | read settlements | read tenant marts | manage users/policies | export по approval |
| `PartnerDispatcher` | read/write trips | read availability | none | read operational | none | no bulk export |
| `PartnerFinance` | read trip totals | none | read payout status | read finance marts | none | request reconciliation |
| `PartnerAnalyst` | read aggregated | read aggregated | masked read | read tenant marts | none | no raw PII |
| `SupportOperator` | read masked, ticket action | read masked | read masked status | none | none | break-glass with audit |
| `PlatformSRE` | service health | service health | service health, no payload | pipeline health | no business data | incident action |
| `TenantProvisioner` | none | none | none | none | create/config tenant | service account only |

SSO выдаёт identity. IAM policy добавляет `tenantId`, `regionId`, роли и scopes. API Gateway и каждый сервис проверяют claims. Права на сырые PII разделены от прав на агрегаты. Break-glass требует MFA, тикет и immutable audit.
