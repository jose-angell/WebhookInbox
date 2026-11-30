# SPEC 07 — Recuperación de eventos atascados en Processing

> **Estado:** implementado
> **Depende de:** SPEC 02, SPEC 03, SPEC 04, SPEC 05, SPEC 06
> **Fecha:** 2026-11-29
> **Objetivo:** Permitir pasar a `Failed`, mediante un endpoint manual, un evento que lleva en `Processing` más tiempo que un timeout configurable, para que pueda reintentarse con `/process`.

## Por qué existe esta spec

`InboxEventService.ProcessAsync` persiste `StartProcessing()` antes de llamar al procesador. Si el proceso cae, la petición se cancela (`OperationCanceledException` no se captura) o falla el `UpdateAsync` final, el evento queda en `Processing`. `StartProcessing` solo acepta `Received` o `Failed`, así que el evento no puede volver a moverse. Hoy tampoco se guarda cuándo empezó el intento, de modo que no hay forma de distinguir un intento en curso de uno colgado.

## Alcance

**Dentro:**

- Propiedad nueva `InboxEvent.ProcessingStartedAt` (`DateTimeOffset?`), fijada en `StartProcessing`.
- `StartProcessing` recibe la hora como parámetro: `StartProcessing(DateTimeOffset startedAt)`.
- Transición de dominio nueva `Processing → Failed` por timeout: `InboxEvent.MarkTimedOut(DateTimeOffset now, TimeSpan timeout)`.
- Excepción de dominio nueva `ProcessingNotTimedOutException : DomainException`.
- Migración `AddProcessingStartedAt` (columna `processing_started_at`, nullable).
- `ProcessingRecoveryOptions` en `Application/Options/`, sección `Inbox:Recovery`, con `ProcessingTimeout` por defecto `00:05:00`.
- `InboxEventService.RecoverAsync(eventId, ct)`.
- Endpoint `POST /inbox/events/{eventId}/recover`.
- `processingStartedAt` en `InboxEventDto` y en el JSON.
- Una fila nueva en la tabla de `GlobalExceptionHandler`: `ProcessingNotTimedOutException` → `409`.
- Tests de dominio, de servicio y del handler.
- Ejemplos en `WebhookInbox.http` y actualización de `CLAUDE.md`.

**Fuera de alcance (para specs futuras):**

- Worker en background (`BackgroundService`) que recupere atascados automáticamente.
- Recuperación en lote (`POST /inbox/events/recover` sin `eventId`).
- Parámetro `?force=true` para recuperar antes del timeout.
- Lease en `/process` (reprocesar directamente un `Processing` vencido).
- Cambios en `ProcessAsync` para marcar `Failed` al cancelar o capturar `OperationCanceledException`.
- Límite máximo de intentos o dead-letter.
- Backfill de `processing_started_at` para filas existentes.
- Autenticación de `/inbox/*`.

## Modelo de datos

```csharp
// WebhookInbox/Domain/Entities/InboxEvent.cs (cambios)
public DateTimeOffset? ProcessingStartedAt { get; private set; }

public void StartProcessing(DateTimeOffset startedAt);           // fija ProcessingStartedAt = startedAt
public void MarkTimedOut(DateTimeOffset now, TimeSpan timeout);  // Processing → Failed

// WebhookInbox/Domain/Exceptions/ProcessingNotTimedOutException.cs
public sealed class ProcessingNotTimedOutException(DateTimeOffset processingStartedAt, TimeSpan timeout)
    : DomainException($"Event has been processing since '{processingStartedAt:O}' and has not exceeded the timeout of '{timeout}'.");

// WebhookInbox/Application/Options/ProcessingRecoveryOptions.cs
public sealed class ProcessingRecoveryOptions
{
    public const string SectionName = "Inbox:Recovery";
    public TimeSpan ProcessingTimeout { get; set; } = TimeSpan.FromMinutes(5);
}

// WebhookInbox/Application/Dtos/InboxEventDto.cs: nuevo campo al final
DateTimeOffset? ProcessingStartedAt

// WebhookInbox/Application/Services/InboxEventService.cs
public sealed class InboxEventService(
    IInboxEventRepository repository, IInboxEventProcessor processor,
    TimeProvider timeProvider, IOptions<ProcessingRecoveryOptions> recoveryOptions)
{
    public Task<InboxEventDto> RecoverAsync(string eventId, CancellationToken ct);
}
```

