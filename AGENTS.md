# AGENTS.md

Guidance for AI agents working in this repo. Human-readable conventions and gotchas that aren't
obvious from the code alone.

## What this project is

Billing service for the Laraue.* ecosystem. It's the single source of truth for tariffs,
subscriptions and token balances shared across the other Laraue apps (currently `Laraue Boards`,
`Laraue Markdown Translator`). Other apps aren't expected to know about pricing, currencies or
token accounting themselves - they ask this service.

Exposed via one surface today:

- A public web API (`Laraue.Apps.Billing.WebApiHost`) that returns tariffs for a service in a given
  currency, for frontend pricing pages. See `TariffsController`/`TariffService`.

`Laraue.Apps.Billing.Internal.Contracts` additionally holds the gRPC contract other apps will call
directly for "does this user/org have an active subscription": `Protos/subscription.proto`
(`SubscriptionService.GetActivePersonalSubscription`/`GetActiveOrganizationSubscription`, response
polymorphic per calling service via a protobuf `oneof` - see the message comments in the `.proto`
itself), built with `GrpcServices="Both"` so it ships both the client stub (for callers like
`Laraue.Apps.Boards`) and the server base class from one package. Uses
[`Laraue.Grpc`](https://github.com/Laraue/Laraue.Grpc) (`Laraue.Grpc.Server`/`.Client`/
`.OpenTelemetry`) for interceptor-based tracing/metrics on both sides - see that repo's readme for
how it works. Implemented by `Laraue.Apps.Billing.InternalApiHost`/`.InternalApiServices` (see
"Project layout" below). `ITokenService` (token reserve/commit/cancel) is still a plain C# interface
sketch, not a proto contract, and not implemented anywhere yet.

`Internal.Contracts` is published to NuGet.org as `Laraue.Apps.Billing.Internal.Contracts` so other
apps (`Laraue.Apps.Boards`) can reference it - see "NuGet publishing" below.

## Domain model

- `Service` - a consuming app (`LaraueBoards`, `MarkdownTranslator`), identified by `ServiceId`.
- `Tariff` - a priced plan (`Price` in USD cents, `BillingPeriod` Month/Forever, `IncludedTokensCount`,
  `Type` Personal/Team, `IsActive`). Service-specific extra fields live on a joined
  `{Service}{Type}Tariff` row with a 1:1 FK to `Tariff` (`LaraueBoardsPersonalTariff`,
  `LaraueBoardsTeamTariff`, `MarkdownTranslatorPersonalTariff`) rather than on `Tariff` itself, so
  each service can have its own tariff shape without a wide shared table. There's no
  `MarkdownTranslatorTeamTariff` yet - Markdown Translator only sells personal plans, so
  `TariffService.GetTeamSubscriptionsAsync` returns an empty list for it instead of querying.
- `CurrencyRate` - one row per supported currency (`Code`, `Symbol`, `RateToUsd`, `RoundingStep`,
  `RoundingMode`). All prices are stored in USD cents on `Tariff`/`TokenPack` and converted to the
  requested currency on read (`TariffService.ConvertPrice`/`RoundPrice`/`FormatPrice`) - there's no
  per-currency price column anywhere. Adding a new supported currency is a `CurrencyRatesData` seed
  entry, not a schema change.
- `TokenPack` - a one-off token top-up purchasable outside a subscription (`Price`, `TokensCount`,
  expiration).
  Not tied to a service: the tokens go to the paying user or organization. `GET /api/token-packs`
  (`TokenPacksController`/`TokenPackService`, public) returns the active ones, cheapest first, priced like
  the tariffs and only in a currency a registered provider charges in; a pack is bought through the same
  checkout as a plan (`PaymentKind.TokenPack`).
- **Storage** (BRD-341) - a Boards tariff includes file storage (`IncludedStorageMegabytes` on
  `LaraueBoardsPersonalTariff`/`LaraueBoardsTeamTariff`: 100 MB on Free, 1 GB on paid tariffs). A
  `StorageAddon` (per service, `StorageMegabytes`, `Price` per month in USD cents: +10 GB $1, +50 GB $3) adds
  to it, only with a paid tariff and only in that tariff's checkout: one payment, the tariff's price plus the
  add-on's, converted as one sum (`Payment.StorageAddonId`). Paying sets `Subscription.StorageAddonId`: a
  renewal of the same tariff switches to the add-on of its payment at once (a bigger one applies right away,
  none removes it), a new tariff starts with it. The quota (tariff + add-on, in bytes, `IStorageQuotaService`) goes to
  Boards in `ActiveSubscriptionResponse` (`storage_quota_bytes`, `storage_addon_id`); Billing knows no usage,
  Laraue.Apps.Storage counts it. A checkout may carry the customer's usage (`StorageCheckout.usage_bytes`):
  when it's above the storage the tariff and add-on would give, no payment is created and the response has
  `storage_over_limit` (usage and quota; `StorageOverLimitException` inside), so the customer can't move to
  less storage than they use. A paid plan that lapses falls back to Free with its 100 MB; nothing is deleted.
  `GET /api/tariffs` returns each Boards tariff's storage, `storageAddons` (their own prices) and, per paid
  tariff, `storageAddonPrices` (the tariff with each add-on, priced as the checkout charges it).
