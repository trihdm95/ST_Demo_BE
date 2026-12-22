# Commerce Backend

ASP.NET Core HTTP API and a background Worker for Meridian Studio. PostgreSQL owns the catalog, authentication accounts, inventory, orders, reservations and Outbox. The React frontend lives in a separate repository.

## Start the complete local demo

In Ubuntu WSL2, open `/mnt/d/ST_Demo/backend`. The frontend repository is at `/mnt/d/ST_Demo/frontend`.

```bash
docker compose -p st-commerce-demo -f compose.yaml -f ../frontend/compose.yaml up -d --wait postgres redis rabbitmq
docker compose -p st-commerce-demo -f compose.yaml -f ../frontend/compose.yaml build
docker compose -p st-commerce-demo -f compose.yaml -f ../frontend/compose.yaml run --rm --no-deps \
  -e DemoAccounts__Enabled=true -e DemoCatalog__Enabled=true api --initialize-database
docker compose -p st-commerce-demo -f compose.yaml -f ../frontend/compose.yaml up -d --wait api worker frontend
```

Open [storefront](http://localhost:5173), [backend readiness](http://localhost:8080/health/ready), [OpenAPI](http://localhost:8080/openapi/v1.json), or [RabbitMQ management](http://localhost:15672). The demo-only RabbitMQ credentials are `commerce` and the configured `RABBITMQ_PASSWORD`, which defaults to `commerce-rabbit-local`. API, frontend, database, Redis, AMQP and management ports are bound to loopback.

Use `admin / 123456` for Admin and `user1 / 123456`, `user2 / 123456`, or `user3 / 123456` for Customer. These are local demonstration credentials. The explicit initializer applies incremental EF migrations and optionally creates missing demo records in Development or Demo. Re-running it keeps existing account passwords and inventory adjustments. The demo includes normal stock, scarce stock, sold-out sizes, and a dedicated Flash Sale Linen Midi variant with 100 units on first seed. Bundled photo assets and uploaded WebP files live on the `product-images` volume.

Restart the application services after a code change.

```bash
docker compose -p st-commerce-demo -f compose.yaml -f ../frontend/compose.yaml up -d --no-deps --build api worker frontend
```

Run the initializer between build and restart when a migration is present. Internal service credentials come from the local environment. Keep tokens and production credentials out of the repository.

## Manual testing

1. As Admin, create a product and variant, upload a photo, and add stock. The inventory ETag protects against concurrent adjustments.
2. As Customer, browse the product, choose a variant and purchase. A duplicate request with the same logical key resolves to the same order. Realtime availability updates follow committed stock changes.
3. Open My orders. The default simulator succeeds after five seconds. Payment confirms the reservation, and shipping and confirmation are then recorded asynchronously.
4. For failure, recreate the Worker with `PAYMENT_MODE=Failure`. Buy a fresh order and check that payment fails and stock is released.
5. For expiry, recreate the Worker with `PAYMENT_MODE=Pending` and the API with `PURCHASE_RESERVATION_SECONDS=15`. Watch a new order expire and its stock return. Cancel another pending order before its deadline. Restore the default settings when finished.

| Local setting | Default and purpose |
| --- | --- |
| `JWT_SIGNING_KEY`, `JWT_ISSUER`, `JWT_AUDIENCE`, `JWT_EXPIRATION_MINUTES` | Development uses a per-process key if none is supplied. A restart invalidates those tokens. Outside the demo, supply a secret of at least 32 bytes. Token lifetime defaults to 60 minutes. |
| `FRONTEND_ORIGIN`, `VITE_API_BASE_URL` | `http://localhost:5173` and `http://localhost:8080`. Set the Vite origin when building the frontend. |
| `PURCHASE_RESERVATION_MINUTES`, `PURCHASE_RESERVATION_SECONDS` | 30 minutes by default. A positive seconds override makes local expiry demos shorter. |
| `PURCHASE_GATE_SECONDS`, `PURCHASE_ADMISSION_MODE` | 60-second Redis gate. `Postgres` admission is a Development/Demo benchmark setting. Normal Redis outage behavior returns `503` for new orders and serves committed replay. |
| `PAYMENT_MODE`, `PAYMENT_DELAY_SECONDS` | `Success`, `Failure`, `Pending`, or `Random`. Default delay is 5 seconds. |
| `IMAGE_MAX_BYTES`, `IMAGE_MAX_PIXELS`, `IMAGE_MAX_DIMENSION`, `IMAGE_QUALITY` | 10 MiB, 20 million pixels, 1200 pixels, and WebP quality 82. Local storage requires no cloud account. |

Liveness is at `/health/live`. Readiness returns Healthy with all dependencies, Degraded when Redis or RabbitMQ is unavailable, and `503` when PostgreSQL is unavailable. `/metrics` is Development-only. Use `docker compose logs api worker` for structured logs. Set `CONSOLE_TRACES=true` for local traces or `OTEL_EXPORTER_OTLP_ENDPOINT` for a configured receiver.

## Testing and design

Run the solution using the existing official SDK container. No native SDK is needed in WSL.

```bash
docker run --rm --network host \
  --mount "type=bind,src=$PWD,dst=/workspace" \
  --mount type=bind,src=/var/run/docker.sock,dst=/var/run/docker.sock \
  --mount type=volume,src=st-commerce-demo_nuget-cache,dst=/nuget \
  --env NUGET_PACKAGES=/nuget --env TESTCONTAINERS_HOST_OVERRIDE=127.0.0.1 \
  --workdir /workspace mcr.microsoft.com/dotnet/sdk:10.0 dotnet test Commerce.slnx
```

Run the [Postman collection](postman/commerce-auth.postman_collection.json) from start to finish. It signs in, creates dedicated catalog and stock records, and exercises purchase and order permissions. The running API serves the contract at [OpenAPI](http://localhost:8080/openapi/v1.json).

Demo photography uses images by [Artem Beliaikin](https://unsplash.com/photos/clothes-hanged-on-clothes-hanger-UdQt3FT6rxM), [micheile henderson](https://unsplash.com/photos/clothes-hanging-on-white-rack-FpPcoOAk5PI), [GlassesShop](https://unsplash.com/photos/a-man-in-a-white-shirt-and-tan-pants-standing-in-front-of-a-door-pqD3qIKXFVU), and [Thom Bradley](https://unsplash.com/photos/clothing-racks-with-neutral-toned-garments-mwa_nzFpnJw).
