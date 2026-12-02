# Laraue.Apps.Billing

Billing service shared across the Laraue.* apps (currently `Laraue Boards` and
`Laraue Markdown Translator`): tariffs, currency-aware pricing, subscriptions and token balances
live here instead of being duplicated per app.

## App structure

### Laraue.Apps.Billing.DataAccess
EF Core `DatabaseContext`, entity models, migrations, and the static reference data (tariffs,
currency rates, services, token packs, storage add-ons) seeded via `HasData`.

### Laraue.Apps.Billing.Internal.Contracts
The gRPC contract other apps call directly: `subscription.proto`
(`SubscriptionService.GetActivePersonalSubscription`/`GetActiveOrganizationSubscription`) plus its
generated client/server stubs, served by `InternalApiHost`/`InternalApiServices`. `ITokenService`
is still a plain C# sketch, not yet a proto contract or implemented anywhere - see
[AGENTS.md](AGENTS.md).

Published to NuGet.org as `Laraue.Apps.Billing.Internal.Contracts` on every push, from any branch
(see `.github/workflows/nuget-publish.yml`) - `main` publishes the real version, any other branch
publishes a `-alpha.<run number>` prerelease so another service can integrate against an
in-progress contract change before it merges.

### Laraue.Apps.Billing.Services
Business logic shared across hosts (not tied to any one of them), e.g. `SubscriptionService` (active
subscription lookup and provisioning, keyed by service + user/organization), `TokenService`,
`CorePaymentService` and `PriceCalculator` (currency conversion and rounding). Core services need a
transaction started by the host and hold no reads that only feed a host's response.

### Laraue.Apps.Billing.WebApiServices
The public web host's services: the reads behind its endpoints (`TariffService`, `TokenPackService`: queries,
pricing in the payment currency, response DTOs) and `PaymentsService`.

### Laraue.Apps.Billing.WebApiHost
The public ASP.NET web host: `Program.cs`, DI wiring, and its own `Controllers/TariffsController`.

### Laraue.Apps.Billing.InternalApiServices
The gRPC-facing implementation of `Internal.Contracts` (`SubscriptionGrpcService`), mapping between
the wire contract and `Laraue.Apps.Billing.Services`. Kept separate from `InternalApiHost` so the
host project stays bootstrap-only.

### Laraue.Apps.Billing.InternalApiHost
The internal gRPC host: `Program.cs` only (Kestrel, DI, OpenTelemetry wiring, migrations on
startup) - no service implementations of its own. Listens on plain HTTP/2 (h2c, no TLS), since
this is trusted service-to-service traffic, not public-facing.

## Local run

1. Have Postgres running locally and reachable with the credentials in
   `src/Laraue.Apps.Billing.WebApiHost/appsettings.json`'s `ConnectionStrings:Postgre` (defaults to
   `User ID=postgres;Password=postgres;Host=localhost;Port=5432`, database `billing`).
2. Run the API:
   ```
   dotnet run --project src/Laraue.Apps.Billing.WebApiHost
   ```
   Migrations apply automatically on startup - no separate `dotnet ef database update` step.
3. The API listens on `http://localhost:5262` by default (see `Properties/launchSettings.json`).
   In `Development`, Scalar API docs are available under `/scalar`.

### Example request
```
GET http://localhost:5262/api/tariffs?serviceId=LaraueBoards&currencyCode=USD
```
`serviceId` is `LaraueBoards` or `MarkdownTranslator`; `currencyCode` can only be `USD` (the currency Paddle, the
only payment provider, charges in; it is also the default). Both are validated - an unknown service or a currency no
provider charges in returns `400 Bad Request`.

## Running tests

`tests/Laraue.Apps.Billing.IntegrationTests` needs its own Postgres database, separate from the dev
one - see that project's `appsettings.json` (`billing_tests`). Migrations run automatically when the
test host starts, same as the real API.
```
dotnet test tests/Laraue.Apps.Billing.IntegrationTests
```

## Pricing model

