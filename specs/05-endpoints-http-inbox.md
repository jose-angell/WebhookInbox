# SPEC 05 — Endpoints HTTP del inbox

> **Estado:** implementado
> **Depende de:** SPEC 03, SPEC 04
> **Fecha:** 2026-11-28
> **Objetivo:** Exponer `InboxEventService` por HTTP con un endpoint de recepción de webhooks en cuerpo crudo y endpoints para consultar, listar y procesar eventos, con errores de dominio traducidos a ProblemDetails.

## Alcance

**Dentro:**

- Carpeta `WebhookInbox/Api/` con `InboxEndpoints.cs` (método de extensión `MapInboxEndpoints`) y `DomainExceptionHandler.cs`.
- `POST /webhooks/{source}`: cuerpo crudo como `Payload`, `EventId` en el header `X-Event-Id`, `EventType` en `X-Event-Type`.
- `GET /inbox/events/{eventId}`: consulta por `EventId`.
- `GET /inbox/events?status=&page=&pageSize=`: listado paginado con filtro opcional por estado.
- `POST /inbox/events/{eventId}/process`: ejecuta `ProcessAsync` de forma síncrona.
- Recepción idempotente: un `EventId` ya registrado responde `200` con el evento existente.
- Validación en la recepción: headers obligatorios y longitudes máximas → `400`.
- `DomainExceptionHandler` (`IExceptionHandler`) + `AddProblemDetails()` para traducir excepciones a códigos HTTP.
- `EventStatus` como texto en JSON (`JsonStringEnumConverter`) y en `?status=`.
- Eliminar `GET /weatherforecast` y el record `WeatherForecast` de `Program.cs`.
- Actualizar `WebhookInbox/WebhookInbox.http` con ejemplos de todos los endpoints.
- Verificación manual contra Postgres real, que ejercita por primera vez `EfInboxEventRepository`.
- Actualización de `CLAUDE.md`.

**Fuera de alcance (para specs futuras):**

- Verificación de firmas (HMAC por emisor) y autenticación de `/inbox/*`.
- OpenAPI / Swagger.
- Tests automatizados de endpoints (`WebApplicationFactory`, Testcontainers).
- Procesado automático al recibir y worker en background.
- Nombres de headers configurables por emisor.
- Límite de tamaño del cuerpo distinto del de Kestrel por defecto.
- Contenerizar la API.

## Modelo de datos

Esta spec no introduce estructuras de datos nuevas ni migraciones. Reutiliza `InboxEventDto` y `PagedResult<T>` de SPEC 04 como cuerpos de respuesta.

```csharp
// WebhookInbox/Api/InboxEndpoints.cs
public static class InboxEndpoints
{
    public const string EventIdHeader = "X-Event-Id";
    public const string EventTypeHeader = "X-Event-Type";
    public static IEndpointRouteBuilder MapInboxEndpoints(this IEndpointRouteBuilder app);
}

// WebhookInbox/Api/DomainExceptionHandler.cs
public sealed class DomainExceptionHandler(IProblemDetailsService problemDetails) : IExceptionHandler { ... }
```

Contrato HTTP:

| Método y ruta | Éxito | Errores |
| --- | --- | --- |
| `POST /webhooks/{source}` | `202` + `Location: /inbox/events/{eventId}` + DTO si es nuevo. `200` + DTO existente si es duplicado. | `400` si falta `X-Event-Id` o `X-Event-Type`, o si excede longitud. |
| `GET /inbox/events/{eventId}` | `200` + DTO | `404` si no existe. |
| `GET /inbox/events` | `200` + `PagedResult<InboxEventDto>` | `400` si `status` es inválido o `page`/`pageSize` fuera de rango. |
| `POST /inbox/events/{eventId}/process` | `200` + DTO final (`Processed` o `Failed`) | `404` si no existe. `409` si el estado no permite procesar o hay conflicto de concurrencia. |

Traducción en `DomainExceptionHandler`:

| Excepción | HTTP |
| --- | --- |
| `EventNotFoundException` | `404` |
| `InvalidEventTransitionException` | `409` |
| `ConcurrencyConflictException` | `409` |
| `ArgumentException` (incluye `ArgumentOutOfRangeException`) | `400` |
| Cualquier otra | no la maneja; `500` ProblemDetails por defecto |

Convenciones:

- Namespace `WebhookInbox.Api`. `Api/` referencia `Application/` y `Domain/`, nunca `Infrastructure/`.
- Los endpoints se agrupan con `MapGroup("/webhooks")` y `MapGroup("/inbox/events")`. `Program.cs` solo llama a `app.MapInboxEndpoints()`.
- La recepción lee el cuerpo completo con `StreamReader` (UTF-8) y lo pasa tal cual como `Payload`. Se acepta cualquier `Content-Type`. Un cuerpo vacío se guarda como `""`.
- Longitudes máximas validadas en el endpoint, iguales a las de `InboxEventConfiguration`: `source` 100, `X-Event-Id` 200, `X-Event-Type` 200. Se definen como constantes en `InboxEndpoints`.
- Un header vacío o solo espacios cuenta como ausente.
- Duplicado: el endpoint captura `DuplicateEventException` de `RegisterAsync`, llama a `GetByEventIdAsync` y responde `200`. Cubre también la carrera entre dos peticiones simultáneas, porque el repositorio traduce `23505`.
- `Location` usa `Uri.EscapeDataString(eventId)`.
- `?status=` se recibe como `string?`. Se parsea con `Enum.TryParse` sin distinguir mayúsculas y se rechazan valores numéricos y no definidos con `400`. Ausente = sin filtro.
- `page` por defecto 1 y `pageSize` por defecto 20. Los rangos los valida el servicio (SPEC 04) y el handler los traduce a `400`.
- `/process` devuelve `200` también cuando el evento queda en `Failed`: es un resultado, no un error (SPEC 04).
- Los errores `400` de validación en el endpoint se devuelven con `TypedResults.Problem` (ProblemDetails), no con texto plano.
- `JsonStringEnumConverter` se registra con `ConfigureHttpJsonOptions`. La BD sigue guardando `status` como entero.
- `app.UseHttpsRedirection()` se mantiene.

## Plan de implementación

1. En `Program.cs`: borrar `/weatherforecast` y `WeatherForecast`; añadir `AddProblemDetails()`, `ConfigureHttpJsonOptions` con `JsonStringEnumConverter` y `app.UseExceptionHandler()`. Crear `Api/DomainExceptionHandler.cs` con la tabla de traducción y registrarlo con `AddExceptionHandler<DomainExceptionHandler>()`. Verificar: compila y `dotnet run --project WebhookInbox --launch-profile http` arranca sin errores de DI.
2. Crear `Api/InboxEndpoints.cs` con `MapInboxEndpoints` y `GET /inbox/events/{eventId}`. Llamarlo desde `Program.cs`. Verificar con Postgres levantado: un `EventId` inexistente devuelve `404` ProblemDetails.
3. Añadir `GET /inbox/events` con `status`, `page` y `pageSize`. Verificar: sin datos devuelve `200` con `items` vacío y `total` 0. `?status=foo` y `?pageSize=0` devuelven `400`.
4. Añadir `POST /webhooks/{source}` con validación de headers y longitudes, `202` + `Location` para nuevo y `200` para duplicado. Verificar a mano: nuevo, duplicado, header ausente y `source` de 101 caracteres.
5. Añadir `POST /inbox/events/{eventId}/process`. Verificar: un evento `Received` pasa a `Processed`. Un segundo `/process` devuelve `409`.
6. Reescribir `WebhookInbox/WebhookInbox.http` con ejemplos de los cuatro endpoints, incluidos duplicado y casos `400`/`404`/`409`.
7. Ejecutar `dotnet format WebhookInbox.slnx`. Actualizar `CLAUDE.md`: project state, carpeta `Api/` en el layout (los endpoints ya no van inline en `Program.cs`) y que `/weatherforecast` ya no existe.

## Criterios de aceptación

- [x] `dotnet build WebhookInbox.slnx` compila sin errores ni warnings nuevos.
- [x] `dotnet test` sigue pasando todos los tests existentes.
- [x] Existen `WebhookInbox/Api/InboxEndpoints.cs` y `WebhookInbox/Api/DomainExceptionHandler.cs`.
- [x] `Program.cs` no contiene `weatherforecast` ni `WeatherForecast` y llama a `app.MapInboxEndpoints()`.
- [x] Ningún archivo en `WebhookInbox/Api/` tiene `using` de `WebhookInbox.Infrastructure` ni de `Microsoft.EntityFrameworkCore`.
- [x] No hay migración nueva en `Infrastructure/Migrations/`.
- [x] Con Postgres levantado y migrado, `POST /webhooks/github` con `X-Event-Id: evt-1`, `X-Event-Type: push` y cuerpo `{"a":1}` devuelve `202`, `Location: /inbox/events/evt-1` y `status` `"Received"`.
- [x] La columna `payload` de esa fila en `inbox_events` es exactamente el cuerpo enviado.
- [x] Repetir la misma petición devuelve `200` con el mismo `id` y no crea otra fila.
- [x] `POST /webhooks/github` sin `X-Event-Id` devuelve `400` ProblemDetails.
- [x] `POST /webhooks/github` sin `X-Event-Type` devuelve `400` ProblemDetails.
- [x] `POST /webhooks/{source}` con `source` de 101 caracteres devuelve `400`.
- [x] `POST /webhooks/github` con `X-Event-Id` de 201 caracteres devuelve `400`.
- [x] `GET /inbox/events/evt-1` devuelve `200` con el DTO.
- [x] `GET /inbox/events/no-existe` devuelve `404` ProblemDetails.
- [x] `GET /inbox/events?status=received` devuelve solo eventos `Received` con `page` 1 y `pageSize` 20.
- [x] `GET /inbox/events?status=foo` y `GET /inbox/events?status=0` devuelven `400`.
- [x] `GET /inbox/events?pageSize=101` devuelve `400`.
- [x] `POST /inbox/events/evt-1/process` devuelve `200` con `status` `"Processed"` y `attemptCount` 1.
- [x] Repetir `POST /inbox/events/evt-1/process` devuelve `409` ProblemDetails.
- [x] `POST /inbox/events/no-existe/process` devuelve `404`.
- [x] `WebhookInbox.http` contiene ejemplos de los cuatro endpoints.
- [x] `CLAUDE.md` documenta la carpeta `Api/` y ya no menciona `/weatherforecast` como endpoint existente.

