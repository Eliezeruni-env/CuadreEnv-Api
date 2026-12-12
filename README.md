# CuadreEnv API

Backend REST para **CuadreEnv**, una plataforma SaaS multiempresa para administrar ventas, inventario, almacenes, cajas, cuentas por cobrar, compras, agenda y comprobantes fiscales. La API está diseñada para que varias empresas operen sobre la misma infraestructura manteniendo el alcance de los datos por `CompanyId`.

Este repositorio contiene la API y sus capas de dominio, negocio y persistencia. El frontend web/PWA y los servicios externos de licenciamiento se integran mediante HTTP/JSON, JWT y eventos en tiempo real.

## Qué resuelve

- Punto de venta y registro de ventas con detalle de productos, pagos y clientes.
- Inventario multi-almacén con entradas, salidas, transferencias y trazabilidad de movimientos.
- Catálogo de productos, categorías, tipos de producto, unidades de medida y proveedores.
- Apertura, cierre y arqueo de cajas; movimientos de efectivo y conciliación bancaria.
- Compras, cotizaciones, devoluciones, notas de crédito y cuentas por cobrar.
- Clientes por empresa, cliente contado, créditos y seguimiento de saldos.
- Agenda, citas, disponibilidad, calendario, reportes y notificaciones en tiempo real.
- Integración preparada para comprobantes fiscales y servicios de la DGII.
- Administración de empresas, usuarios, invitaciones, suscripciones, configuraciones y módulos.
- Observabilidad básica mediante `requestId`, logs estructurados, health checks y métricas operativas.

## Estado y alcance de la implementación

La solución incluye una API funcional sobre PostgreSQL, migraciones de Entity Framework Core, contratos DTO, validación de modelos, servicios de negocio, middleware transversal y suites de pruebas. Entre las mejoras de integridad y confiabilidad implementadas se encuentran:

- Migración y configuración de persistencia con PostgreSQL/Npgsql.
- Aislamiento multi-tenant mediante el `companyId` del JWT, middleware de tenant y filtros globales de EF Core.
- Procesamiento transaccional de operaciones sensibles de inventario, caja y documentos fiscales.
- Respuestas de error consistentes, correlación de solicitudes y manejo global de excepciones.
- Protección de endpoints internos mediante `X-Internal-ApiKey` y validación estricta de configuración en producción.
- Rate limiting para autenticación y operaciones de búsqueda sensibles.
- Compresión Brotli/Gzip, CORS configurable, Swagger/OpenAPI, SignalR y health checks.
- Separación de secretos, configuraciones locales y artefactos de compilación mediante `.gitignore`, `.env.example` y `SECURITY.md`.

> **Nota de autorización:** el proyecto conserva temporalmente el bypass de comprobaciones de roles/módulos configurado en `Authorization:BypassRoleAndModuleChecks` para facilitar la operación durante esta etapa. La autenticación y el aislamiento por tenant siguen siendo responsabilidades activas; el control granular de permisos debe endurecerse antes de una puesta en producción con perfiles de acceso diferenciados.

## Tecnologías

| Área | Tecnología |
| --- | --- |
| Runtime y API | .NET 10, ASP.NET Core Web API, C# con nullable reference types |
| Arquitectura | Onion Architecture / Clean Architecture, inyección de dependencias |
| Persistencia | Entity Framework Core 10, PostgreSQL, Npgsql, migraciones EF Core |
| Seguridad | JWT Bearer, claims de tenant, BCrypt, API key para endpoints internos |
| Contratos | DTOs, validadores, JSON, ApiResponse y Swagger/OpenAPI |
| Tiempo real | SignalR para alertas de seguridad y notificaciones de agenda |
| Resiliencia | Middleware de excepciones, correlation IDs, rate limiting, health checks |
| Observabilidad | Serilog, consola y archivos rotativos, métricas y diagnósticos |
| Pruebas | xUnit, FluentAssertions, Moq, EF Core InMemory, ASP.NET Core Testing |
| Despliegue | Docker multi-stage, Heroku Container y proveedores compatibles con PostgreSQL |

## Arquitectura y estructura

