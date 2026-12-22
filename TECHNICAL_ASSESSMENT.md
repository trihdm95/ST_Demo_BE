## 1. Approach

1. **Define the API contract.** Identify what admins can manage, what customers can see, who can access each endpoint, and how the API reports success and failure.
2. **Enforce rules in PostgreSQL.** Use migrations, foreign keys, unique indexes, and stock constraints. Add versions to resources that need conditional updates.
3. **Integrate one workflow at a time.** Connect the product editor, image upload, and stock adjustment before checking that the storefront displays the resulting data. Handle loading, empty results, errors, and session changes in the UI.
4. **Test failure cases.** Run integration tests against PostgreSQL and the supporting services, plus Postman/Newman and Playwright tests. Cover permissions, invalid input, concurrent edits, and stock contention.

## 2. Backend

### Technology stack and request flow

| Component | Technology and responsibility |
| --- | --- |
| HTTP API | ASP.NET Core 10 Minimal APIs. JWT Bearer authentication enforces the Admin and Customer roles. OpenAPI describes the endpoints and contracts. |
| Validation | ASP.NET Core binds requests to DTOs. `ProductWrite`, `CategoryWrite`, `VariantWrite`, and `CatalogRules` check fields, formats, and limits. |
| Persistence | EF Core, Npgsql, and PostgreSQL 17. PostgreSQL stores the catalog, inventory, orders, and outbox. |
| Images | SkiaSharp checks the file contents, decodes and resizes images, and encodes them as WebP. PostgreSQL stores the metadata and a volume stores the files. |
| Order processing | Redis Lua controls purchase admission by SKU. The worker reads the outbox, publishes to RabbitMQ, and updates simulated payment, shipping, and email statuses. |

~~~text
React -> fetch client -> Minimal API -> handler -> EF Core/Npgsql -> PostgreSQL
                                       |
                                       +-> SkiaSharp -> image volume

Purchase -> Redis admission -> PostgreSQL transaction -> HTTP response
                                |
                                +-> Outbox -> Worker <-> RabbitMQ
~~~

Catalog endpoints use `CommerceDbContext` directly. Stock adjustments and reservations go through `InventoryStore`. `PurchaseService` creates orders, and `OrderWorkflow` reads orders and applies state transitions.

### Database design

**PostgreSQL (SQL)** was selected because foreign keys, unique constraints, and transactions protect relationships and changes that must commit together. A document database can also store flexible attributes. PostgreSQL supports those attributes through JSONB while keeping the catalog relationships relational.