## Decisiones

- **Sí:** `POST /webhooks/{source}` con cuerpo crudo y metadatos en headers. Elegido por el usuario: es como envían los emisores y conserva el cuerpo exacto (SPEC 03).
- **No:** JSON envolvente `{eventId, source, eventType, payload}`. Altera el cuerpo del emisor.
- **Sí:** headers `X-Event-Id` y `X-Event-Type`, ambos obligatorios. Nombres genéricos y simples.
- **No:** headers configurables por emisor. Va en otra spec si llegan emisores concretos.
- **Sí:** duplicado → `200` con el evento existente. Los emisores reintentan y un `4xx` provoca más reintentos.
- **No:** `409` en duplicado.
- **Sí:** nuevo → `202 Accepted` con `Location`. El evento queda registrado, no procesado.
- **No:** `201 Created`.
- **Sí:** la recepción solo registra. Elegido por el usuario: respuesta rápida al emisor.
- **No:** procesar en la misma petición. Un procesador lento causaría timeouts y reintentos.
- **Sí:** `POST /inbox/events/{eventId}/process` síncrono y manual. Permite probar el ciclo completo sin worker.
- **Sí:** `/process` responde `200` también en `Failed`. Coherente con SPEC 04: un fallo es un resultado.
- **No:** `422` cuando el procesador falla.
- **Sí:** endpoints en `Api/InboxEndpoints.cs` con `MapInboxEndpoints`. Coherente con la organización por capas.
- **No:** endpoints inline en `Program.cs`.
- **Sí:** `IExceptionHandler` global + ProblemDetails. Un solo punto de traducción.
- **No:** `try/catch` en cada endpoint. Repetitivo. El duplicado es la única excepción capturada en el endpoint porque cambia la respuesta, no la convierte en error.
- **Sí:** `EventStatus` como texto en JSON y query. Desacopla a los clientes del orden del enum.
- **No:** enum como entero en la API.
- **Sí:** validar longitudes en el endpoint. Sin ello Postgres rechaza el `INSERT` con un `500` opaco.
- **Sí:** eliminar `/weatherforecast`. Ya no sirve como prueba de humo.
- **Sí:** verificación solo manual con `.http` contra Postgres. Elegido por el usuario.
- **No:** tests con `WebApplicationFactory` ni Testcontainers. Van en otra spec.
- **No:** autenticación, firmas ni OpenAPI en esta spec.

## Riesgos

| Riesgo | Mitigación |
| --- | --- |
| `EfInboxEventRepository` se ejecuta por primera vez contra Postgres y puede fallar | Los pasos 2–5 lo ejercitan contra Postgres real. Un fallo se corrige en el repositorio dentro de esta spec. |
| Sin tests automatizados, una regresión en los endpoints pasa inadvertida | Aceptado por el usuario. Los casos quedan en `WebhookInbox.http`. Los tests llegan en otra spec. |
| Las longitudes máximas están duplicadas entre `InboxEndpoints` e `InboxEventConfiguration` | Comentario en ambos lados. Si divergen, Postgres sigue rechazando con `500`. |
| Un `EventId` con `/` no se puede consultar con `GET /inbox/events/{eventId}` | Aceptado. `Location` se codifica igual. Se revisa si un emisor real lo necesita. |
| Un duplicado con distinto `source` devuelve `200` con el evento original | `EventId` es único global (SPEC 02). Aceptado. |
| `/inbox/*` queda sin autenticación | Solo desarrollo local. La autenticación va en otra spec antes de exponer la API. |
| Cuerpo leído como UTF-8: un payload binario se altera | Los webhooks son texto (JSON o form). Aceptado. |

## Lo que **no** está en esta spec

- Verificación de firmas y autenticación.
- OpenAPI / Swagger.
- Tests automatizados de endpoints.
- Procesado automático al recibir y worker en background.
- Headers configurables por emisor.
- Contenerizar la API.

Cada una de esas, si llega, va en su propia spec.
