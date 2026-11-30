# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project state

WebhookInbox is an ASP.NET Core minimal API project on .NET 10 (`net10.0`, nullable and implicit usings on). The HTTP API lives in `WebhookInbox/Api/` and `Program.cs` only wires DI, the exception handler and `app.MapInboxEndpoints()`; the sample `/weatherforecast` endpoint no longer exists. The domain model of the inbox exists in `WebhookInbox/Domain/` (`InboxEvent` with its lifecycle `Received → Processing → Processed/Failed`, plus `Processing → Failed` by timeout through `MarkTimedOut`, its enums, `InvalidEventTransitionException` and `ProcessingNotTimedOutException`), covered by xUnit tests in `WebhookInbox.Tests/`. The persistence infrastructure lives in `WebhookInbox/Infrastructure/`: `AppDbContext` (EF Core on PostgreSQL, snake_case naming via `EFCore.NamingConventions`), the Fluent configuration of `InboxEvent` (table `inbox_events`, unique index on `event_id`, `xmin` as concurrency token) and the `InitialCreate` and `AddProcessingStartedAt` migrations. `AppDbContext` is registered in `Program.cs` with `AddDbContext`. The use cases live in `WebhookInbox/Application/`: `InboxEventService` (register, process, recover, get by `EventId`, list with paging), which depends on the `IInboxEventRepository` port (also in `Application/`), implemented by `EfInboxEventRepository` in `Infrastructure/`. `RegisterAsync` returns `RegisterResult(Event, Created)`: a duplicate `EventId` is not an exception outside the service. `Program.cs` registers `TimeProvider`, the repository, the processor (`NoOpInboxEventProcessor` for now) and the service in DI. The inbox endpoints are `POST /webhooks/{source}` (raw body, `X-Event-Id` and `X-Event-Type` headers, `202` for new and `200` for a duplicate `EventId`, decided from `RegisterResult.Created` without `try/catch`), `GET /inbox/events/{eventId}`, `GET /inbox/events?status=&page=&pageSize=` `POST /inbox/events/{eventId}/process` and `POST /inbox/events/{eventId}/recover` (moves an event stuck in `Processing` past the timeout to `Failed` with `LastError` `"Processing timed out"`, so it can be retried with `/process`; there is no background worker, find stuck events with `GET /inbox/events?status=Processing`). There is no authentication or signature verification yet, and the EF repository has not been exercised against a real PostgreSQL.

## Layout

- `WebhookInbox.slnx`: solution file in the new XML `.slnx` format (needs .NET 9.0.200+ SDK / VS 2022 17.13+).
- `WebhookInbox/`: the web project. `Program.cs` configures services and middleware; endpoints are not mapped inline there.
- `WebhookInbox/Api/`: HTTP layer (namespace `WebhookInbox.Api`). `InboxEndpoints.cs` has `MapInboxEndpoints` (groups `/webhooks` and `/inbox/events`; max lengths for `source`, `X-Event-Id` and `X-Event-Type` mirror `InboxEventConfiguration`, keep both in sync) and `GlobalExceptionHandler.cs` (`IExceptionHandler` that handles every exception, always returns `true` and writes ProblemDetails). It references `Application/` and `Domain/`, never `Infrastructure/` or EF Core. `EventStatus` is serialized as text in JSON and in `?status=`.
  `GlobalExceptionHandler` translation:

  | Exception | HTTP | Log |
  | --- | --- | --- |
  | `EventNotFoundException` | 404 | Warning |
  | `InvalidEventTransitionException`, `ConcurrencyConflictException`, `DuplicateEventException` (defensive) | 409 | Warning |
  | `ProcessingNotTimedOutException` | 409, title `Processing not timed out` | Warning |
  | `ArgumentException` (incl. `ArgumentOutOfRangeException`) | 400 | Warning |
  | Anything else | 500, title `An unexpected error occurred`, `detail` only in Development | Error with the exception |

  In `4xx`, `detail` is `exception.Message`.
