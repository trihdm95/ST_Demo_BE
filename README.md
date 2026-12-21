# Commerce Backend

One .NET 10 commerce service with an HTTP API and a background worker. The API supports JWT authentication, catalog browsing and administration, PostgreSQL-backed inventory, and Customer purchases with Redis admission. The React application lives in a separate repository.

## Run locally

Open the existing Linux distribution with `wsl -d Ubuntu`. Run these commands from the backend directory in WSL. On the assessment machine the directory is `/mnt/d/ST_Demo/backend`.

```bash
docker compose -p st-commerce-demo config --quiet
docker compose -p st-commerce-demo up -d --wait postgres redis rabbitmq
docker compose -p st-commerce-demo build api worker
docker compose -p st-commerce-demo run --rm --no-deps -e DemoAccounts__Enabled=true -e DemoCatalog__Enabled=true api --initialize-database
docker compose -p st-commerce-demo up -d api worker
docker compose -p st-commerce-demo ps
curl --fail http://127.0.0.1:8080/health/live
curl --fail http://127.0.0.1:8080/health/ready
curl --fail http://127.0.0.1:8080/metrics
```

Start dependencies alone with `docker compose -p st-commerce-demo up -d postgres redis rabbitmq`. Compose binds API `8080`, PostgreSQL `15432`, Redis `16379`, and RabbitMQ `15673` to loopback. Copy `.env.example` to `.env` to override ports and development settings. The Compose file provisions a dedicated network and persistent named data volumes.

`/health/live` checks the API process. `/health/ready` is `Healthy` when all dependencies respond, reports `Degraded` with HTTP `200` when Redis or RabbitMQ is unavailable, and returns HTTP `503` when PostgreSQL is unavailable. `/metrics` is Development-only. View structured JSON via `docker compose -p st-commerce-demo logs api worker`. Set `CONSOLE_TRACES=true` and recreate the API container to inspect local traces. Set `OTEL_EXPORTER_OTLP_ENDPOINT` to enable OTLP if a receiver is available. Keep console tracing disabled during benchmarks.

Applications read `ConnectionStrings__Commerce`, `Redis__ConnectionString`, and `RabbitMq__Host`, `RabbitMq__Port`, `RabbitMq__Username`, and `RabbitMq__Password`. Compose configures these for its private network. To run the API with an installed SDK against the Compose dependencies, use `ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/Commerce.Api -- --urls http://127.0.0.1:8080`. Override the app settings with environment variables if you change service ports or credentials.

## Authentication and database initialization

`api --initialize-database` is a one-shot command. It applies incremental EF Core migrations and optionally seeds demo accounts and catalog rows. Run it without the two seed flags to apply migrations alone. API and Worker startup do not run migrations. Demo seeds only insert missing rows and retain existing passwords and catalog edits.

Demo seeding requires `Development` or `Demo` and explicit `DemoAccounts__Enabled=true`. The local demonstration accounts are `admin` (Admin) and `user1`, `user2`, `user3` (Customer). Each starts with the local password `123456`. Passwords are hashed before insertion.

Import the [Postman collection](postman/commerce-auth.postman_collection.json) and run it in order. It stores Admin and Customer tokens separately. The catalog folder uses unique per-run IDs and slugs, retrieves versions, and deactivates its own records. For a quick local auth check with `curl` and `jq` installed, capture a token without printing it and use it to fetch the current account.

```bash
token=$(curl -fsS http://127.0.0.1:8080/api/v1/auth/login \
  -H 'Content-Type: application/json' \
  -d '{"username":"admin","password":"123456"}' | jq -er .accessToken)
curl -fsS http://127.0.0.1:8080/api/v1/auth/me -H "Authorization: Bearer $token"
unset token
```

| API setting | Compose `.env` setting | Purpose |
| --- | --- | --- |
| `Jwt__SigningKey` | `JWT_SIGNING_KEY` | Supply a random secret of at least 32 bytes. A blank value in Development or Demo generates a per-process key, so local tokens expire on restart. Other environments require an explicit key. |
| `Jwt__Issuer`, `Jwt__Audience`, `Jwt__ExpirationMinutes` | `JWT_ISSUER`, `JWT_AUDIENCE`, `JWT_EXPIRATION_MINUTES` | Defaults are `commerce-api`, `commerce-client`, and 60 minutes. |
| `LoginRateLimit__PermitLimit`, `LoginRateLimit__WindowSeconds` | `LOGIN_PERMIT_LIMIT`, `LOGIN_WINDOW_SECONDS` | Default 20 login requests per client IP per 60 seconds. The in-memory rate limit is instance-local. Globally enforced limits across replicas require shared infrastructure. |

