# Arquitectura actual del backend CuadreEnv

> Documento de referencia para análisis y evolución arquitectónica. Describe el código existente en la rama actual; no representa todavía una arquitectura objetivo.

## 1. Resumen ejecutivo

El backend es una API ASP.NET Core sobre .NET 10, organizada como una variante de Onion Architecture:

- **Web/API:** `crud-onion`; controllers, middleware, autenticación, Swagger, SignalR y composición de dependencias.
- **Business Logic:** `BusinessLogic`; DTOs, validadores, interfaces y servicios de aplicación/negocio.
- **Data Access:** `DataAccess`; `OnionDbContext`, PostgreSQL/EF Core, repositorios, Unit of Work, migraciones y tenancy.
- **Domain:** `Domain`; entidades y reglas/modelos del negocio.
- **Common:** `Onion.Common`; contratos y cross-cutting compartido.

La aplicación se ejecuta como un **monolito modular multi-tenant**. La base de datos PostgreSQL es compartida y el aislamiento se implementa principalmente mediante `CompanyId`, proveedores de tenant y filtros globales de EF Core.

## 2. Diagrama de solución

```mermaid
graph TD
	Client[Frontend / clientes HTTP] --> API[crud-onion\nASP.NET Core Web API]
	API --> MW[Middleware y filtros]
	API --> C[Controllers]
	API --> H[SignalR Hubs]
	C --> BL[BusinessLogic\nServicios + DTOs + validadores]
	BL --> DA[DataAccess\nRepositorios + UnitOfWork]
	BL --> EXT[Servicios externos\nClerk / DGII / USM / SMTP]
	DA --> DB[(PostgreSQL\nEF Core / OnionDbContext)]
	BG[Hosted Services] --> BL
	BG --> DA
	COMMON[Onion.Common\ncontratos, errores, autorización] --> API
	COMMON --> BL
	COMMON --> DOMAIN[Domain]
	DOMAIN --> DA

	subgraph Tests[Pruebas]
	  DT[Domain.Tests]
	  UT[Onion.Tests]
	  BLT[Onion.BusinessLogic.Tests]
	  IT[Onion.IntegrationTests]
	end
	DT --> DOMAIN
	UT --> API
	UT --> BL
	BLT --> BL
	IT --> API
```

## 3. Dependencias entre proyectos

```mermaid
graph LR
	Common[Onion.Common]
	Domain[Domain]
	Data[DataAccess]
	Logic[BusinessLogic]
	Web[crud-onion]

	Domain --> Common
	Data --> Domain
	Logic --> Data
	Logic --> Common
	Web --> Logic
	Web --> Data
```

### Observaciones

- La dirección general de dependencias sigue la intención de Onion, pero `BusinessLogic` conoce repositorios concretos/interfaces de `DataAccess` y la API registra detalles de infraestructura. Esto es funcional, aunque deja margen para separar mejor casos de uso de persistencia.
- `Onion.Common` tiene referencia al framework compartido `Microsoft.AspNetCore.App`; por tanto, no es completamente agnóstico de ASP.NET.
- El proyecto web referencia simultáneamente `BusinessLogic` y `DataAccess` porque compone el sistema y registra middleware/proveedores concretos.
- Los nombres de namespace contienen variantes históricas como `Onion.BussinesLogic` y `Onion.BusinessLogic`; es una deuda de consistencia que aumenta el riesgo de errores de wiring.

## 4. Estructura por capa

### 4.1 Web/API (`crud-onion`)

| Área | Ubicación | Responsabilidad |
|---|---|---|
| Entrada HTTP | `Controllers/` | Endpoints REST y adaptación HTTP a servicios |
| Composición | `Program.cs` | DI, autenticación, CORS, Swagger, health checks y pipeline |
| Seguridad | `Authentication/`, `Authorization/` | Clerk, JWT, API interna, módulos y políticas |
| Pipeline | `Middleware/`, `Filters/` | Correlation ID, errores, tenant, cuenta, suscripción, auditoría |
| Tiempo real | `Hubs/`, `Services/` | Alertas de seguridad y notificaciones de agenda con SignalR |
| Integraciones | `Webhooks/`, `Authentication/` | Webhooks y cliente/tenant de Clerk |
| Operación | `Health/`, `Swagger/` | Health check de base de datos y documentación OpenAPI |