```json
// WebhookInbox/appsettings.json
"Inbox": { "Recovery": { "ProcessingTimeout": "00:05:00" } }
```

Reglas de `MarkTimedOut(now, timeout)`:

1. Si `Status != Processing` → `InvalidEventTransitionException(Status, nameof(MarkTimedOut))`.
2. Si `ProcessingStartedAt` no es `null` y `now - ProcessingStartedAt < timeout` → `ProcessingNotTimedOutException`.
3. Si no → `Status = Failed`, `LastError = "Processing timed out"`. `AttemptCount` no cambia. `ProcessingStartedAt` se conserva.

`ProcessingStartedAt == null` en `Processing` (filas anteriores a la migración) cuenta como vencido.

Flujo de `RecoverAsync`:

1. `GetByEventIdAsync` → `EventNotFoundException` si no existe.
2. `MarkTimedOut(timeProvider.GetUtcNow(), options.ProcessingTimeout)`.
3. `UpdateAsync` (el token `xmin` detecta carreras → `ConcurrencyConflictException`).
4. Devuelve el DTO en `Failed`.

Contrato HTTP nuevo:

| Método y ruta | Éxito | Errores |
| --- | --- | --- |
| `POST /inbox/events/{eventId}/recover` | `200` + DTO en `Failed` | `404` si no existe. `409` si no está en `Processing`, si no ha vencido el timeout o si hay conflicto de concurrencia. |

Fila nueva en `GlobalExceptionHandler`:

| Excepción | HTTP | Log |
| --- | --- | --- |
| `ProcessingNotTimedOutException` | `409`, title `Processing not timed out` | `LogWarning` |

Convenciones:

- `ProcessingStartedAt` guarda el inicio del último intento. No se borra en `MarkProcessed`, `MarkFailed` ni `MarkTimedOut`.
- `ProcessAsync` pasa `timeProvider.GetUtcNow()` a `StartProcessing`. El resto de `ProcessAsync` no cambia.
- `ProcessingRecoveryOptions` se registra con `AddOptions<ProcessingRecoveryOptions>().BindConfiguration(SectionName).Validate(o => o.ProcessingTimeout > TimeSpan.Zero).ValidateOnStart()`.
- `Application/` usa `Microsoft.Extensions.Options`. No referencia ASP.NET Core.
- La columna es `processing_started_at` (`timestamp with time zone`, nullable) por la convención snake_case.
- `EventStatus` no cambia: no hay valor nuevo en el enum.

## Plan de implementación