- `WebhookInbox/Domain/`: domain layer, organized by type: `Entities/`, `Enums/` and `Exceptions/` (`DomainException`, `InvalidEventTransitionException`, `ProcessingNotTimedOutException`). `InboxEvent.ProcessingStartedAt` is set by `StartProcessing(startedAt)` and kept after the attempt ends; `MarkTimedOut(now, timeout)` moves `Processing → Failed` once `now - ProcessingStartedAt >= timeout` (a null start counts as expired) and does not change `AttemptCount`. Only the entity and its lifecycle rules live here. It must not reference `Application/`, `Infrastructure/`, ASP.NET Core or EF Core; time comes in as a parameter.
- `WebhookInbox/Application/`: use-case layer, organized by type: `Services/` (`InboxEventService` with `RegisterAsync`, `ProcessAsync`, `RecoverAsync`, `GetByEventIdAsync` and `ListAsync`), `Options/` (`ProcessingRecoveryOptions`, section `Inbox:Recovery`, `ProcessingTimeout` default `00:05:00`, set in `appsettings.json` and validated `> 0` on startup; a real processor must be idempotent, because recovering a slow-but-alive event can lead to a double execution), `Dtos/` (`InboxEventDto`, `PagedResult<T>`, `RegisterResult`), `Abstractions/` (`IInboxEventProcessor`, `IInboxEventRepository`) and `Exceptions/` (base `ApplicationLayerException` and `DuplicateEventException`, `ConcurrencyConflictException`, `EventNotFoundException`). It references `Domain/` but never `Infrastructure/`, ASP.NET Core or EF Core. Exceptions propagate out of the service except `DuplicateEventException` on register, which becomes `Created = false`; a processor failure is recorded as `Failed` instead of rethrown.
- `WebhookInbox/Infrastructure/`: persistence layer. Also holds `EfInboxEventRepository` (implements `IInboxEventRepository`; translates Postgres `23505` to `DuplicateEventException` and `DbUpdateConcurrencyException` to `ConcurrencyConflictException`, both from `Application/Exceptions/`) and `NoOpInboxEventProcessor`, the placeholder `IInboxEventProcessor`. `AppDbContext.cs`, `Configurations/` (one `IEntityTypeConfiguration<T>` per entity, picked up by `ApplyConfigurationsFromAssembly`) and `Migrations/` (generated by `dotnet ef`, do not edit by hand). The connection string is `ConnectionStrings:WebhookInbox` in `appsettings.Development.json`; override it with the `ConnectionStrings__WebhookInbox` env var.
- `WebhookInbox.Tests/`: xUnit test project referencing `WebhookInbox`. Domain tests are in `Domain/`. `InboxEventService` tests are in `Application/`, with an in-memory repository fake and a fake processor. `GlobalExceptionHandler` tests are in `Api/` (`DefaultHttpContext`, no `WebApplicationFactory`).
- Dependency rules: `Domain/` references nothing else. `Application/` references only `Domain/`. `Infrastructure/` references `Application/` and `Domain/`. `Api/` references `Application/` and `Domain/`.
- `WebhookInbox/WebhookInbox.http`: request samples for the VS/Rider HTTP client (`@WebhookInbox_HostAddress = http://localhost:5288`). Update it when you add endpoints.

## Commands

Run these from the repo root:

- Build: `dotnet build WebhookInbox.slnx`
- Run (HTTP, port 5288): `dotnet run --project WebhookInbox --launch-profile http`
- Run (HTTPS 7283 + HTTP 5288): `dotnet run --project WebhookInbox --launch-profile https`
- Format/lint: `dotnet format WebhookInbox.slnx`

Migrations (need PostgreSQL up with `docker compose up -d`; `dotnet-ef` is a global tool):

- Create a migration: `dotnet ef migrations add <Name> --project WebhookInbox --output-dir Infrastructure/Migrations`
- Apply migrations: `dotnet ef database update --project WebhookInbox`
- Migrations are applied by hand; the API does not run them on startup.
- Do not reorder `EventStatus` values: `status` is stored as an integer. Add new values at the end.
- If `POSTGRES_PORT` in `.env` is not `5432`, set `ConnectionStrings__WebhookInbox` with the matching `Port` before running `dotnet ef` or the API.

Run the tests with `dotnet test`. Run a single test with `dotnet test --filter "FullyQualifiedName~<Name>"`.

## Docker (PostgreSQL)

`docker-compose.yml` defines a single `postgres` service (`postgres:16-alpine`). Its database, user, password and host port are read from `.env` (copy it from `.env.example`; `.env` is git-ignored). The API is not containerized yet and still runs with `dotnet run`.

Run these from the repo root:

- First-time setup: `cp .env.example .env`
- Start PostgreSQL: `docker compose up -d`
- Stop it (data is kept in the `pgdata` volume): `docker compose down`
- Stop it and delete the data: `docker compose down -v`

Changing `POSTGRES_USER` or `POSTGRES_PASSWORD` has no effect on an already-initialized volume. Run `docker compose down -v` to reinitialize. To use another host port (e.g. if 5432 is taken), change `POSTGRES_PORT` in `.env` and recreate the container.

## Notes

- `app.UseHttpsRedirection()` is on. When you call the app over HTTP with the `http` profile, a redirect warning can show up in the logs. This is expected.
- Both launch profiles set `ASPNETCORE_ENVIRONMENT=Development`, so `appsettings.Development.json` applies when running locally.