### 4.2 Business Logic (`BusinessLogic`)

- `Dtos/`: contratos de entrada/salida de API.
- `Services/Abstract/`: interfaces de servicios.
- `Services/Concrete/`: implementación de casos de negocio.
- `Services/Infrastructure/`: servicios auxiliares, por ejemplo paginación.
- `Configurations/DependencyInjection/`: registro de servicios, validadores y módulo de caja.
- `Validators/`: FluentValidation y reglas de entrada.
- `Profiles/`: AutoMapper.
- `Background/` y `HostedServices/`: outbox fiscal y procesamiento de créditos vencidos.

### 4.3 Data Access (`DataAccess`)

- `OnionDbContext.cs`: DbSets, relaciones, índices, concurrencia, filtros globales y persistencia.
- `Repositories/`: repositorios específicos y genérico.
- `UnitOfWork.cs`: acceso agrupado y transacciones EF Core.
- `Tenant/`: tenant ambient, tenant por JWT y validador de membresía.
- `Clerk/`: representaciones auxiliares de organizaciones/usuarios externos.
- `Configurations/`: registro de repositorios y configuraciones de entidades.
- `Migrations/`: evolución del esquema PostgreSQL.

### 4.4 Domain (`Domain`)

Los agregados/modelos se agrupan por capacidad:

- **Comercial:** productos, categorías, tipos de producto, ventas, compras, cotizaciones, devoluciones.
- **Inventario:** almacenes, inventarios, movimientos y detalles.
- **Finanzas/caja:** cuentas por cobrar/pagar, pagos, sesiones de caja, conciliación bancaria, planes/cuotas.
- **Facturación fiscal:** documentos fiscales, secuencias y tipos de comprobantes.
- **Agenda:** citas, profesionales, disponibilidad, recursos y notificaciones.
- **SaaS/tenant:** compañías, suscripciones, usuarios, membresías, invitaciones y configuración.
- **Gobierno/auditoría:** logs, incidentes de fraude, solicitudes de gestión y requests procesados.

## 5. Flujo de una solicitud HTTP

```mermaid
sequenceDiagram
	participant F as Frontend
	participant P as Program/pipeline
	participant A as JWT/Clerk
	participant T as TenantMiddleware
	participant S as SubscriptionMiddleware
	participant C as Controller
	participant B as Business service
	participant U as UnitOfWork/DbContext
	participant D as PostgreSQL

	F->>P: HTTP request + Bearer JWT (+ X-Company-Id)
	P->>P: CORS, compresión, CorrelationId
	P->>P: ApiExceptionMiddleware
	P->>A: Autenticar token
	A-->>P: Claims de usuario/rol/company
	P->>T: Resolver CompanyId y validar membresía
	T->>U: Consultar usuario/membresía si hace falta
	U->>D: Consulta con filtros de tenant
	D-->>U: Resultado
	P->>S: Validar suscripción para escrituras
	S->>C: Continuar
	C->>B: Ejecutar caso de negocio
	B->>U: Repositorios / transacción / SaveChanges
	U->>D: Persistir cambios
	D-->>U: Resultado
	U-->>B: Entidades/resultado
	B-->>C: DTO / ApiResponse
	C-->>F: Respuesta HTTP
```

### Orden principal del pipeline

El orden efectivo definido en `crud-onion/Program.cs` es:

1. CORS y compresión.
2. `CorrelationIdMiddleware`.
3. `ApiExceptionMiddleware`.
4. Validación de licencia al arrancar.
5. Static files, health, raíz y Swagger.
6. SignalR hub.
7. HTTPS fuera de Development.
8. Autenticación JWT.
9. `ActiveAccountMiddleware`.
10. Rate limiting.
11. `InternalApiAuthMiddleware`.
12. `TenantMiddleware`.
13. `SubscriptionEnforcementMiddleware`.
14. Autorización ASP.NET Core.
15. Controllers.

## 6. Multi-tenancy y seguridad

### Resolución del tenant

`TenantMiddleware` obtiene el `CompanyId` desde:

1. `HttpContext.Items["TenantCompanyId"]`.
2. Header `X-Company-Id`.
3. Claims `company_id`, `companyId` o `CompanyId`.
4. Base de datos, usando el usuario autenticado, cuando no viene explícito.

Después valida la membresía activa y deja el tenant resuelto en `HttpContext.Items`. `JwtTenantProvider` lo expone al resto de la aplicación.

### Aislamiento en EF Core

`OnionDbContext` expone `TenantCompanyId` y aplica `HasQueryFilter` a entidades tenant-owned. Los filtros comparan `CompanyId` contra `TenantCompanyIdForQuery`; algunas entidades legadas usan `OrganizationId` como columna reutilizada.

Los trabajos en segundo plano utilizan `AmbientTenantProvider` con `AsyncLocal` para ejecutar operaciones tenant por tenant. Las operaciones administrativas o de workers usan `IgnoreQueryFilters()` de forma explícita.

### Capas de protección

- JWT Bearer con issuer, audience opcional, lifetime y clave de firma.
- Política global `FallbackPolicy` que exige usuario autenticado.
- Middleware Clerk para verificar acceso al SaaS.
- Middleware de cuenta activa.
- Middleware de API interna para endpoints internos.
- Middleware de suscripción: permite lecturas y controla escrituras por compañía.
- Atributos/políticas de roles, permisos, módulos y features.
- Validación de membresía por compañía.
- Auditoría de aprobaciones de eliminación.

> Regla de evolución: cualquier cambio debe preservar el aislamiento estricto por `CompanyId`, especialmente en endpoints que usan `IgnoreQueryFilters`, workers, reportes, importaciones y operaciones administrativas.

## 7. Persistencia y consistencia

```mermaid
graph TD
	Service[Servicio de negocio] --> UOW[IUnitOfWork]
	UOW --> Repo[Repositorios específicos/genérico]
	UOW --> TX[IDbContextTransaction]
	Repo --> Context[OnionDbContext]
	TX --> Context
	Context --> Filters[Filtros tenant + soft delete + active]
	Context --> Concurrency[RowVersion/xmin y conflictos EF]
	Context --> Indexes[Índices y restricciones por CompanyId]
	Context --> PG[(PostgreSQL)]
```

Se usa `UnitOfWork` para agrupar repositorios y exponer `SaveChangesAsync`, transacciones y execution strategies. Los dominios de almacén, caja, ventas, importación y conciliación tienen operaciones transaccionales explícitas. La facturación fiscal usa un patrón outbox basado en `FiscalDocuments` y auditorías de envío.

### Integridad destacada

- Índices únicos tenant-scoped para claves de negocio e idempotencia.
- Concurrencia optimista y traducción de `DbUpdateConcurrencyException` a conflicto HTTP.
- Movimientos de almacén y caja con transacciones explícitas.
- Outbox fiscal con estados `Pending`, `Processing`, `Retry`, aceptación/rechazo y reintentos.
- Migraciones EF Core en `DataAccess/Migrations`.

## 8. Módulos funcionales expuestos

| Módulo | Superficie principal |
|---|---|
| Identidad y acceso | Auth, usuarios, compañías, invitaciones, RBAC, superusuarios |
| Catálogo | Products, categories, product types, units of measurement |
| Compras y proveedores | Purchases, purchase receipts, suppliers |
| Ventas | Sales, payments, returns, quotations |
| Inventario | Warehouses, entries, outlets, transfers, movements |
| Caja/finanzas | Cash register, sessions, movements, accounts receivable, credits |
| Fiscal | Fiscal sequences, taxpayer, DGII reports, credit notes |
| Agenda | Appointments, agenda, public booking, routes |
| SaaS | Subscription, company settings, entitlements, feature checks |
| Operación | Dashboard, reports, metrics, data exchange, fraud guardian |
| Integraciones | Clerk webhooks, USM proxy, DGII, SMTP, SignalR |

