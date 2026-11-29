# SPEC 06 — Separación de capas y handler global de errores

> **Estado:** implementado
> **Depende de:** SPEC 02, SPEC 04, SPEC 05
> **Fecha:** 2026-11-28
> **Objetivo:** Sacar de `Domain/` todo lo relacionado con persistencia y casos de uso, y sustituir `DomainExceptionHandler` por un `GlobalExceptionHandler` único que traduzca cualquier excepción de la aplicación a ProblemDetails, sin cambiar el contrato HTTP de SPEC 05.

## Por qué existe esta spec

`Domain/` contiene hoy el contrato `IInboxEventRepository` y un servicio de dominio (`InboxEventRegistrar`) que consulta el repositorio. Además tiene excepciones que nacen de la persistencia o de los casos de uso (`DuplicateEventException`, `ConcurrencyConflictException`, `EventNotFoundException`). El dominio debe quedar con la entidad, sus enums y sus reglas de ciclo de vida.

El handler actual solo mapea cuatro excepciones. Lo demás cae en el `500` por defecto sin log propio. El endpoint de recepción usa `try/catch` para el duplicado.

## Alcance

**Dentro:**

- Mover `IInboxEventRepository` de `Domain/Repositories/` a `Application/Abstractions/` (namespace `WebhookInbox.Application.Abstractions`). Borrar `Domain/Repositories/`.
- Eliminar `Domain/Services/InboxEventRegistrar.cs` y la carpeta `Domain/Services/`. La comprobación de duplicado pasa a `InboxEventService.RegisterAsync`.
- Nueva carpeta `Application/Exceptions/` con la base `ApplicationLayerException` y, movidas desde `Domain/Exceptions/`: `DuplicateEventException`, `ConcurrencyConflictException`, `EventNotFoundException`.
- En `Domain/Exceptions/` quedan solo `DomainException` e `InvalidEventTransitionException`.
- `RegisterAsync` devuelve `RegisterResult(InboxEventDto Event, bool Created)`. Un duplicado deja de ser una excepción hacia fuera del servicio.
- `POST /webhooks/{source}` sin `try/catch`: `Created` → `202`, si no → `200`.
- Renombrar `Api/DomainExceptionHandler.cs` a `Api/GlobalExceptionHandler.cs`. Maneja todas las excepciones (devuelve siempre `true`), loguea y devuelve ProblemDetails.
- Tests: migrar los casos de `InboxEventRegistrarTests` a `InboxEventServiceTests`, mover el fake en memoria a `WebhookInbox.Tests/Application/` y añadir `WebhookInbox.Tests/Api/GlobalExceptionHandlerTests.cs`.
- Actualizar `CLAUDE.md` (project state y layout).

**Fuera de alcance (para specs futuras):**

- Mover las validaciones de headers, longitudes y `?status=` del endpoint al caso de uso. Siguen en `InboxEndpoints`.
- Una `ValidationException` de Application o `ValidationProblemDetails` con errores por campo.
- Cambios en el contrato HTTP (códigos, cuerpos, `Location`).
- Separar las capas en proyectos (`.csproj`) distintos.
- Tests de integración con `WebApplicationFactory` o Testcontainers.
- Migraciones o cambios en `Infrastructure/Configurations/`.
- Correlation id, OpenTelemetry o logging estructurado más allá de `ILogger`.

## Modelo de datos

No hay entidades, tablas ni migraciones nuevas. Cambian ubicaciones y un tipo de retorno.

```csharp
// WebhookInbox/Application/Abstractions/IInboxEventRepository.cs (movido, firma sin cambios)
namespace WebhookInbox.Application.Abstractions;
public interface IInboxEventRepository { /* ExistsAsync, AddAsync, GetByEventIdAsync, ListAsync, UpdateAsync */ }

// WebhookInbox/Application/Exceptions/ApplicationLayerException.cs
public abstract class ApplicationLayerException(string message) : Exception(message);

// WebhookInbox/Application/Exceptions/ (movidas, mismos mensajes y propiedad EventId)
public sealed class DuplicateEventException(string eventId) : ApplicationLayerException(...);
public sealed class ConcurrencyConflictException(string eventId) : ApplicationLayerException(...);
public sealed class EventNotFoundException(string eventId) : ApplicationLayerException(...);

// WebhookInbox/Application/Dtos/RegisterResult.cs
public sealed record RegisterResult(InboxEventDto Event, bool Created);

// WebhookInbox/Application/Services/InboxEventService.cs (constructor sin registrar)
public sealed class InboxEventService(IInboxEventRepository repository, IInboxEventProcessor processor, TimeProvider timeProvider)
{
    public Task<RegisterResult> RegisterAsync(string eventId, string source, string eventType, string payload, CancellationToken ct);
    // ProcessAsync, GetByEventIdAsync, ListAsync sin cambios de firma
}

// WebhookInbox/Api/GlobalExceptionHandler.cs
public sealed class GlobalExceptionHandler(
    IProblemDetailsService problemDetails, IHostEnvironment environment, ILogger<GlobalExceptionHandler> logger) : IExceptionHandler;
```