1. Dominio: añadir `ProcessingStartedAt`, cambiar `StartProcessing(DateTimeOffset startedAt)` y actualizar sus llamadas en `InboxEventService.ProcessAsync` y en los tests. Añadir tests en `InboxEventTests`: `StartProcessing` fija `ProcessingStartedAt`, que se conserva tras `MarkProcessed` y `MarkFailed`. Verificar: `dotnet build` y `dotnet test` en verde.
2. Dominio: crear `ProcessingNotTimedOutException` e implementar `MarkTimedOut` según las reglas. Tests: vencido → `Failed` con `LastError` `"Processing timed out"` y el mismo `AttemptCount`; justo en el límite (`now - start == timeout`) → `Failed`; no vencido → `ProcessingNotTimedOutException`; `ProcessingStartedAt` null → `Failed`; estado `Received`/`Processed`/`Failed` → `InvalidEventTransitionException`. Un evento recuperado admite `StartProcessing` de nuevo. Verificar: `dotnet test` en verde.
3. Infraestructura: generar la migración con `dotnet ef migrations add AddProcessingStartedAt --project WebhookInbox --output-dir Infrastructure/Migrations` (sin cambios en `InboxEventConfiguration`, la columna sale por convención). Aplicarla con `dotnet ef database update --project WebhookInbox`. Verificar: `inbox_events` tiene `processing_started_at` nullable.
4. Application: crear `Application/Options/ProcessingRecoveryOptions.cs`. Añadir `ProcessingStartedAt` a `InboxEventDto`. Añadir el parámetro `IOptions<ProcessingRecoveryOptions>` al constructor e implementar `RecoverAsync`. Registrar las opciones en `Program.cs` y la sección en `appsettings.json`. Adaptar `InboxEventServiceTests` con `Options.Create(...)` y un `TimeProvider` controlable. Tests nuevos: inexistente → `EventNotFoundException`; vencido → `Failed` y un `UpdateAsync`; no vencido → `ProcessingNotTimedOutException` sin `UpdateAsync`; `ProcessAsync` fija `ProcessingStartedAt` con la hora del `TimeProvider`. Verificar: `dotnet test` en verde.
5. Api: añadir `POST /inbox/events/{eventId}/recover` en `InboxEndpoints` y la fila de `ProcessingNotTimedOutException` en `GlobalExceptionHandler`. Añadir el caso a `GlobalExceptionHandlerTests` (`409`). Verificar: build y tests en verde.
6. Añadir a `WebhookInbox.http` los ejemplos de `/recover`: éxito, `404` y `409`. Ejecutar `dotnet format WebhookInbox.slnx`. Actualizar `CLAUDE.md`: el ciclo de vida con `Processing → Failed` por timeout, `ProcessingStartedAt`, `Application/Options/`, el endpoint `/recover`, `Inbox:Recovery:ProcessingTimeout` y la fila nueva del handler.

## Criterios de aceptación

- [x] `dotnet build WebhookInbox.slnx` compila sin errores ni warnings nuevos.
- [x] `dotnet test` pasa todos los tests.
- [x] Existe `WebhookInbox/Domain/Exceptions/ProcessingNotTimedOutException.cs` y hereda de `DomainException`.
- [x] Existe `WebhookInbox/Application/Options/ProcessingRecoveryOptions.cs`.
- [x] Existe exactamente una migración nueva, `AddProcessingStartedAt`, en `Infrastructure/Migrations/`, y solo añade la columna nullable `processing_started_at`.
- [x] `EventStatus` sigue teniendo los mismos cuatro valores en el mismo orden.
- [x] Ningún archivo de `WebhookInbox/Application/` tiene `using` de `Microsoft.AspNetCore`, `Microsoft.EntityFrameworkCore` ni `WebhookInbox.Infrastructure`.
- [x] Un test verifica que `MarkTimedOut` sobre un `Processing` vencido deja `Failed`, `LastError` `"Processing timed out"` y el mismo `AttemptCount`.
- [x] Un test verifica que `MarkTimedOut` sobre un `Processing` no vencido lanza `ProcessingNotTimedOutException`.
- [x] Un test verifica que `MarkTimedOut` con `ProcessingStartedAt` null recupera el evento.
- [x] Un test verifica que `MarkTimedOut` fuera de `Processing` lanza `InvalidEventTransitionException`.
- [x] `GlobalExceptionHandlerTests` cubre `ProcessingNotTimedOutException` → `409`.
- [x] `appsettings.json` contiene `Inbox:Recovery:ProcessingTimeout` con `"00:05:00"`.
- [x] Con `ProcessingTimeout` a `"00:00:00"` la API no arranca (falla `ValidateOnStart`).
- [x] Con Postgres levantado, `POST /inbox/events/evt-1/process` devuelve un DTO con `processingStartedAt` no nulo.
- [x] Con un evento puesto en `Processing` a mano (`UPDATE inbox_events SET status = 1, processing_started_at = now() - interval '10 minutes'`), `POST /inbox/events/{eventId}/recover` devuelve `200` con `status` `"Failed"` y `lastError` `"Processing timed out"`.
- [x] Tras eso, `POST /inbox/events/{eventId}/process` devuelve `200` con `status` `"Processed"` y `attemptCount` incrementado.
- [x] Con `processing_started_at = now()` en `Processing`, `/recover` devuelve `409` ProblemDetails.
- [x] `/recover` sobre un evento `Processed` devuelve `409`.
- [x] `POST /inbox/events/no-existe/recover` devuelve `404`.
- [x] Los endpoints existentes devuelven los mismos códigos que en SPEC 05.
- [x] `WebhookInbox.http` contiene ejemplos de `/recover`.
- [x] `CLAUDE.md` documenta `/recover`, `ProcessingStartedAt`, `ProcessingRecoveryOptions` y la fila nueva del handler.