```text
CuadreEnv-Api/
├── crud-onion/                 # API HTTP, controllers, middleware y composición
│   ├── Controllers/            # Endpoints REST por módulo
│   ├── Authentication/         # Integraciones y autenticación externa
│   ├── Authorization/          # Convenciones de autorización por módulo
│   ├── Middleware/             # Tenant, errores, correlación, suscripción e internos
│   ├── Health/                 # Health checks de la aplicación y base de datos
│   ├── Hubs/                   # Hubs SignalR
│   └── Program.cs              # DI, pipeline, seguridad y configuración
├── BusinessLogic/              # Casos de uso, servicios, DTOs y validadores
├── DataAccess/                 # OnionDbContext, repositorios y migraciones
├── Domain/                     # Entidades, enums y reglas del dominio
├── Onion.Common/               # Contratos, modelos ApiResponse y servicios compartidos
├── Domain.Tests/               # Pruebas de entidades y reglas de dominio
├── tests/
│   ├── Onion.Tests/            # Pruebas generales
│   ├── Onion.BusinessLogic.Tests/
│   └── Onion.IntegrationTests/
├── docs/                       # Arquitectura, flujos, módulos y operación
├── scripts/                    # Flujos de desarrollo, API e integración
├── Dockerfile                  # Imagen reproducible de build/runtime
├── crud-onion.slnx             # Solución .NET
└── .env.example                # Plantilla sin secretos reales
```

La dependencia fluye hacia el centro del dominio: la API coordina solicitudes, `BusinessLogic` ejecuta casos de uso, `DataAccess` persiste y `Domain` contiene las entidades y reglas principales.

## Multi-tenancy y seguridad de datos

Cada solicitud autenticada debe proporcionar un JWT con el claim `companyId`. El backend lo utiliza como contexto de tenant y no debe confiar en un `CompanyId` enviado por el cliente en el cuerpo de la solicitud.

- `TenantMiddleware` valida la identidad y el contexto de empresa.
- `OnionDbContext` aplica filtros globales por `CompanyId` a las entidades operativas.
- Los servicios y repositorios conservan el aislamiento en consultas, modificaciones y eliminaciones.
- En producción la aplicación no inicia si faltan la conexión PostgreSQL, `Jwt:Key` o `Internal:ApiKey`.
- Las claves JWT y API internas deben tener al menos 32 caracteres en producción.
- Los secretos se configuran mediante User Secrets, variables protegidas o un gestor como Azure Key Vault; nunca deben añadirse al repositorio.

## API y familias de endpoints

La especificación completa y los esquemas de request/response se generan en Swagger. En desarrollo se encuentra en `http://localhost:5160/swagger` cuando `Swagger:Enabled` está habilitado. Las rutas pueden incluir prefijos `/v1`, `/api` o aliases de compatibilidad según el controlador; **Swagger es la fuente de verdad para el contrato desplegado**.

| Módulo | Recursos principales | Operaciones representativas |
| --- | --- | --- |
| Salud y sistema | `/`, `/v1`, `/hc` | Estado de servicio y conectividad de base de datos |
| Autenticación | `/auth` | `register`, `login`, `refresh`, `revoke`, `me`, cambio de empresa y revocación de sesiones |
| Empresas y usuarios | `/companies`, `/users`, `/user-management` | Empresas, perfiles, invitaciones y administración de colaboradores |
| Catálogo | `/products`, `/categories`, `/product-types`, `/unit-of-measurement` | Alta, consulta, actualización y baja controlada |
| Clientes y proveedores | `/customers`, `/suppliers`, `/taxpayer` | Clientes por tenant, proveedores y datos fiscales |
| Ventas y cobros | `/sales`, `/payments`, `/account-receivable`, `/credits` | Ventas, pagos, créditos, saldos y cuentas por cobrar |
| Compras y documentos | `/purchase`, `/purchase-order-receipt`, `/quotations`, `/credit-notes`, `/returns` | Compras, cotizaciones, recepciones, devoluciones y notas de crédito |
| Inventario | `/inventory`, `/warehouses`, `/warehouse-movement` | Existencias, entradas, salidas, transferencias y movimientos |
| Caja y finanzas | `/cash-register`, `/cash-session`, `/cash-movement`, `/caja`, `/bank-reconciliation` | Turnos, arqueos, movimientos y conciliación bancaria |
| Agenda | `/agenda`, `/appointments` | Dashboard, calendario, disponibilidad, citas e historial de clientes |
| Reportes y operación | `/dashboard`, `/reports`, `/metrics`, `/dgii-reports` | Indicadores, reportes operativos y fiscales |
| Integraciones | `/webhooks`, `/internal`, `/um-proxy` | Webhooks firmados, operaciones internas e integración con servicios externos |

### Autenticación de una solicitud

```http
Authorization: Bearer <jwt>
Content-Type: application/json
Accept: application/json
```

Las respuestas de error incluyen, cuando corresponde, `requestId`, ruta, método, fecha y un código de error para que el frontend pueda correlacionar el problema con los logs. Consulta [docs/README_API.md](docs/README_API.md) para ejemplos de productos y formato de errores.

## Requisitos

- .NET 10 SDK.
- PostgreSQL 14+ accesible desde la API.
- Una cadena de conexión configurada fuera del repositorio.
- Opcional: Docker para ejecutar una imagen reproducible.
- Opcional: Node.js para los scripts auxiliares que generan o prueban flujos de integración.