Los controllers se encuentran en `crud-onion/Controllers`. La convención global antepone `/v1`, aunque todavía conviven rutas históricas con prefijos `api/`, rutas por nombre de controller y excepciones públicas.

## 9. Procesamiento asíncrono e integraciones

- `FiscalOutboxWorker`: consulta documentos pendientes, reclama lotes, asigna contexto tenant, envía a DGII/mock y registra auditoría/reintentos.
- `CreditOverdueHostedService`: recorre compañías y ejecuta revisión de créditos vencidos con contexto tenant ambient.
- `SignalRSecurityAlertPublisher` y `SignalRAgendaNotificationPublisher`: publican eventos a hubs.
- `ClerkWebhookService` y `SvixWebhookVerifier`: reciben y verifican eventos de Clerk.
- `DgiiFiscalSubmissionProvider`: integración fiscal configurable; `MockFiscalSubmissionProvider` se usa cuando DGII está deshabilitado.
- Clientes nombrados `Dgii`, `ProductLookup` y `Usm` se configuran mediante `IHttpClientFactory`.

## 10. Contratos y manejo de errores

- La API utiliza DTOs en `BusinessLogic/Dtos` para reducir exposición directa de entidades.
- `ApiResponse<T>` define `Success`, `StatusCode`, `ErrorCode`, `Data`, `Message` y `Errors`.
- `ValidateModelAttribute` normaliza errores de validación.
- `ApiExceptionMiddleware` convierte excepciones de negocio, tenant, caja, stock, fiscalidad y concurrencia a respuestas HTTP con códigos estables.
- La configuración JSON ignora ciclos y valores nulos y serializa enums como texto.

Área a vigilar: no todos los caminos aparentan construir exactamente el mismo `ApiResponse<T>`; las respuestas directas de middleware (por ejemplo suscripción, membresía o Clerk) deben mantenerse alineadas con el contrato global del frontend.

## 11. Pruebas existentes

| Suite | Cobertura observada |
|---|---|
| `Domain.Tests` | Integridad financiera y discrepancias de caja |
| `Onion.BusinessLogic.Tests` | Ventas, agenda, fechas/finanzas y proveedor fiscal |
| `Onion.Tests` | Tenancy, aislamiento de usuarios, autorización, middleware, contratos de módulos, warehouse, importación y endpoints |
| `Onion.IntegrationTests` | Host ASP.NET, infraestructura y escenarios de integración con PostgreSQL/configuración |

La prueba de integración referencia el proyecto web completo, lo que permite validar composición real, pero también acopla los tests al arranque y configuración de la aplicación.

## 12. Riesgos y oportunidades arquitectónicas

### Prioridad P0: integridad y aislamiento

1. **Unificar el contexto de tenant.** Reducir las fuentes alternativas (`Items`, header, claims, `ITenantProvider`, `AsyncLocal`, fallback de usuario) a un contrato único, con validación explícita de precedencia y prohibición de cambiar de tenant dentro de una operación.
2. **Auditar todos los `IgnoreQueryFilters()`.** Cada uso debe tener razón documentada, autorización fuerte y pruebas de no fuga entre compañías.
3. **Asegurar respuestas homogéneas.** Centralizar respuestas de middleware, errores y controllers bajo el contrato `ApiResponse`.
4. **Revisar el registro DI duplicado.** `AddServices()` y `AddDomainServices()` registran varias interfaces repetidas (`IAuthService`, `IUserService`, `ISaleService`, compañía, cliente y proveedor); dejar un único registro por servicio.