Prices are stored once, in USD cents, on `Tariff`/`TokenPack`. Every other currency is a
`CurrencyRate` row (`RateToUsd`, `RoundingStep`, `RoundingMode`) used to convert and round the USD
price on read - there's no per-currency price column to keep in sync. See
[AGENTS.md](AGENTS.md#pricingcurrency-conversion) for the conversion/rounding details.

## Payments

Payments go through [Paddle](https://www.paddle.com/) (Merchant of Record, USD). A service starts a payment over gRPC
(`payment.proto`), naming the tariff or token pack; Billing prices it itself, stores a pending `Payment`, creates a
Paddle transaction and returns its checkout address (the default payment link, a page with Paddle.js). Paddle calls
Billing back with signed webhooks on `/api/payments/paddle/notify`, the only proof of payment: the first payment
activates the plan and links it to the Paddle subscription, which then renews it by itself until it is cancelled.
Both hosts need `Payments:Paddle` (sandbox ids are checked in; the API key, client token and webhook secret come from
the deployment, or locally from the git-ignored `appsettings.Development.json`).

Production sets `Payments:Paddle:ValidateBoardsCatalogOnly` to limit startup price validation to
the Boards catalog. Once every active paid tariff, storage add-on and token pack across all services
has a live Paddle price mapped, including the Markdown Translator tariffs, remove
`Payments__Paddle__ValidateBoardsCatalogOnly=true` from the Infra file `common/env/paddle.env`.
Billing will then validate the full paid catalog at startup.

Tariffs (`GET /api/tariffs`) and token packs (`GET /api/token-packs`) are offered, and checkouts routed, only in
currencies a registered provider can charge in. How the
callbacks are handled, why there is one generic callback controller and not one per provider, and what adding
a provider or a product takes: see [AGENTS.md](AGENTS.md#payments).

### What can happen, and what Billing does

"Boards" below is any product calling Billing over gRPC; "Paddle" is the Paddle API and its webhooks.

Rules every Paddle webhook follows, whatever the case:

- **Verified first.** A wrong or missing `Paddle-Signature`, or one older than 5 seconds, gets `400` and changes
  nothing. Paddle retries with a fresh signature.
- **Applied once.** Each event is recorded in `payment_provider_events` by its event id. A repeated delivery is
  answered `200` without being applied again. A payment, renewal or charge is also matched by Paddle's transaction id,
  so the same charge reported in two events is applied once.
- **Recorded even when ignored.** An event Billing does not act on (e.g. `customer.created`, a pending refund) is
  stored as `NotHandled` and answered `200`.
- **Refused when wrong.** An event whose items don't match what our payment or plan is for gets `400`, is not recorded,
  and Paddle keeps retrying it, so it shows up in the `amount_mismatch` metric instead of granting the wrong thing.

#### 1. A customer buys a plan

The plan becomes active when the payment's webhook arrives, never when the customer comes back from the checkout.
The Paddle subscription created by the payment is linked to our plan, so its later events find it.

```mermaid
sequenceDiagram
    actor Customer
    participant Boards
    participant Billing
    participant Paddle

    Customer->>Boards: Buy Plus
    Boards->>Billing: CreatePersonalCheckout(Plus, USD)
    Note over Billing: refused if a plan already renews by itself<br/>(change the plan instead, see 5 and 6)
    Billing->>Billing: Payment Pending (price from our tariffs)
    Billing->>Paddle: POST /transactions (price ids, custom_data: our ids)
    Paddle-->>Billing: transaction + checkout.url (/pay?_ptxn=...)
    Billing-->>Boards: checkout url
    Boards-->>Customer: redirect to /pay (Paddle.js)
    Customer->>Paddle: pays
    Paddle->>Billing: transaction.completed (origin api, subscription, customer)
    Billing->>Billing: items match the payment? (else 400)
    Billing->>Billing: Payment Paid, plan active for a month,<br/>month's tokens granted, plan linked to the subscription,<br/>AutoRenews on, Paddle customer remembered
    Paddle->>Billing: subscription.created (names the transaction)
    Note over Billing: already linked: recorded. Had it come first, it<br/>waits and the payment's notification links them
```

#### 2. Paddle renews the plan

Paddle charges every month by itself. Billing never starts a renewal; it only extends the plan when Paddle reports one.
The new month's tokens come when the month starts (see 10), not when the money arrives.

```mermaid
sequenceDiagram
    participant Paddle
    participant Billing

    Paddle->>Paddle: charges the card at the period end
    Paddle->>Billing: transaction.completed (origin subscription_recurring)
    Billing->>Billing: find our plan by the Paddle subscription id<br/>(unknown subscription: NotHandled + warning)
    Billing->>Billing: items match the plan, or its scheduled downgrade? (else 400)
    Billing->>Billing: Payment Paid at our list price,<br/>plan paid until Paddle's period end,<br/>a scheduled downgrade switches the plan now
    Paddle->>Billing: subscription.updated (new period)
    Note over Billing: still renews: recorded
```

#### 3. A renewal fails (card declined)

Billing does nothing special: the plan lapses on its own date and the entity is back on Free. Paddle keeps retrying the
card; if a retry succeeds later, that renewal brings the plan back.

```mermaid
sequenceDiagram
    participant Paddle
    participant Billing

    Paddle->>Billing: subscription.past_due
    Note over Billing: AutoRenews stays on (Paddle is retrying)
    Note over Billing: period end passes: the next read provisions Free
    Paddle->>Paddle: a retry succeeds days later
    Paddle->>Billing: transaction.completed (origin subscription_recurring)
    Billing->>Billing: the lapsed plan is active again until Paddle's period end,<br/>the Free plan is cancelled (its free allowance carried over),<br/>the next read grants the month's tokens
```

#### 4. The customer cancels (or resumes) in the Paddle portal

Boards asks Billing for the portal link (`GetPersonalManagementUrl`); the customer manages the subscription there.
A cancellation stops the renewal, and the plan runs to the end of what was paid for.

```mermaid
sequenceDiagram
    actor Customer
    participant Boards
    participant Billing
    participant Paddle

    Customer->>Boards: Manage subscription
    Boards->>Billing: GetPersonalManagementUrl
    Billing->>Paddle: POST /customers/{id}/portal-sessions
    Billing-->>Boards: portal link (a credential, never logged)
    Customer->>Paddle: cancels in the portal
    Paddle->>Billing: subscription.updated (scheduled_change: cancel)
    Billing->>Billing: AutoRenews off (plan unchanged until its period end)
    Note over Billing: period end passes: the plan lapses to Free
    Paddle->>Billing: subscription.canceled
    Note over Billing: AutoRenews already off: recorded
    Note over Customer,Billing: Resumed before the end instead: subscription.updated without<br/>a scheduled cancel turns AutoRenews back on. An event older than the last<br/>applied one is ignored, so a late delivery can't undo a newer state.
```

#### 5. The customer upgrades (higher monthly price)

Upgrades apply now. Boards can preview first (`PreviewPersonalSubscriptionChange`): same rules, nothing applied.

```mermaid
sequenceDiagram
    actor Customer
    participant Boards
    participant Billing
    participant Paddle

    Customer->>Boards: Plus → Plus + 10 GB
    Boards->>Billing: ChangePersonalSubscription
    Note over Billing: refused: tariff not sold to the payer, no Paddle plan,<br/>renewal cancelled, less storage than used
    Billing->>Paddle: PATCH /subscriptions/{id}/preview (prorated_immediately)
    Paddle-->>Billing: charge now, tax included
    alt charge under $1
        Billing->>Paddle: PATCH items, do_not_bill
    else $1 or more
        Billing->>Paddle: PATCH items, prorated_immediately, prevent_change
    end
    alt card declined
        Paddle-->>Billing: error
        Billing-->>Boards: refused (provider refused), nothing changed
    else accepted
        Billing->>Billing: plan switches now (paid-until date unchanged),<br/>+ extra monthly tokens for the rest of the month
        Billing-->>Boards: applied, charged X
        Paddle->>Billing: transaction.completed (origin subscription_update)
        Billing->>Billing: recorded as a Paid payment (the charge), nothing granted
        Note over Billing: it carries the first checkout's custom_data,<br/>so it is recognised by its origin
    end
```

#### 6. The customer downgrades (lower monthly price)

Downgrades wait for the end of what was paid for. Paddle can't schedule a change, so its items change now without a
charge and its next renewal charges the cheaper plan; our plan stays as it is until that renewal.

```mermaid
sequenceDiagram
    actor Customer
    participant Boards
    participant Billing
    participant Paddle

    Customer->>Boards: Plus + 10 GB → Plus
    Boards->>Billing: ChangePersonalSubscription
    Billing->>Paddle: PATCH items, do_not_bill
    Billing->>Billing: plan unchanged, downgrade scheduled for its period end
    Billing-->>Boards: scheduled, effective at the period end
    opt the customer changes their mind
        Customer->>Boards: back to Plus + 10 GB
        Boards->>Billing: ChangePersonalSubscription
        Billing->>Paddle: PATCH items back, do_not_bill
        Billing-->>Boards: unchanged (schedule withdrawn)
    end
    Paddle->>Billing: transaction.completed (renewal, cheaper items)
    Billing->>Billing: plan switches to the scheduled one, extended (see 2)
```

A plan of the same monthly price switches now, with no charge.

#### 7. A customer buys a token pack

```mermaid
sequenceDiagram
    actor Customer
    participant Boards
    participant Billing
    participant Paddle

    Customer->>Boards: Buy Small pack
    Boards->>Billing: CreatePersonalCheckout(TokenPack)
    Billing->>Paddle: POST /transactions (one-time price)
    Billing-->>Boards: checkout url
    Customer->>Paddle: pays
    Paddle->>Billing: transaction.completed (origin api)
    Billing->>Billing: Payment Paid, pack's tokens added to the purchased balance,<br/>expire in 6 months
```

#### 8. The customer leaves the checkout without paying

Paddle sends nothing for an unpaid checkout. The worker marks a payment still pending after an hour as `Expired`. That
is not final: if the customer pays later, the payment's webhook still fulfils it.

```mermaid
sequenceDiagram
    participant Worker as Billing worker
    participant Billing
    participant Paddle

    Worker->>Worker: every 5 min: Pending older than 1 h → Expired
    opt the customer pays later anyway
        Paddle->>Billing: transaction.completed
        Billing->>Billing: Expired → Paid, fulfilled as in 1
    end
```

#### 9. A payment is refunded or charged back

We start a refund in the Paddle dashboard (or the API); a chargeback comes from the customer's bank. Billing takes back
what the payment bought: on a chargeback, or on a full refund once Paddle approves it. A partial, pending or rejected
refund, a credit, or a won dispute changes nothing.

```mermaid
sequenceDiagram
    participant Paddle
    participant Billing

    Paddle->>Billing: adjustment.created (refund, full, pending_approval)
    Note over Billing: not final yet: recorded
    Paddle->>Billing: adjustment.updated (refund, full, approved)
    Billing->>Billing: find our payment by the transaction id
    alt plan payment (checkout, renewal or upgrade charge)
        Billing->>Billing: plan ends now → Free,<br/>its tariff tokens taken back (Revoked)
        Billing->>Paddle: POST /subscriptions/{id}/cancel (immediately)
        Note over Billing: if this fails, nothing is saved and Paddle's retry runs it again
    else token pack
        Billing->>Billing: pack expires now, its remaining tokens taken back
    end
    Billing->>Billing: Payment Refunded (ChargedBack for a chargeback), once
    Note over Paddle,Billing: A chargeback (chargeback / chargeback_warning) is acted on<br/>in its adjustment.created, with no approval step.
```

#### 10. A paid plan's month ends (no webhook involved)

Tariff tokens belong to a month. Nothing runs at the boundary: the first token read after it (a spend, a balance) sets
the plan's tariff tokens back to the monthly amount. Unused tokens don't carry over. Purchased packs are not touched;
they have their own expiry.

```mermaid
sequenceDiagram
    participant Boards
    participant Billing

    Note over Billing: the plan is paid beyond its token month's end
    Boards->>Billing: reserve tokens / read balance
    Billing->>Billing: month over? tariff tokens = monthly amount,<br/>next boundary a month later (TariffGrant, net change)
    Billing-->>Boards: balance
```