Use a secret store outside local development. The API issues short-lived access tokens and has no refresh or session revocation flow. The Admin and Customer policies enforce the signed role. `/auth/me` also checks that the subject account still exists and is active.

## Product catalog

With `DemoCatalog__Enabled=true` in Development or Demo, initialization seeds Dresses, Tops, Trousers, and Accessories with sample fashion products and variants. Browse `/api/v1/categories` and `/api/v1/products?material=Linen&sort=priceAsc&pageSize=10` anonymously. Admin routes under `/api/v1/admin` require the Admin token. Send the resource's ETag in `If-Match` for changes. Use `/openapi/v1.json` or the collection for request bodies and response examples.

`CATALOG_MAX_PAGE_SIZE` in Compose sets the `Catalog__MaxPageSize` setting, defaulting to 100. Public responses can be reused for 15 seconds and then revalidated with `If-None-Match`. Successful administrative reads use `Cache-Control: no-store`. Catalog queries work through PostgreSQL and do not depend on Redis.

## Inventory

The same initialization command applies the inventory migration and, with `DemoCatalog__Enabled=true`, seeds sample inventory once. The Harbor Linen Midi Navy/S variant starts with 100 units. The seed also includes low-stock and sold-out examples. Existing administrator changes are preserved on rerun. New variants made through the API start with zero stock.

Use `GET /api/v1/admin/inventory/{variantId}` as Admin to read the quantities and inventory ETag. Send that ETag as `If-Match` with a signed `delta` to `POST /api/v1/admin/inventory/{variantId}/adjustments`. Public `/api/v1/products/{productId}/availability` reads available quantity and the stock version directly from PostgreSQL. The collection exercises this on a newly created variant. Reserve, release, and confirm are covered in PostgreSQL tests and have no public mutation routes.

## Purchases

Sign in as a Customer, browse an active variant, and send `POST /api/v1/orders` with its ID, quantity, and a unique `Idempotency-Key`. Reuse that key when retrying the same purchase. A new purchase returns `201`, a committed replay returns `200`, and insufficient stock or a conflicting payload returns `409`.

The initializer applies incremental schema migrations. The API commits the price snapshot, inventory reservation, order and payment Outbox record in one PostgreSQL transaction. The Worker refreshes Redis admission gates. The collection signs in as a Customer and uses fresh, dedicated stock on each run. A successful run leaves one `PendingPayment` verification order with two reserved units. This version records payment requests and reservation deadlines for downstream processing.

| Host setting | Compose `.env` setting | Default |
| --- | --- | --- |
| API `Purchase__ReservationMinutes` | `PURCHASE_RESERVATION_MINUTES` | 30 minutes, within 1–1440 |
| API and Worker `Purchase__GateSeconds` | `PURCHASE_GATE_SECONDS` | 60 seconds, within 1–300 |

Development metrics include `commerce.purchase.attempts`, `commerce.purchase.committed`, `commerce.purchase.rollbacks`, and Redis admission and recovery outcomes. Purchase attempts report replay and conflict using bounded outcome tags. Optional console or OTLP traces include `purchase.execute` and `purchase.admission.refresh`. Redis outages pause new purchases and leave PostgreSQL-backed catalog reads available.

## Test with the WSL Docker socket

Run unit tests with `dotnet test tests/Commerce.UnitTests` on a machine with the .NET 10 SDK. Integration tests use real PostgreSQL, Redis, and RabbitMQ containers with ephemeral loopback ports. Where WSL has no SDK installed, run all tests in the official SDK container from the backend directory.

```bash
docker run --rm --name st-commerce-demo-test-runner --network host \
  --mount "type=bind,src=$PWD,dst=/workspace" \
  --mount type=bind,src=/var/run/docker.sock,dst=/var/run/docker.sock \
  --mount type=volume,src=st-commerce-demo_nuget-cache,dst=/nuget \
  --env NUGET_PACKAGES=/nuget --env TESTCONTAINERS_HOST_OVERRIDE=127.0.0.1 \
  --workdir /workspace mcr.microsoft.com/dotnet/sdk:10.0 dotnet test Commerce.slnx
```

The runner uses the existing Docker socket. Testcontainers disposes its dependency containers and keeps them separate from the Compose stack.