### Prioridad P1: límites de módulos y mantenibilidad

5. **Separar por módulos verticales.** Mover gradualmente controller, DTO, caso de uso, validación y persistencia específica de cada módulo a slices de `Sales`, `Inventory`, `Cash`, `Fiscal`, `Agenda` y `SaaS`.
6. **Definir casos de uso explícitos.** Evitar que controllers dependan de servicios grandes y que `UnitOfWork` se convierta en un contrato universal de todos los agregados.
7. **Normalizar nombres y namespaces.** Corregir progresivamente `BussinesLogic`/`BusinessLogic`, nombres singulares/plurales y rutas históricas, conservando compatibilidad mediante versionado.
8. **Aislar integraciones externas.** Encapsular Clerk, DGII, USM, correo y SignalR detrás de puertos de aplicación, con timeouts, retry policy, circuit breaker y métricas.

### Prioridad P2: operación y evolución

9. **Observabilidad estructurada.** Propagar CorrelationId/RequestId a logs, métricas y auditoría; medir latencia por módulo, errores, retries del outbox y conflictos de concurrencia.
10. **Outbox/inbox generalizado.** Extender idempotencia y procesamiento durable a eventos de dominio y webhooks, no solo fiscalidad.
11. **Migraciones controladas.** Ejecutar migraciones fuera del arranque productivo y usar un proceso de despliegue/versionado de esquema dedicado.
12. **Contratos automatizados.** Generar OpenAPI versionado y agregar pruebas de contrato para frontend, especialmente rutas `/v1`, formatos de error, módulos granulares y campos opcionales.
13. **Composición más pequeña.** Extraer registros de DI, autenticación, observabilidad, Swagger y pipeline a extensiones por responsabilidad para reducir `Program.cs`.

## 13. Arquitectura objetivo sugerida

```mermaid
graph TB
	API[API adapters\nControllers / Webhooks / Hubs]
	APP[Application\nCommands, queries, DTOs, ports]
	MOD[Vertical modules\nSales / Inventory / Cash / Fiscal / Agenda / SaaS]
	DOMAIN[Domain\nAggregates, policies, domain events]
	INFRA[Infrastructure\nEF, PostgreSQL, Clerk, DGII, email, messaging]
	WORKERS[Workers\nOutbox, inbox, scheduled jobs]

	API --> APP
	APP --> MOD
	MOD --> DOMAIN
	APP --> INFRA
	WORKERS --> APPe
	INFRA --> DOMAIN
	INFRA --> DB[(PostgreSQL)]
```

La transición debe ser incremental: primero contratos/tenant/idempotencia y pruebas de aislamiento; luego módulos verticales; finalmente extracción de infraestructura y eventos cuando exista una necesidad operativa real. No se recomienda convertir el backend en microservicios antes de estabilizar los límites de módulos y los contratos.

## 14. Archivos de entrada para futuras mejoras

- Composición: `crud-onion/Program.cs`.
- Modelo y filtros: `DataAccess/OnionDbContext.cs`.
- Tenant web: `crud-onion/Middleware/TenantMiddleware.cs` y `crud-onion/Tenant/JwtTenantProvider.cs`.
- Tenant de jobs: `DataAccess/Tenant/AmbientTenantProvider.cs`.
- Persistencia: `DataAccess/Repositories/Concrete/UnitOfWork.cs`.
- Errores: `crud-onion/Middleware/ApiExceptionMiddleware.cs` y `Onion.Common/Models/ApiResponse.cs`.
- Registro DI: `BusinessLogic/Configurations/DependencyInjection/` y `DataAccess/Configurations/DependencyInjection/`.
- Integridad de almacén: `BusinessLogic/Services/Concrete/WarehouseService.cs`.
- Outbox fiscal: `BusinessLogic/Background/FiscalOutboxWorker.cs`.
- Contratos de aislamiento: `tests/Onion.Tests/TenantFlowTests.cs` y `tests/Onion.Tests/UserTenantIsolationTests.cs`.