~~~mermaid
erDiagram
    CATEGORY ||--o{ PRODUCT : classifies
    PRODUCT ||--o{ PRODUCT_VARIANT : has
    PRODUCT ||--o{ PRODUCT_IMAGE : has
    PRODUCT_VARIANT ||--|| INVENTORY : tracks
~~~

| Table | Design and key fields |
| --- | --- |
| `categories` | Unique slug, name, and active status. |
| `products` | Category foreign key, name, description, active status, and version. `attributes` uses JSONB. |
| `product_variants` | Product foreign key, globally unique SKU, decimal price in USD, JSONB attributes, and version. |
| `product_images` | Product foreign key, display position, alt text, width, and height. |
| `inventory` | Variant primary key, `on_hand`, `reserved`, and version. The database enforces `0 ≤ reserved ≤ on_hand`. Available stock equals `on_hand - reserved`. |

A product can store `{"material":"Linen","occasion":"Daywear"}`, and a SKU can store `{"size":"S","color":"Navy"}`. Adding a field such as `care_instruction` requires no schema migration. The API accepts a JSON object of up to 4 KiB and 16 keys with scalar values. Offering a new attribute as a storefront filter requires changes to the API contract and UI. A GIN index supports JSONB filtering on `products.attributes`.

### API contract

All routes below are relative to `/api/v1`. Successful writes typically return `201` for creation, `200` for updates, and `204` for deactivation or deletion.

| Group | Route | Behavior |
| --- | --- | --- |
| Public categories | `GET /categories` | Returns active categories. |
| Product list and details | `GET /products`, `GET /products/{productId}` | The list supports name or SKU search, category and attribute filters, sorting, and pagination. Details include active variants and image metadata. |
| Admin categories | `GET, POST /admin/categories`, `GET, PUT, DELETE /admin/categories/{categoryId}` | Manages the slug and active status. A category with active products cannot be deactivated. |
| Admin products | `GET, POST /admin/products`, `GET, PUT, DELETE /admin/products/{productId}` | Manages product content, category, and active status. DELETE marks a product inactive and preserves its references. |
| Admin variants | `POST /admin/products/{productId}/variants`, `GET, PUT, DELETE /admin/products/{productId}/variants/{variantId}` | Validates the SKU and unit price. Creates the variant and its initial stock row in one transaction. |
| Admin images | `POST /admin/products/{productId}/images`, `PUT, DELETE /admin/products/{productId}/images/{imageId}` | Uploads an image through the multipart `file` field, updates alt text and display position, or deletes the image. |
| Inventory | `GET /products/{productId}/availability`, `POST /admin/inventory/{variantId}/adjustments` | Returns available stock by SKU. An admin adjustment includes a signed delta and the stock row's ETag. |

**Input handling.** The API validates bound request data, normalizes slugs and SKUs, and applies business rules. PostgreSQL enforces foreign keys, uniqueness, and quantity constraints during concurrent requests.

**Response handling.** Endpoints return DTOs described in OpenAPI. Public reads exclude inactive products and categories, omit inactive variants from product details, and omit write versions. Integration tests check response data and business errors. Problem Details describes validation, authorization, and conflict errors.

### Code flow example — Updating a product

~~~mermaid
sequenceDiagram
    participant UI as React ProductEditor
    participant API as ProductEndpoints
    participant DB as PostgreSQL
    UI->>API: GET /api/v1/admin/products/{id}
    API->>DB: Read product, variants, and images
    API-->>UI: 200 ProductResponse + ETag
    UI->>API: PUT /api/v1/admin/products/{id} + If-Match
    API->>DB: Read the current version for the If-Match check
    alt ETag matches and the update succeeds
        API->>DB: Check the category under FOR SHARE
        API->>DB: Update the product using the EF Core version check
        DB-->>API: Commit
        API-->>UI: 200 DTO + new ETag
        Note right of UI: Invalidate product list and detail queries
    else Version is stale
        API-->>UI: 412 version_conflict
        Note right of UI: Reload the product before editing again
    end
~~~

`ProductEndpoints.Update` validates `ProductWrite` and calls `CatalogHttp.CheckVersion`. `Product.Update` generates a new GUID version, and EF Core uses the previous version as a concurrency token when saving. The category check holds a shared lock within the transaction. A missing `If-Match` returns `428`. A concurrent write that makes the version stale returns `412`. Image edits use the product ETag, variant edits use the variant ETag, and stock adjustments use the stock row version.

### Performance and consistency

- **Catalog.** The API caps `pageSize`, uses the product ID as a sort tie-breaker, and reads the total count and page in one Repeatable Read snapshot. Public GETs use a weak ETag and a 15-second HTTP cache. Revalidation can return `304` if the representation is unchanged. The API still queries the database to determine the current representation.
- **Inventory.** Availability reads use `Cache-Control: no-store`. Adjustments and reservations lock the `inventory` row with `FOR UPDATE`. A purchase rechecks SKU eligibility, the admission generation, and available stock within the PostgreSQL transaction.
- **Concurrent purchases.** Redis Lua decrements a per-SKU admission budget to reduce contention on the database lock. PostgreSQL commits changes to `inventory`, `orders`, `order_items`, `inventory_reservations`, and `outbox_messages` together. Retrying the same purchase with the same customer and committed idempotency key returns the existing order. If Redis is unavailable, new requests can receive `503`. Committed orders can still be replayed from PostgreSQL.
- **After commit.** The worker publishes outbox messages using publisher confirms. The consumer uses `processed_messages` to prevent duplicate application. SignalR uses committed stock or order versions to deliver updates.

## 3. Frontend

### Technology stack and project structure

| Area | Technology or module |
| --- | --- |
| Runtime and build | React **19.3.1**, TypeScript **5.9.3**, and Vite **8.4.5**. Local development uses Node.js **22.12+**. |
| UI and routing | Material UI 9, responsive CSS, and React Router 7. Admin routes have a role guard, and the storefront is public. |
| State and forms | TanStack Query 5 manages server state. React state and Context hold interaction state and the session. React Hook Form and Zod validate the login, product, and variant forms. |
| API client | `src/api.ts` uses fetch and adds the Bearer token, ETag, or idempotency key as needed. It maps HTTP errors to `ApiError`. |
| Image upload | A native file input selects the image. An object URL provides the preview, and FormData sends the multipart upload. The backend validates the file contents. |
| Realtime | `src/realtime.ts` wraps SignalR for inventory and orders. The client polls as a fallback and refetches after reconnecting. |

~~~text
src/
  features/
    shop/      collection, filters, product detail, and SKU selection
    admin/     categories, products, SKUs, images, inventory, and orders
    auth/      sign-in
    orders/    order list and detail
  api.ts       DTOs, fetch wrapper, and error handling
  session.tsx  session and role guard
  realtime.ts  hub connection, subscription, and reconnection
~~~

### Layout and API integration

- **Storefront.** The collection uses a product grid and filters. Product detail uses two columns on desktop and stacks on mobile. Size buttons and color swatches appear when the attributes identify a unique SKU. A dropdown handles variants that cannot be identified by size and color alone.
- **Admin.** The admin area has dedicated navigation for products, categories, inventory, and orders. Editors and dialogs handle changes, and tables scroll within their own region on narrow screens. Editing and uploading use ETags to track the resource version.
- **Input and responses.** Forms validate input before sending it. The fetch wrapper sends JSON or FormData, checks the HTTP status, parses JSON, and reads Problem Details. TypeScript DTOs describe the expected responses. Runtime schemas are a possible improvement at important API boundaries.
- **Performance and errors.** React lazy-loads routes and list images. Search uses a 300 ms debounce, queries pass an AbortSignal to cancel stale requests, and successful mutations invalidate the relevant queries. The UI handles loading, empty results, connection errors, sold-out variants, and version conflicts. A `401` for the current token clears the session.

## 4. Verification and critical cases

| Scenario | Verified behavior |
| --- | --- |
| Invalid price or attributes, duplicate SKU | Invalid input returns `400`, and a duplicate SKU returns `409`. Migrations protect stored data with foreign keys and constraints. |
| Concurrent product or stock updates | A stale version returns `412`. Stock adjustments cannot reduce on-hand stock below the reserved quantity. |
| Authorization | A missing token returns `401` and an incorrect role returns `403`. A customer requesting another customer's order receives `404`. |
| Purchase contention and retry | In a run of 500 requests with 32 concurrent operations against 100 units of stock, 100 orders committed and 400 requests returned sold out. A matching retry with the same key returns the committed order. |
| Browser workflows | Browser tests cover an admin creating a product and variant and a customer buying and viewing an order. Responsive review covered six viewports from 390 to 1920 px wide. |

**Recorded local results.** The backend passed 77/77 unit tests and 108/108 integration tests. The frontend passed 2/2 Vitest tests and 2/2 Playwright tests. Newman ran 49 requests and passed 79/79 assertions. These results describe the tested demo environment and scenarios.

The Postman collection is in `postman/commerce-auth.postman_collection.json`.

## 5. Running with Docker

The application runs with Docker Compose as six containers in the `st-commerce-demo` project.

| Container | Purpose | Key environment variables |
| --- | --- | --- |
| `frontend` | Nginx serves the React app for customers and admins. | `VITE_API_BASE_URL` sets the API address at build time. `FRONTEND_PORT` sets the published frontend port. |
| `api` | ASP.NET Core serves sign-in, catalog, inventory, orders, and SignalR. | `API_PORT` sets the published API port. `FRONTEND_ORIGIN` configures CORS. `JWT_SIGNING_KEY`, `JWT_ISSUER`, `JWT_AUDIENCE`, and `JWT_EXPIRATION_MINUTES` configure JWTs. `CATALOG_MAX_PAGE_SIZE` and the `IMAGE_MAX_*` settings limit page size and image uploads. |
| `worker` | Reads the outbox, consumes messages, simulates payment, shipping, and email, and releases stock for expired orders. | `PAYMENT_MODE` chooses the simulated payment outcome. `PAYMENT_DELAY_SECONDS` sets the delay before the result. |
| `postgres` | Stores accounts, catalog data, inventory, orders, and the outbox. | `POSTGRES_PASSWORD` sets the database password. Compose provides `ConnectionStrings__Commerce` to the API and worker. |
| `redis` | Uses a per-SKU budget to control which purchase requests proceed. | Compose provides `Redis__ConnectionString` to the API and worker. `PURCHASE_ADMISSION_MODE` selects the API's admission mode. `PURCHASE_GATE_SECONDS` sets the Redis budget lifetime. |
| `rabbitmq` | Routes order events published from the outbox to the worker. | `RABBITMQ_PASSWORD` sets the broker password. Compose provides `RabbitMq__Host` for internal connections. |

## 6. Limitations

- Payment, shipping, and email are simulated.
- Images are stored on a local volume, and realtime updates run on a single API instance.
- The catalog uses offset pagination.