## Decisiones

- **Sí:** endpoint manual `POST /inbox/events/{eventId}/recover`. Elegido por el usuario: lo más simple y explícito.
- **No:** worker en background. Queda para otra spec. Hasta entonces los atascados se encuentran con `GET /inbox/events?status=Processing`.
- **No:** lease en `/process`. Mezcla dos operaciones y oculta que hubo un intento colgado.
- **Sí:** el evento recuperado pasa a `Failed` con `LastError` `"Processing timed out"`. Elegido por el usuario: conserva el historial y se reintenta con `/process` sin reglas nuevas.
- **No:** volver a `Received`. Pierde la traza del intento colgado.
- **Sí:** `AttemptCount` no cambia al recuperar. El intento ya se contó en `StartProcessing`.
- **Sí:** columna nueva `ProcessingStartedAt` con migración. Elegido por el usuario: es la única forma fiable de medir cuánto lleva en curso.
- **No:** usar `ReceivedAt`. Un evento antiguo reintentado ahora se recuperaría al instante.
- **Sí:** `409` si no ha vencido, con `ProcessingNotTimedOutException` de dominio. Elegido por el usuario: la regla del timeout pertenece al ciclo de vida de la entidad.
- **No:** `?force=true`. Aumenta el riesgo de doble procesado por error del operador.
- **Sí:** timeout en `appsettings.json` (`Inbox:Recovery:ProcessingTimeout`), 5 minutos por defecto, validado al arrancar. Elegido por el usuario.
- **No:** constante en el servicio. Habría que recompilar para cambiarlo.
- **Sí:** `ProcessingStartedAt` null en `Processing` cuenta como vencido. Elegido por el usuario: cubre las filas previas a la migración sin editarla a mano.
- **No:** backfill en la migración. Las migraciones generadas no se editan a mano.
- **Sí:** `processingStartedAt` expuesto en el DTO y conservado tras terminar. Elegido por el usuario: sirve para diagnosticar.
- **Sí:** `StartProcessing` recibe la hora como parámetro. El dominio no lee el reloj (regla de SPEC 02).
- **No:** cambiar `ProcessAsync` para marcar `Failed` al cancelar. Elegido por el usuario: la recuperación cubre también caídas del proceso, que ningún `catch` evita.

## Riesgos

| Riesgo | Mitigación |
| --- | --- |
| Se recupera un evento cuyo procesador sigue vivo pero es lento, y luego alguien lo reprocesa: doble ejecución | El timeout es configurable. Un procesador real debe ser idempotente. Se documenta en `CLAUDE.md`. |
| El procesador lento termina después de la recuperación y su `UpdateAsync` choca con `xmin` | `ConcurrencyConflictException` → `409` en `/process`. El evento queda en `Failed`, que es coherente. |
| `/recover` y el fin de un `/process` concurren | El token `xmin` hace que uno de los dos falle con `409`. No hay estado corrupto. |
| Las filas previas a la migración en `Processing` se recuperan sin esperar | Es lo que se busca: ya estaban atascadas. |
| Cambiar la firma de `StartProcessing` rompe tests existentes | El paso 1 los actualiza junto con el cambio. |
| Relojes distintos entre instancias de la API | Solo hay una instancia en local. Se usa `TimeProvider` en UTC. |

## Lo que **no** está en esta spec

- Worker automático de recuperación.
- Recuperación en lote.
- `?force=true`.
- Cambios en `ProcessAsync` ante cancelación.
- Límite de intentos o dead-letter.
- Autenticación de `/inbox/*`.

Cada una de esas, si llega, va en su propia spec.