Flujo de `RegisterAsync`:

1. `InboxEvent.Receive(...)` valida argumentos (`ArgumentException` si son inválidos), igual que hoy.
2. Si `ExistsAsync(eventId)` → devuelve el existente con `Created = false`.
3. Si no, `AddAsync`. Si lanza `DuplicateEventException` (carrera, `23505`), el servicio la captura, carga el existente y devuelve `Created = false`.
4. Si todo va bien → `Created = true`.

Traducción en `GlobalExceptionHandler`:

| Excepción | HTTP | Log |
| --- | --- | --- |
| `EventNotFoundException` | `404` | `LogWarning` |
| `InvalidEventTransitionException` | `409` | `LogWarning` |
| `ConcurrencyConflictException` | `409` | `LogWarning` |
| `DuplicateEventException` (defensivo, no debería llegar) | `409` | `LogWarning` |
| `ArgumentException` (incluye `ArgumentOutOfRangeException`) | `400` | `LogWarning` |
| Cualquier otra | `500` | `LogError` con la excepción |

Convenciones:

- En `4xx`, `detail` = `exception.Message`, igual que hoy.
- En `500`, `title` = `"An unexpected error occurred"`. `detail` = `exception.Message` solo si `environment.IsDevelopment()`; en otro caso no se incluye.
- El handler devuelve siempre `true`.
- Reglas de dependencia: `Domain/` no referencia `Application/`, `Infrastructure/`, ASP.NET Core ni EF Core. `Application/` referencia solo `Domain/`. `Infrastructure/` referencia `Application/` y `Domain/`. `Api/` referencia `Application/` y `Domain/`.
- `EfInboxEventRepository` sigue traduciendo `23505` y `DbUpdateConcurrencyException`, ahora a las excepciones de `Application/Exceptions/`.

## Plan de implementación

1. Mover `IInboxEventRepository` a `Application/Abstractions/` y actualizar `using` en `InboxEventService`, `InboxEventRegistrar`, `EfInboxEventRepository`, `Program.cs` y el fake de tests. Borrar `Domain/Repositories/`. Verificar: `dotnet build` y `dotnet test` en verde.
2. Crear `Application/Exceptions/` con `ApplicationLayerException` y mover las tres excepciones. Actualizar `using` en servicio, repositorio, handler, endpoints y tests. Verificar: build y tests en verde.
3. Crear `RegisterResult`. Absorber la lógica de `InboxEventRegistrar` en `InboxEventService.RegisterAsync` según el flujo de arriba. Quitar el registrar del constructor y de DI. Borrar `Domain/Services/`. Ajustar el endpoint de recepción para usar `result.Created` sin `try/catch`. Verificar: build en verde.
4. Migrar tests: mover `InMemoryInboxEventRepository` a `WebhookInbox.Tests/Application/` (namespace `WebhookInbox.Tests.Application`). Llevar los casos de `InboxEventRegistrarTests` a `InboxEventServiceTests` (nuevo → `Created` true y un `Add`; duplicado → `Created` false, mismo `Id`, sin segundo `Add`; comparación exacta de `EventId`; argumentos inválidos → `ArgumentException` sin `Add`). Añadir un caso de carrera: el fake lanza `DuplicateEventException` en `AddAsync` y el servicio devuelve `Created` false. Borrar `InboxEventRegistrarTests.cs`. Verificar: `dotnet test` en verde.
5. Renombrar a `GlobalExceptionHandler` con la tabla, los logs y la regla de `500`. Registrar con `AddExceptionHandler<GlobalExceptionHandler>()`. Verificar: build en verde.
6. Crear `WebhookInbox.Tests/Api/GlobalExceptionHandlerTests.cs`. Usar `DefaultHttpContext` con `ServiceCollection().AddProblemDetails()` y `NullLogger`. Un caso por fila de la tabla (status code) y dos para `500`: con entorno `Development` incluye `detail`, con `Production` no. Verificar: `dotnet test` en verde.
7. Ejecutar `dotnet format WebhookInbox.slnx`. Actualizar `CLAUDE.md`: Domain sin `Repositories/` ni `Services/`, `Application/Exceptions/`, interfaz en `Application/Abstractions/`, `RegisterResult`, `GlobalExceptionHandler` y su tabla, reglas de dependencia.

## Criterios de aceptación

