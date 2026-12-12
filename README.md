# CuadreEnv API

API SaaS multiempresa para operaciones de ventas, inventario, caja, cuentas por cobrar, facturación fiscal y agenda.

## Tecnología

- .NET 10 y ASP.NET Core
- PostgreSQL con Entity Framework Core y Npgsql
- Onion Architecture
- JWT, Swagger, SignalR y health checks
- Pruebas unitarias, de negocio e integración

## Estructura

- `crud-onion/`: API, controladores, middleware y composición de dependencias.
- `Domain/`: entidades y reglas centrales del dominio.
- `BusinessLogic/`: casos de uso, DTOs, validadores y servicios.
- `DataAccess/`: DbContext, repositorios y migraciones PostgreSQL.
- `Onion.Common/`: contratos, excepciones y servicios compartidos.
- `tests/` y `Domain.Tests/`: pruebas automatizadas.
- `docs/`: arquitectura, despliegue y documentación funcional.

## Requisitos

- .NET 10 SDK
- PostgreSQL para ejecutar la API y las pruebas de integración
- Una cadena de conexión configurada fuera del repositorio

## Ejecución local

1. Configura secretos mediante User Secrets o variables de entorno. Consulta `.env.example` y `docs/DEPLOYMENT.md`.
2. Restaura y compila:

```powershell
dotnet restore .\crud-onion.slnx
dotnet build .\crud-onion.slnx
```

3. Ejecuta la API:

```powershell
dotnet run --project .\crud-onion\crud-onion.csproj
```

La documentación OpenAPI queda disponible en el entorno de desarrollo según la configuración local.

## Documentación

- [Arquitectura](docs/backend-architecture.md)
- [Despliegue](docs/DEPLOYMENT.md)
- [Descripción del sistema](docs/SISTEMA.md)
- [Descripción del repositorio](docs/REPOSITORIO.md)
- [Referencia de API](docs/README_API.md)
- [Seguridad](SECURITY.md)

## Nota sobre este repositorio público

Este repositorio es una muestra técnica para revisión profesional. El código visible en un repositorio público puede clonarse y copiarse; GitHub no ofrece un mecanismo para impedirlo. No se incluyen secretos, credenciales, bases de datos ni configuraciones privadas. Las condiciones legales de uso deben definirse mediante una licencia elegida por el propietario.