## Configuración local

1. Copia `.env.example` y reemplaza los valores de desarrollo, o configura User Secrets:

```powershell
dotnet user-secrets --project .\crud-onion\crud-onion.csproj init
dotnet user-secrets --project .\crud-onion\crud-onion.csproj set "ConnectionStrings:OnionCrud" "Host=localhost;Port=5432;Database=cuadreenv;Username=postgres;Password=CHANGE_ME"
dotnet user-secrets --project .\crud-onion\crud-onion.csproj set "Jwt:Key" "CHANGE_ME_TO_A_RANDOM_VALUE_AT_LEAST_32_CHARACTERS"
dotnet user-secrets --project .\crud-onion\crud-onion.csproj set "Internal:ApiKey" "CHANGE_ME_TO_A_RANDOM_VALUE_AT_LEAST_32_CHARACTERS"
```

2. Restaura la solución y compila:

```powershell
dotnet restore .\crud-onion.slnx
dotnet build .\crud-onion.slnx
```

3. Aplica las migraciones a una base de datos de desarrollo:

```powershell
dotnet ef database update `
  --project .\DataAccess\Onion.DataAccess.csproj `
  --startup-project .\crud-onion\crud-onion.csproj `
  --context OnionDbContext
```

4. Inicia la API:

```powershell
dotnet run --project .\crud-onion\crud-onion.csproj
```

Comprueba `GET /`, `GET /v1` y `GET /hc`. No ejecutes migraciones contra producción desde una estación local sin respaldo, revisión y ventana de cambio.

## Pruebas y validación

```powershell
dotnet test .\crud-onion.slnx --no-restore
```

Las pruebas están separadas por responsabilidad: dominio, lógica de negocio, pruebas generales e integración HTTP. Los escenarios de integración pueden requerir PostgreSQL y configuración adicional; consulta los scripts de `scripts/` antes de ejecutarlos.

## Despliegue

### Publicación directa

```powershell
dotnet publish .\crud-onion\crud-onion.csproj -c Release -o .\publish --no-restore
```

### Docker

```powershell
docker build -t cuadrenv-api .
docker run --rm -p 8080:8080 --env-file .env cuadrenv-api
```

La imagen usa un build multi-stage con `mcr.microsoft.com/dotnet/sdk:10.0` y `mcr.microsoft.com/dotnet/aspnet:10.0`. En producción deben configurarse `ConnectionStrings__OnionCrud`, `Jwt__Key`, `Jwt__Issuer`, `Jwt__Audience`, `Internal__ApiKey`, `Cors__AllowedOrigins` y los servicios externos que se utilicen. Ver [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md) para el procedimiento completo y [heroku.yml](heroku.yml) para el despliegue en Heroku Container.

## Buenas prácticas aplicadas

- Mantener la lógica de negocio fuera de los controllers y utilizar servicios inyectados.
- Usar DTOs y validadores para proteger los contratos HTTP y evitar exponer entidades directamente.
- Ejecutar operaciones de inventario, caja y documentos financieros dentro de transacciones ACID.
- Mantener idempotencia en operaciones que puedan ser reintentadas por el frontend o por integraciones.
- No aceptar el tenant desde datos manipulables por el cliente; derivarlo de la identidad autenticada.
- Usar `requestId` y logs estructurados para diagnosticar fallos sin exponer secretos ni datos sensibles.
- Aplicar migraciones revisadas y controladas, nunca migraciones automáticas no auditadas en producción.
- Mantener CORS explícito, HTTPS en ambientes no locales y Swagger deshabilitado o protegido en producción.
- Ejecutar build y pruebas antes de publicar cambios.

## Documentación adicional

- [Arquitectura del backend](docs/backend-architecture.md)
- [Flujo técnico](docs/backend-flow.md)
- [Descripción integral del sistema](docs/DESCRIPCION_PROYECTO_CUADRE_ENV.md)
- [Estructura del repositorio](docs/ESTRUCTURA_REPOSITORIO.md)
- [Referencia rápida de la API](docs/README_API.md)
- [Módulos del sistema](docs/MANUAL_MODULOS_SISTEMA.md)
- [Integridad financiera](docs/financial-integrity.md)
- [Despliegue](docs/DEPLOYMENT.md)
- [Seguridad y reporte responsable](SECURITY.md)

## Contribución y seguridad

No publiques credenciales, tokens, cadenas de conexión, dumps con datos reales ni información de clientes. Para reportar una vulnerabilidad, sigue [SECURITY.md](SECURITY.md) y comparte la evidencia de forma privada.

Este repositorio es una muestra técnica pública. El código visible puede clonarse y copiarse técnicamente; la protección legal de uso y distribución depende de la licencia que el propietario decida adoptar.