- [x] `dotnet build WebhookInbox.slnx` compila sin errores ni warnings nuevos.
- [x] `dotnet test` pasa todos los tests.
- [x] No existen `WebhookInbox/Domain/Repositories/` ni `WebhookInbox/Domain/Services/`.
- [x] `WebhookInbox/Domain/Exceptions/` contiene solo `DomainException.cs` e `InvalidEventTransitionException.cs`.
- [x] Existe `WebhookInbox/Application/Abstractions/IInboxEventRepository.cs`.
- [x] Existen en `WebhookInbox/Application/Exceptions/`: `ApplicationLayerException.cs`, `DuplicateEventException.cs`, `ConcurrencyConflictException.cs`, `EventNotFoundException.cs`.
- [x] Ningún archivo de `WebhookInbox/Domain/` tiene `using` de `WebhookInbox.Application`, `WebhookInbox.Infrastructure`, `Microsoft.AspNetCore` ni `Microsoft.EntityFrameworkCore`.
- [x] Ningún archivo de `WebhookInbox/Application/` tiene `using` de `WebhookInbox.Infrastructure`, `Microsoft.AspNetCore` ni `Microsoft.EntityFrameworkCore`.
- [x] No existe ningún tipo llamado `InboxEventRegistrar` ni `DomainExceptionHandler`.
- [x] `InboxEndpoints.cs` no contiene `try` ni `catch`.
- [x] `InboxEventService.RegisterAsync` devuelve `RegisterResult`.
- [x] Un test verifica que un `EventId` duplicado devuelve `Created` false con el mismo `Id` y sin segundo `AddAsync`.
- [x] Un test verifica que una `DuplicateEventException` lanzada por `AddAsync` devuelve `Created` false.
- [x] `GlobalExceptionHandlerTests` cubre `404`, `409` (tres excepciones), `400` y `500`.
- [x] Un test verifica que en `500` el `detail` aparece en `Development` y no en `Production`.
- [x] No hay migración nueva en `Infrastructure/Migrations/`.
- [x] Con Postgres levantado, los ejemplos de `WebhookInbox.http` devuelven los mismos códigos que en SPEC 05: nuevo `202`, duplicado `200`, header ausente `400`, inexistente `404`, segundo `/process` `409`.
- [x] `CLAUDE.md` refleja la nueva ubicación de la interfaz, las excepciones y el handler.

## Decisiones

- **Sí:** `IInboxEventRepository` en `Application/Abstractions/`. Elegido por el usuario: es un puerto del caso de uso y la implementación sigue en `Infrastructure/`.
- **No:** interfaz en `Infrastructure/`. Obligaría a `Application/` a referenciar `Infrastructure/`.
- **Sí:** la comprobación de duplicado vive en el caso de uso. Elegido por el usuario. Se elimina `InboxEventRegistrar`.
- **No:** mover `InboxEventRegistrar` a `Application/`. Dos clases para lo mismo.
- **Sí:** `DuplicateEventException`, `ConcurrencyConflictException` y `EventNotFoundException` en `Application/Exceptions/`. Nacen de persistencia o de casos de uso, no de reglas de la entidad.
- **Sí:** `InvalidEventTransitionException` se queda en `Domain/`. Es una regla del ciclo de vida de `InboxEvent`.
- **Sí:** base `ApplicationLayerException`. Evita confusión con `System.ApplicationException`.
- **Sí:** `RegisterResult(Event, Created)`. Elegido por el usuario: el endpoint no necesita `try/catch` y el duplicado deja de ser excepción.
- **No:** patrón Result genérico ni MediatR. Exceso para un solo caso.
- **Sí:** un único `GlobalExceptionHandler` que maneja todo, incluido el `500`. Elegido por el usuario.
- **Sí:** `detail` del `500` solo en Development. Elegido por el usuario: no filtrar detalles internos fuera de desarrollo.
- **Sí:** `LogWarning` para `4xx` y `LogError` para `500`. Elegido por el usuario.
- **Sí:** `DuplicateEventException` mapeada a `409` de forma defensiva, aunque el servicio ya no la deja salir.
- **Sí:** contrato HTTP idéntico al de SPEC 05. Elegido por el usuario.
- **No:** mover validaciones del endpoint al caso de uso. No elegido por el usuario; queda fuera.
- **Sí:** tests unitarios del handler con `DefaultHttpContext`. Elegido por el usuario. Sin `WebApplicationFactory`.

## Riesgos

| Riesgo | Mitigación |
| --- | --- |
| Logs duplicados: el middleware de excepciones también puede loguear | En .NET 10 el middleware no emite su log cuando un `IExceptionHandler` devuelve `true`. Se comprueba a mano en el paso 5 provocando un `500`. |
| Un `500` en Production pierde el mensaje para el cliente | Se loguea siempre con `LogError` y la excepción completa. |
| El test del handler necesita tipos de ASP.NET Core | El proyecto de tests referencia `WebhookInbox` (Web SDK) y el `FrameworkReference` se hereda. Si no, se añade `<FrameworkReference Include="Microsoft.AspNetCore.App" />` al `.csproj` de tests. |
| En la carrera de duplicado, el existente aún no se ve al recargarlo | Improbable: `23505` implica que la fila ya está confirmada. Si `GetByEventIdAsync` devuelve `null`, se lanza `EventNotFoundException` (`404`). |
| Al mover namespaces queda un `using` antiguo | Los criterios de aceptación revisan los `using` por carpeta. |

## Lo que **no** está en esta spec

- Validaciones movidas al caso de uso o `ValidationException`.
- Cambios en el contrato HTTP.
- Proyectos separados por capa.
- Tests de integración de endpoints.
- Migraciones nuevas.

Cada una de esas, si llega, va en su propia spec.