- `Subscription` - an active/cancelled paid plan tying a `PaidEntityId` (user or org id) to a
  `Tariff`, with an `OwnerId` (who's actually paying, which can differ from who's covered - e.g. an
  org admin paying for a team plan). A plan a provider renews by itself (Paddle) is linked to the provider's
  subscription (`Provider` + `ProviderSubscriptionId`, unique pair, provider-neutral like `Payment`'s), with
  `AutoRenews` (false once the renewal is cancelled: the plan runs to `CurrentPeriodFinishesAt` and lapses) and
  `ProviderUpdatedAt` (the last applied provider event's time; an older one is ignored). Billing still owns the period
  end: a provider renewal only extends it. A plan paid period by period (the plans paid through Robokassa before it
  was dropped) has none of these.
  `PaymentProviderCustomer` keeps the payer's customer at a provider (one per provider and owner), reused by their next
  checkout.
- **Token periods of a paid plan** (BRD-394 decision 3) - tariff tokens belong to a month
  (`BalanceSubscriptionToken.TokensPeriodEndsAt`). A first activation grants the month's tokens at once; paying for the
  same plan again (or a provider renewal) only extends `CurrentPeriodFinishesAt`. The first read after the boundary
  (`SubscriptionService`, the same lazy pattern as the Free plan's rolling month) resets `SubscriptionTokensCount` to
  the tariff's monthly amount - unused tokens do not carry over - and moves the boundary past now, writing a
  `TariffGrant` row with the net change. A plan from before token periods (null boundary) starts counting from its
  paid end. A lapsed plan brought back by a late provider renewal gets its boundary set to now.
- `BalancePurchasedToken`/`BalanceSubscriptionToken` - **materialized** current balances (not
  computed on the fly from the transaction log), keyed by `PaidEntityId`/`SubscriptionId`
  respectively. Keep them in sync with `TokenTransaction` writes rather than trusting them to be
  derivable after the fact.
- **Free allowances** - a free (`IsFree`, `BillingPeriod.Forever`) tariff never renews, so its tokens
  come from a recurring top-up of `BalanceSubscriptionToken.FreeTokensCount` that *resets* (never
  accumulates) it, applied lazily by `SubscriptionService.GetOrCreateActive*SubscriptionIdAsync`:
  daily for Markdown Translator (`IncludedDailyFreeTokensCount`, per UTC day), monthly for the Boards Free
  tariffs (`Tariff.IncludedTokensCount`, 25,000 - zero means no monthly allowance). Both write to the same
  `FreeTokensCount` bucket, so a tariff must have one or the other, not both. A new free subscription starts
  with an empty `SubscriptionTokensCount` (no one-time grant). The monthly top-up writes a `TariffGrant`
  ledger row (the net change), because `TokenTransactionReason` is mirrored in the published gRPC contract
  and a new value would need a contracts release.
- **The rolling month of a Free plan** - the monthly allowance is not tied to the calendar. The plan's
  period starts when the subscription is provisioned (`Subscription.CurrentPeriodStartedAt`, the first
  lookup) and lasts one month. Nothing runs when it is over: the first read after that starts a new period
  from that moment (`RenewFreePeriodIfOverAsync`) and grants the allowance again, so the plan is renewed
  by the next use, whenever it comes, and a read always returns a period that is still on. Boards counts
  the plan's limits (issues per month) in the same period, so tokens and issues reset together.
  `ActiveSubscription` carries it over gRPC: `LimitPeriodStartedAt` (the period the limits are counted in:
  the rolling month of a Free plan, the calendar month of a paid one), `PeriodEndsAt` and `PeriodResets`
  (true for a Free plan, whose allowance starts over then; false for a paid plan, which ends at the end
  of the paid period). `TokenBalance.PurchasedTokensExpireAt` is the earliest expiry among the purchased
  packs that still have tokens, and `PurchasedTokensExpiringCount` how many tokens expire then (the packs
  expiring at that moment, not all the purchased ones).
- `Payment` - a customer's attempt to pay for a tariff or a token pack (`Kind`), in minor units of
  `CurrencyCode`, with a `Status` (Pending/Paid/Failed/Canceled/Expired/Refunded/ChargedBack). Provider-agnostic on purpose: the
  provider is a string code (`Provider`), and its own references live only in `ProviderPaymentId`
  (unique per provider, opaque) and `ProviderData` (jsonb, read/written only by that provider's
  code). Never add a column for one provider's quirk (e.g. an integer invoice number) - keep it in
  those two fields, so replacing a provider needs no schema change.
- `TokenTransaction` - the append-only ledger of token spend (`Status`
  Started/Canceled/Confirmed, `Reason` TariffGrant/DailyGrant/Purchase/Expiry/Spend/Revoked), linked to which
  purchased pack(s) and/or subscription pack it drew from via
  `TokenTransactionPurchasedTokenPack`/`TokenTransactionSubscriptionTokenPack`.

All reference data (`Service`, `Tariff` + its per-service joins, `TokenPack`, `StorageAddon`, `CurrencyRate`) is
seeded via EF Core `HasData` in `DatabaseContext.OnModelCreating`, sourced from the static classes
in `DataAccess/Data/*Data.cs` - there's no admin UI or seeding script; changing a tariff or adding a
currency means editing the relevant `*Data.cs` class and adding a migration.

## Payments

Provider-agnostic, in `Services/Payments`. Everything provider-specific sits behind `IPaymentProvider`
(checkout link, notification verification/parsing, the acknowledgement body); a provider is its own
project that registers an `IPaymentProvider`, and `Payments:DefaultProvider` picks the one new
checkouts use. `ICorePaymentService.CreateAsync` prices the item from our own tariffs/packs (never from
the caller), stores a Pending `Payment` and returns the provider's link. `HandleNotificationAsync` is
idempotent: it locks on the payment id, checks amount/currency against the stored payment, and
`IPaymentFulfillment` (subscription activation/extension, token pack credit, ledger row) runs in the
same transaction as the status change. Don't branch on a provider code anywhere outside the provider.

`WebApiHost` exposes the providers' public addresses in `PaymentsController`, generic over the provider in the
route: `/api/payments/{provider}/notify` (GET or POST, the answer body is the provider's acknowledgement),
`/success` and `/fail` (redirect the customer to the pages of the service the payment belongs to,
`Payments:Redirects:Services:{ServiceId}`, or to the global `Payments:Redirects:SuccessUrl`/`FailUrl` when the
payment cannot be identified - the success page proves nothing, only a notification pays). Providers are registered in `WebApiServices`'
`AddWebApiServices(configuration)` and `InternalApiServices`' `AddInternalApiServices(configuration)`; options are
validated lazily, on first use. Providers and `IPaymentProviderRegistry` are **scoped**: a provider may depend on
scoped or transient services (Paddle takes its typed HTTP client), which a singleton would capture. **Paddle is the only provider** (BRD-394 decision 15: Robokassa, RUB, was removed;
customers who can only pay with a Russian card are not served). `Payments:DefaultProvider` is `paddle`. The checked-in
`appsettings.json` of both hosts carry the sandbox's `Payments:Paddle` (environment, currency, price ids); the secrets
(`ApiKey`, `ClientToken`, `WebhookSecret`) come from the deployment, or locally from the git-ignored
`appsettings.Development.json`, and production overrides `Environment` and the price ids with live ones. The Paddle
notification destination points at `/api/payments/paddle/notify`. Payments, subscriptions and the `RUB` currency rate
from the Robokassa time stay in the database as history; `GET /api/tariffs` only offers USD now.

**Abandoned checkouts.** A provider only reports a payment that was made (Paddle sends no event for a checkout closed unpaid), so a
customer who opens the checkout and leaves would leave a `Pending` payment forever. `ExpireStalePaymentsJob`
(`WorkerServices`, every 5 minutes) marks a payment still Pending after `Payments:PendingExpiration` (required, no default: set in the worker's `appsettings.json`, 1 hour; a missing
value stops the worker on start instead of expiring everything) as `Expired`, under the same per-payment advisory lock as the notification handler. Expired is not final: a
notification that the customer did pay still fulfils it (`HandleNotificationAsync` fulfils anything not paid yet), so a
late payer is not lost. It lives in the worker rather than `ICorePaymentService` because the worker has no payment
provider configuration, which that service needs.

**Callback design.** One generic `PaymentsController` handles every provider's callbacks, with the provider
code in the route. A model binder (`PaymentCallbackModelBinder`, `[FromPaymentCallback]`) turns a request into a
provider-neutral `PaymentCallback` (provider, query and form values merged into `Parameters`, headers, raw `Body`
for a non-form request); the controller only passes it to `IPaymentsService`. `PaymentsService` (host layer) opens
the transaction around `ICorePaymentService.HandleNotificationAsync` and commits it, because core services only
require a started transaction. The provider alone knows its protocol: `ParseNotification` verifies the signature
and returns a provider-neutral `PaymentNotification`, `TryGetReturnedPaymentId` reads our payment id from a
customer's return, `CreateNotificationAck` builds the answer. A new provider is an `IPaymentProvider`, no web code.

This is a deliberate trade-off, not the only possible design. The `Parameters`/`Headers`/`Body` bag was built
for Robokassa (form or query fields); Paddle's JSON webhook signed over the raw body still fits it through `Body` and
`Headers`. The alternative is a controller per provider that parses its own protocol and
hands the core a `PaymentNotification`; it removes the generic bag and the binder, but needs web code per provider
(a web-facing provider project, or provider knowledge in `WebApiHost`) and a shared helper for the transaction and
redirect steps. Switch to it when a provider no longer fits the bag, not before. The binder reads the raw body of
every non-form request, whatever its `Content-Length`, so a chunked JSON webhook reaches a provider byte for byte.

**Provider events.** Some providers (Paddle) notify with signed events, not only "payment X was paid": renewals we
did not start, subscription changes, refunds. Such a provider implements `IPaymentEventProvider` (`ParseEvent` ->
provider-neutral `ProviderEvent`: event id, type, time, and the `PaymentNotification` when the event reports a
payment we created). It uses the same `/api/payments/{provider}/notify` address and controller:
`ICorePaymentService.HandleNotificationAsync` sees the provider implements the interface and records every event
once in `PaymentProviderEvents` (provider + event id unique, under an advisory lock on the pair; no payload, it
carries customer data), applies the payment it carries through the same code as a plain notification, and
acknowledges a repeated delivery without applying it again. An event Billing does not act on yet is recorded as
`NotHandled` and acknowledged with 200. A `PaymentNotification` may report what was bought as our own item ids
(`ItemIds`); the core then compares them with the payment's tariff, add-on and pack, the check that replaces the
amount check for a provider whose total is not an amount we chose.

**Provider subscriptions.** A `ProviderEvent` may also carry a `ProviderRenewal` (a period the provider charged by
itself) or a `ProviderSubscriptionChange`; `IProviderSubscriptionEvents` (`Services/Payments`) applies them, still
provider-neutral:
- A paid notification that reports `ProviderSubscriptionId`/`ProviderCustomerId` links the plan the payment activated
  (`IPaymentFulfillment.FulfillAsync` returns its id) and keeps the customer. `subscription.created` arriving first
  waits (NotHandled); arriving after a payment that could not link, it links by the payment it names.
- A renewal finds the plan by the provider's subscription id, refuses other items than the plan's tariff + add-on
  (400, `amount_mismatch`), records a Paid `Payment` at our list price (`ProviderPaymentId` = the charge, so the same
  charge reported again is not applied twice) and calls `IPaymentFulfillment.RenewAsync`: the plan is paid until the
  provider's period end, never shortened; a lapsed plan becomes active again and replaces the Free plan provisioned
  meanwhile (its free allowance carried over). A renewal of an unknown subscription is recorded NotHandled.
- A change sets `AutoRenews`, ignoring an event older than `ProviderUpdatedAt`.
- The checkout gets the items as our ids (`PaymentCheckoutRequest.ItemIds`), our references and the payer's known
  provider customer.

**Plan changes** (BRD-394 decisions 4, 5, 12). A plan a provider renews by itself is changed, not bought again: a
checkout for a plan is refused while one renews (`PlanRenewsChangeInstead`), since it would start a second provider
subscription. `ISubscriptionChangeService` (gRPC `Change*Subscription` / `Preview*SubscriptionChange`) compares the
monthly prices (tariff + add-on, USD cents) and talks to the provider through `IPaymentSubscriptionProvider` (items as our
ids, charge now or not; Paddle: `prorated_immediately` + `on_payment_failure: prevent_change`, or `do_not_bill`):
- **Higher price - now.** The provider previews the charge (tax included); under `FreeUpgradeBelowMinorUnits` (one
  dollar) nothing is charged. When the provider accepts, the plan switches in place (`CurrentPeriodFinishesAt` stays)
  and gets (new - old monthly tokens) x the rest of the token month as a `TariffGrant`. A declined card changes
  nothing (`ProviderRefused`). The charge arrives later as an event (Paddle: `transaction.completed`, origin
  `subscription_update`, carrying the subscription's `custom_data` - i.e. the *first* checkout's payment id, so it is
  routed by origin) and is recorded by `RecordChargeAsync` as a Paid payment at the provider's total, without
  fulfilment.
- **Lower price - at the end of the period.** Paddle cannot schedule an item change, so the provider's items change now
  with no charge and its next renewal charges the cheaper plan; our plan stays as paid and keeps
  `HasScheduledChange`/`ScheduledTariffId`/`ScheduledStorageAddonId` until that renewal, which expects the scheduled
  items and switches the plan. Asking for the current plan again withdraws it (provider items restored, no charge).
- **Same price** switches now with no charge.
- Refused: a tariff/add-on not sold to the payer, no renewing plan (Free, a Robokassa-era plan), a cancelled renewal
  (resume first), less storage than used (`StorageOverLimit`, checked when asked, not at the renewal).
`ActiveSubscription` carries `AutoRenews` and the `ScheduledChange` for the UI.

**Refunds and chargebacks** (BRD-394 decision 13). A `ProviderEvent.Reversal` (Paddle: `adjustment.created`/`.updated`)
names the refunded or disputed payment by its `ProviderPaymentId`. Billing acts on a chargeback (including a
`chargeback_warning`: Paddle has already returned the money) and on a **full refund once it is final** (Paddle: status
`approved`; refunds start `pending_approval`, the sandbox approves them every 10 minutes); a partial, pending or
rejected refund, a credit and a reversal of a chargeback are recorded only (a won dispute does not give the plan back).
`IProviderSubscriptionEvents.ReverseAsync`, once per payment (`Refunded`/`ChargedBack` are final):
- a plan payment (checkout, renewal or upgrade charge) ends its plan now (`Cancelled`, `CurrentPeriodFinishesAt = now`,
  so it lapses to Free), its tariff tokens go to 0 (`Revoked` ledger row) and, if it still renewed, the provider
  subscription is cancelled at once (`IPaymentSubscriptionProvider.CancelNowAsync`; Paddle `POST
  /subscriptions/{id}/cancel` with `effective_from: immediately`) - a failure rolls the whole reversal back for the
  provider's retry; Paddle does not cancel a refunded subscription by itself;
- a token pack expires now and the tokens still left in it (its total minus what spends drew from it) leave the
  purchased balance (`Revoked`). `PurchasedTokenPack.PaymentId` finds the pack; older packs are matched by the time
  they were bought.

Other services start a payment over gRPC (`payment.proto`: `CreatePersonalCheckout`/`CreateOrganizationCheckout`,
implemented by `InternalApiServices.PaymentGrpcService` over `ICorePaymentService.CreateAsync`): they name the
item and get back the provider's URL, never an amount or a provider. `AddPaymentServices(configuration)`
(in `Services`) registers the provider-agnostic part and is shared by both hosts; each host adds the provider it
uses next to it.

**Log generously at Information** in everything payment-related (the `WebApiHost` runs at Information in
production): every decision and state change with the ids needed to follow one payment end to end
(`PaymentId`, provider payment id, paid entity, amounts, statuses), plus a Warning for every refusal.
Use `ILogger<T>` and structured templates. Never log secrets: a provider logs notification parameter
*names*, not values, since they carry its signature, and never its passwords or keys.

## Adding a product

A new product is a new `ServiceId`. Everything provider- and currency-related is already generic (any
service is priced and paid through the same code); what is per product is below. Do all of it - the
`ServiceOnboardingTests` theory runs over every `ServiceId` and fails for a product that has no paid
tariffs, a tariff that `TariffService` cannot map, or tariffs `CorePaymentService` does not recognise.

1. `DataAccess`: the `ServiceId` value (`Entities/Service.cs`), its row in `Data/ServicesData.cs`, a
   `{Service}PersonalTariff` (and `{Service}TeamTariff` when it sells team plans) entity with its
   `DbSet`/mapping in `DatabaseContext`, the tariffs in `Data/{Service}TariffsData.cs` (at least one
   paid one) and a migration. Free allowances need a `BalanceSubscriptionToken` rule, see "Free
   allowances" above.
2. Reading tariffs: the query for the service's tariffs and its projection onto the public
   `{Service}...Subscription` types in `WebApiServices/TariffService`.
3. Paying: add the service to `SaleableTariffs.BelongsToServiceAsync` (`Services/Payments`, the switch on
   `ServiceId`, personal and team tables), which both the checkout and the plan change use. A service missing
   there can never be bought or changed to.
4. gRPC: the service in `subscription.proto` (its `ServiceId` value, the `oneof` payload message),
   `GrpcParsing.ReadDomainServiceId`, `SubscriptionGrpcService` and `SubscriptionService`
   (the active subscription of the service). Changing the `.proto` needs a NuGet release of
   `Laraue.Apps.Billing.Internal.Contracts` - see "NuGet publishing".
5. Config: `Payments:Redirects:Services:{ServiceId}` with that product's `SuccessUrl`/`FailUrl`. The checked-in
   `appsettings.json` points them at the local frontend (`http://localhost:3000/...`), like `IsTest: true`;
   production sets the real addresses in its own configuration. The
   provider sends every customer back to the one `/api/payments/{provider}/success|fail` address;
   Billing finds the payment from the returned parameters and redirects to its service's pages. A
   service without an entry falls back to the global `SuccessUrl`/`FailUrl` - fine only for the first
   product. The provider's shop settings keep pointing at Billing, never at a product.
6. The product's own backend calls Billing with the `x-laraue-service-id` header and its own tariff
   ids; the checkout currency is one Billing offers (`GET /api/tariffs` returns tariffs only in
   currencies a registered provider charges in).
7. Not per product yet: the default provider and the provider credentials (one Paddle account). A
   product that needs its own account or provider needs per-service provider settings first. A new paid item also
   needs a Paddle catalog price in every environment (`Payments:Paddle:Prices`), or the hosts refuse to start.

## Pricing/currency conversion

`PriceCalculator.ConvertPrice` (in `Services`, a static utility - no DB/DI dependency) converts a
USD-cent price to the target currency (`price / 100 / RateToUsd`) and rounds it via the private
`RoundPrice` using the currency's `RoundingStep` and `RoundingMode` (`Nearest`/`Up`/`Down`) - e.g.
RUB rounds up to the nearest whole ruble, USD rounds to the nearest cent. `FormatPrice` reuses
`ConvertPrice` and appends the currency symbol, using the number of decimal places implied by
`RoundingStep` (so a `RoundingStep` of `1M` formats with zero decimals). Both take the individual
`CurrencyRate` properties they need (`rateToUsd`, `roundingStep`, `roundingMode`, `symbol`) rather
than the whole `CurrencyRate` model. The reads that show prices (`WebApiServices.TariffService`,
`TokenPackService`) and `CorePaymentService` (the amount a checkout charges) are its callers; the reads go
through `ICurrencyRateService.ConvertPrice`/`FormatPrice`, so a payment and the price shown for it
always agree. Don't hand-round prices elsewhere - go through `PriceCalculator` so a currency's rounding
policy stays defined in one place (`CurrencyRatesData`).

## Project layout

Solution: `Laraue.Apps.Billing.sln`

- `src/Laraue.Apps.Billing.DataAccess` - EF Core `DatabaseContext`, entities, migrations, and the
  static seed data (`Data/*.cs`).
- `src/Laraue.Apps.Billing.Internal.Contracts` - the `.proto` service-to-service contract other apps
  will consume plus its generated stubs (see "What this project is" above). No implementation, no
  DB/ASP.NET dependencies - kept minimal so it could be shared as a package.
- `src/Laraue.Apps.Billing.Payments.Paddle` - Paddle, the only payment provider (BRD-394). References only
  `Services`; both hosts register it. Another provider = another project like this one.
  `PaddlePaymentProvider` is an `IPaymentEventProvider` (see "Provider events" under Payments): it verifies the
  `Paddle-Signature` header (`PaddleSignature`: HMAC-SHA256 of `"{ts}:{raw body}"` with `WebhookSecret`, any of
  several `h1` values, `SignatureTolerance` 5 s by default). Its checkout creates a Paddle transaction of the items'
  catalog prices with our references in `custom_data` (`paymentId`, `serviceId`, `paidEntityId`, `ownerId`; Paddle
  copies it to the subscription), reusing the payer's Paddle customer, and returns the transaction's `checkout.url`
  (the default payment link, a Paddle.js page). Events: `transaction.completed` with origin `web`/`api` and our
  payment id pays that payment and reports the Paddle subscription and customer; with origin
  `subscription_recurring` it is a renewal (`ProviderRenewal`, period end from `billing_period.ends_at`) - renewals are
  told apart by origin, never by `custom_data`, which Paddle is not documented to copy to them; `subscription.*`
  becomes a `ProviderSubscriptionChange` (renews by itself while the status is active/trialing/past_due and no cancel
  or pause is scheduled; `subscription.created` names the transaction that created it). Items are always reported as
  our item ids instead of an amount (the total carries Paddle's tax).
  `AddPaddlePaymentProvider(configuration)` registers it and `PaddlePriceCheck`, a hosted service that stops the
  host when an item on sale has no Paddle price. `WebApiServices` and `InternalApiServices` call it **only when
  `Payments:Paddle` exists** (`IsPaddleConfigured`), because registering Paddle offers USD prices and USD
  checkouts. `PaddleOptions` (`Payments:Paddle`: `Environment` Sandbox/Live, which picks
  the API address and must match the API key's prefix; `ApiKey`, `ClientToken`, `WebhookSecret` from secrets;
  `Currencies` USD only; `Prices` with string keys, since configuration binding cannot fill a `Guid`-keyed
  dictionary - read it through `ItemPrices`), `IPaddleApiClient` (a typed `HttpClient` with the bearer key and
  `Paddle-Version: 1`; create/get a transaction only - more calls are added with the code that needs them;
  Paddle's errors become `PaddleApiException` with Paddle's code and request id) and `IPaddlePriceCatalog`.
  Paddle has no official .NET SDK, so the wire shapes are our own private records. **Prices:** each item we
  sell is charged with a Paddle catalog price, mapped in config (`Payments:Paddle:Prices`, our item id -> `pri_...`,
  per environment, since sandbox and live ids differ) rather than a column. Our tables stay the source of truth
  for the amount; the Paddle price is created by hand with the same USD amount. `FindMissingPricesAsync` lists
  every active paid tariff, active add-on and active pack of every service without a price - a new paid item
  needs a Paddle price in every environment where Paddle is configured, or the host refuses to start. The tests'
  appsettings.json configures Paddle (sandbox, fake prices for every item), so the test host runs with both
  providers and USD is a supported currency there.
- `src/Laraue.Apps.Billing.Services` - **core** business logic shared across hosts, not tied to any
  one of them (`SubscriptionService`, `TokenService`, `CorePaymentService`, `PriceCalculator`, ...), plus
  `Resources/Errors.resx` for user-facing error text. "Core" means domain logic that changes state
  (reserving tokens, fulfilling a payment, provisioning a subscription) and the helpers it shares. Core
  services do not hold read methods that only exist to feed a response: those are queries of a host and
  live in that host's `*Services` project (see below). A core service has no host-facing response shape.
- `src/Laraue.Apps.Billing.WebApiHost` - the public ASP.NET host: `Program.cs`,
  `WebApplicationBuilderExtensions` (DI wiring split into `AddDatabaseServices`/
  `AddApplicationServices`), and its (thin) `Controllers/TariffsController`. Controllers stay in the
  host - unlike the gRPC side below, there's no separate project for them.
- `src/Laraue.Apps.Billing.WebApiServices` - `WebApiHost`'s own DI composition, *reads* and DTO shapes
  over `Services`. Owns `ITariffService`/`TariffService` and `ITokenPackService`/`TokenPackService` (they
  query `DatabaseContext` directly, project onto the response DTOs, and price the amounts through
  `ICurrencyRateService` and `PriceCalculator`), the request/response types and the
  `Subscription`/`PersonalSubscription`/`TeamSubscription` JSON-polymorphic hierarchy, `PaymentsService`
  (opens the transaction around the core payment service) and its own `Resources/Errors.resx`.
  `ServiceCollectionExtensions.AddWebApiServices()` registers them. `WebApiHost` doesn't reference
  `Services` directly - it only references `WebApiServices`, which owns the `Services` reference; the
  controllers in the host depend only on the interfaces of `WebApiServices`.
- `src/Laraue.Apps.Billing.InternalApiServices` - the gRPC-facing implementation of
  `Internal.Contracts` (`SubscriptionGrpcService`, mapping wire types <-> `Laraue.Apps.Billing.Services`
  DTOs) plus its own DI composition (`ServiceCollectionExtensions.AddInternalApiServices()` registers
  `ISubscriptionService`/`SubscriptionService`). Kept out of `InternalApiHost` on purpose - see the
  next bullet.
- `src/Laraue.Apps.Billing.WorkerServices` - `WorkerHost`'s own DI composition (`AddWorkerServices()`) and what only
  the worker runs: today the database-backed gauges, `BillingStateMetrics`. Same `Host -> Host{Services} -> Services`
  layering as the other hosts, so worker-only code stays out of the core `Services` project.
- `src/Laraue.Apps.Billing.InternalApiHost` - the internal gRPC host: `Program.cs` only
  (Kestrel/DI/OpenTelemetry wiring, migrations on startup). No gRPC service implementations of its
  own - those belong in `InternalApiServices` instead. This is an intentional asymmetry with
  `WebApiHost` above (which does keep its controllers directly), not an inconsistency to "fix" by
  moving controllers out too - that was tried and reverted.
  Listens on **two separate ports** (`Kestrel:GrpcPort`/`:HealthPort` in config, 5263/5264 by
  default) - one HTTP/2-only for gRPC, one HTTP/1.1-only for `/_health`/`/_metrics`. This isn't a
  stylistic choice: Kestrel cannot multiplex HTTP/1.1 and cleartext HTTP/2 (h2c) on the *same*
  endpoint without TLS (no ALPN to pick per-connection) - a single endpoint declared
  `HttpProtocols.Http1AndHttp2` over plaintext silently downgrades to HTTP/1.1-only, which breaks
  every gRPC call with a client-side `HTTP_1_1_REQUIRED` error. This host originally used exactly
  that single-endpoint config (with a comment claiming it was fine) - confirmed broken by actually
  running the host and calling it over a real socket, not just via
  `WebApplicationFactory`'s in-memory `TestServer` (which bypasses Kestrel's real listen config
  entirely and never exercises this - this repo's own integration tests didn't catch it either). If
  you ever "simplify" this back to one shared `Http1AndHttp2` endpoint, you will silently
  reintroduce this bug.

Each host follows a `Host -> Host{Services} -> Services` layering: the shared `Services` project
stays host-agnostic (core domain logic, no per-host response shape, no reads that only feed a response) and is never
referenced directly by a host project (`WebApiHost`, `InternalApiHost`) - only by that host's own
`*Services` project (`WebApiServices`, `InternalApiServices`), which exposes an `Add{Host}Services()`
`IServiceCollection` extension the host calls instead of registering `Services` types itself, and
which owns that host's reads and projects them into its own DTOs. When adding a new host, give it its own
`Host{Services}` project (with its own DTOs and queries) rather than referencing `Services` from the host
directly, and rather than adding a host-specific read or DTO to a core service in `Services`.
- `tests/Laraue.Apps.Billing.IntegrationTests` - the only test project, structured the same way as
  `Laraue.Apps.Boards`'s integration tests (see "Testing" below).

## Metrics

Prometheus metrics on every host's `/_metrics` (`System.Diagnostics.Metrics`, meter `Laraue.Apps.Billing`,
`BillingMetrics`/`BillingStateMetrics` in `Services/Metrics`); each host adds the meter with `AddMeter`. Scrape
config, alert rules and the Grafana dashboard are not kept in this repo.

- **Naming**: instrument names are dotted, `billing.<noun>.<verb or state>` (the exporter turns them into
  `billing_<noun>_<verb>_total` for counters, `_seconds` for a unit of `s`). A new metric goes into `BillingMetrics`
  with a typed `Record...` method, never a raw counter in a service.
- **Counters are events** (`rate`/`increase` in Grafana), recorded by the host that handles the event:
  `billing_tokens_spent_total{service}` (on commit, the actual amount), `billing_token_reservations_total{service,result}`,
  `billing_payments_created_total{provider,kind,currency}`, `billing_payments_completed_total{provider,kind,status}` (status Paid, Failed, Canceled, Expired, Refunded or ChargedBack),
  `billing_payments_amount_total{provider,currency}` (minor units, paid only), `billing_payment_notifications_total{provider,result}` (result accepted, duplicate, duplicate_event, ignored, invalid_signature, amount_mismatch, not_found or error)
  and `billing_payment_notification_duration_seconds`. Sum over hosts in a query.
- **Gauges are state**, read from the database, so they survive a restart: `billing_subscriptions_active{service,tariff,type,plan}` (plan free or paid, from the tariff's `IsFree`; type Personal or Team: Boards has a Personal and a Team tariff both titled Free),
  `billing_payments_recent{window,status}` (payments created in the last 1d, 7d or 30d by their current status, every status always present: the restart-proof source for "paid / expired in the last day" and the paid share, which the counters cannot give because `increase()` does not see a series' first event), `billing_payments_pending` (customers still in checkout, no older than the expiration), `billing_payments_pending_oldest_age_seconds` (above the expiration plus one job run means the expiry job is not running). Published by `WorkerHost` only
  (`BillingStateMetrics` in `WorkerServices`, registered by `AddWorkerServices`), refreshed every 30 s, so scaled web/gRPC replicas do not duplicate the series.
- **Labels are low-cardinality**: service, tariff, provider, kind, currency, status, result. Never a payment, user or
  organization id. `TokenTransaction.ServiceId` exists so a commit/cancel knows the service. Never a raw request value
  either, a stranger can send any number of them: a notification's `provider` is the registered provider's `Code`, or
  `unknown` (`BillingMetrics.UnknownProvider`) when the name in the URL is not registered.
- A metric is recorded when the code runs, before the host commits the transaction, so a rollback can overcount a little.
- **Tests** scrape `/_metrics` (`BillingMetricsTests`) and assert a series exists, not its count: meters are process-wide.

## User-facing text

Don't put string literals directly in `throw new SomeException("...")` calls. Use
`Resources/Errors.resx` (+ hand-maintained `Errors.Designer.cs` - see the note below) and
`string.Format(...)` for placeholders, same convention as `Laraue.Apps.Boards`.

**`Errors.Designer.cs` isn't auto-regenerated by `dotnet build`** on this machine - it's a
Visual-Studio-only single-file-generator step. After adding a `<data>` entry to `Errors.resx`, also
hand-add the matching `internal static string Foo { get { return
ResourceManager.GetString("Foo", resourceCulture); } }` property to `Errors.Designer.cs`, mirroring
an existing entry's shape.

## Error handling

`TariffService` and `TokenPackService` throw `Laraue.Core.Exceptions.Web.BadRequestException` for an unknown
`ServiceId` and for a currency no provider charges in - both are client input errors (400), not server errors.
`ExceptionHandleMiddleware` (from the `Laraue.Core.Exceptions` package, registered in
`AddApplicationServices` and added via `app.UseMiddleware<ExceptionHandleMiddleware>()` in
`Program.cs`) catches these and any other `HttpException` and renders them as a JSON
`{ message, errors }` body. Note `UseMiddleware<ExceptionHandleMiddleware>()` is called *after*
`app.MapControllers()` in `Program.cs` - this looks backwards but is harmless: ASP.NET Core's
minimal-hosting model inserts endpoint execution as the terminal step of the pipeline regardless of
where `Map*` is called, so the exception middleware still wraps every request. Confirmed by the
integration tests' bad-request cases actually getting a 400 back. Don't "fix" the ordering without
checking the tests still pass either way - it doesn't need fixing.

## EF Core

Follow `Laraue.Apps.Boards`'s conventions: default to plain EF Core LINQ, project straight to a
shape with `.Select(...)` instead of `Include`-ing full entity graphs (see
`WebApiServices.TariffService.GetLaraueBoardsPersonalTariffsAsync` etc. for the pattern - an anonymous
projection of just the columns needed, `ToListAsync`, then a second in-memory `.Select(...)` into
the response DTO that also prices the raw `Price` column; the second step has to happen client-side
since `PriceCalculator`'s rounding isn't SQL-translatable). Reads that feed a response belong to the
host's `*Services` project, not to a core service.

**Transactions belong to the host.** A core service in `Services` never opens a transaction: one that
writes several rows or takes `PgAdvisoryXactLock` starts with `context.Database.EnsureTransactionStarted()`
and leaves the lifecycle to its caller. The host (gRPC service, `WebApiServices`, a job) runs the call
through `context.Database.InTransactionAsync(...)`, which commits on success and rolls back on an
exception. Tests that call a core service directly do the same through `InTransaction(...)` of
`BillingIntegrationTest`.

## Testing

`tests/Laraue.Apps.Billing.IntegrationTests` mirrors `Laraue.Apps.Boards.IntegrationTests`'s
infrastructure and conventions:

- `Infrastructure/WebApiTestHost.cs` - a `WebApplicationFactory<Program>` with a
  `Controller<TController>()` helper returning a `Laraue.Core.Testing.Http.Proxy<TController>`
  (see that package's readme in the `Laraue.Core` repo for how the proxy resolves routes/binding
  from a strongly-typed expression against the controller). Test classes take `WebApiTestHost` via
  constructor injection and implement `IClassFixture<WebApiTestHost>`.
- Migrations run automatically on host startup (`Program.Main`'s own
  `db.Database.MigrateAsync()` call executes as part of `WebApplicationFactory<Program>` building
  the test server) - no separate migration step needed in tests.
- All of today's reference data (tariffs, currencies, services) is static seed data from `HasData`,
  so the current tests don't need a `CreateTestScope()`/`CleanDatabase()`-style helper the way
  Boards' tests do - there's no per-test user/org data to create or clean up yet. Add one (mirroring
  `Laraue.Apps.Boards.IntegrationTests.Infrastructure.DbExtensions.CleanDatabase`) once tests start
  writing rows (subscriptions, token transactions, etc.) that need isolating between tests.
  Tests run against their own database, not the dev one - see `tests/.../appsettings.json`'s
  `billing_tests` connection string vs. `src/Laraue.Apps.Billing.WebApiHost/appsettings.json`'s `billing`.
- **Naming convention**: `{Handler}_Should{ExpectedBehavior}_When{Condition}`, matching Boards.
  Prefer a separate `[Fact]`/`[Theory]` per case over one test covering several scenarios.

## Database safety

- Migrations are applied automatically on startup (`WebApi` and the integration test host both run
  `MigrateAsync()`/`Migrate()` at boot) - there's normally no need to run `dotnet ef database
  update` by hand.
- **Never run `dotnet ef database drop`.** `--startup-project` determines which
  `appsettings.json` connection string is used, and it does *not* necessarily point at the test
  database - it's easy to accidentally drop the dev DB (`billing`) by mistake.
- Before any destructive DB operation, confirm which database (dev `billing` vs. test
  `billing_tests`) the command will actually target, and ask the user first if there's any ambiguity.

## NuGet publishing

`.github/workflows/nuget-publish.yml` packs and pushes every packable project (`IsPackable=true` -
currently only `Laraue.Apps.Billing.Internal.Contracts`) to NuGet.org via trusted publishing (OIDC,
no stored API key - see `Laraue.Grpc`'s readme for how that mechanism works), separately from
`dotnet.yml`'s build/test/deploy pipeline. It runs **only when started by hand** (`workflow_dispatch`, the
Actions tab or `gh workflow run nuget-publish.yml --ref <branch>`), on whichever branch it's started from:

- On `main`, it publishes the base `<Version>` from `Directory.Build.props` as-is.
- On any other branch, it publishes `<Version>-alpha.<run number>` (e.g. `0.0.1-alpha.42`) instead -
  a SemVer2 prerelease, so `dotnet add package`/restore never picks it up unless a consumer
  explicitly asks for a prerelease or pins that exact version. This is the intended way to work on a
  new/changed contract on a branch and let another service (e.g. `Laraue.Apps.Boards`) start
  integrating against it immediately, before the branch merges.

Needs a `NUGET_USER` repo secret (the nuget.org profile name, not email) and a trusted publishing
policy configured on nuget.org for this repo/workflow file - see `Laraue.Grpc`'s readme for the
exact nuget.org setup steps, same mechanism.

Adding a new packable contract project later needs no workflow changes - just add
`<IsPackable>true</IsPackable>` to that project (see `Internal.Contracts`'s `.csproj`), the
solution-wide `dotnet pack` in this workflow picks it up automatically.

## Build-lock protocol

`dotnet build` can fail with `MSB3026`/`MSB3027` file-lock errors if `Laraue.Apps.Billing.WebApiHost` (or
another host process) is already running locally and holding the output DLLs open. Don't kill the
process yourself - ask the user to stop it, then retry the build once they confirm.

## Task flow

- Create branch with pattern `feature/task-number-task-description`, e.g.
  `feature/BIL-12-add-token-pack-purchase`, for new task, matching `Laraue.Apps.Boards`'s convention.
