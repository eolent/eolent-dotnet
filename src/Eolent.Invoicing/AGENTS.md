# AGENTS.md: the Invoicing module

Guidance for AI coding agents (and humans) working on this module. Read the repository's root `AGENTS.md` first; this file only adds what is specific to the module.

## What the module is

A module of Eolent (ADR 0004 layout): sales invoices for the selling organisations of a tenant. It depends on Parties (a seller and a customer are Parties companies, held by id and read through `ICompanyLookup`) and offers confirmed invoices to other modules through `IInvoiceLookup`. The PRD is `docs/prd/invoicing.md` and the ERD `docs/erd/invoicing.md` in the hub; **the PRD and the ERD come first; the code follows them.**

Built so far: sellers with bank accounts and number series, tax rates, draft and confirmed invoices with lines, VAT per rate, numbers from the platform's sequence service, the snapshot of the parties, preview, duplicate, the lookup (PRD S1, S2, N1 to N3, T1, I1 to I10 except the catalog parts, X1 to X3, K1, K2). The catalog (units, products, customer groups and settings, price lists, prices, and the price resolution of P4 and P5) is built. The migration side (`IInvoicingMigration`: load an old confirmed invoice with its stored figures and legacy number, check the differences, and `LegacyNumbers.FirstFreeCounter` for the first counter of the new series) is built too. The print page (I11) is built: an HTML page from the snapshot, in the language of the invoice, everything encoded. Every requirement of the PRD has a test; add the module to the `requirements` job of CI (`--module invoicing --fail-on-missing`). Every test names the requirement it proves with `[Trait("requirement", "I3")]`.

Rules worth knowing: money is `decimal` with two decimals and one rounding rule (`Rounding.Money`, half away from zero); VAT is per rate group (`InvoiceCalculator`); the document number is taken by the data layer inside the transaction that saves the confirmation (`Invoice.RequestNumber` / `AssignNumber`), and the sequence of a series and a year is created when first needed (`ISequenceAdmin.EnsureAsync`, idempotent on PostgreSQL and SQL Server); a confirmed invoice is final and every change of it is a `409 Invoicing.Invoice.NotDraft`. The confirmed event is published in a second commit because the number exists only after the first save.

## Layout

| Project | Holds | May use |
|---|---|---|
| `Eolent.Invoicing.Domain` | entities and their rules | the kernel |
| `Eolent.Invoicing.Contracts` | what other modules may use: lookups and events | nothing |
| `Eolent.Invoicing.Application` | use cases, validators, store interfaces | Domain, Contracts, the kernel |
| `Eolent.Invoicing.Infrastructure` | the EF Core model and stores | Application, Domain, Contracts |
| `Eolent.Invoicing.Api` | `module.json`, `InvoicingModule`, endpoints | Application, Infrastructure, Contracts |
| `Eolent.Invoicing` | the package that references the layers | |

Architecture tests (`tests/Eolent.Architecture.Tests`) and the banned-API analyzer fail a build that breaks these rules. Another module is used through its `Contracts` project only, and only if `module.json` lists it under `dependencies` (ADR 0009).

## How to add things (do it in this order)

1. **A property of an entity**: Domain (the property), Infrastructure (`InvoicingModel`: type, length, index), Application (the validator and the DTOs), Api (the response record and the endpoint). Update the PRD requirement and the ERD first.
2. **A new entity**: copy the pattern of `Invoice` (entity, store interface and EF store, service, validator, endpoints, manifest entity and permissions). The entity name in `module.json` must match the class name; a tenant-scoped entity must implement `ITenantScoped`.
3. **An operation**: declare it once with `EolentOperation` in `InvoicingEndpoints`, add its permission to `module.json`, then run the module's tests with `EOLENT_UPDATE_MANIFESTS=1` (they rewrite `operations`), build, and run them again.
4. **An event**: add it to `module.json` (`events`, direction `publishes`, with `entity`), and create it through `IOutbox.Publish` inside the use case so it is saved with the change.
5. **A permission or feature**: only in `module.json`, with the module's PascalCase prefix; check it with `RequirePermission` on the endpoint.

## Rules that are easy to break

- Never use `Guid.NewGuid()` for an entity or an event; use `IIdGenerator`.
- Never write `TenantId` yourself, and never use `IgnoreQueryFilters()` outside tests (the Infrastructure layer bans it).
- Never set `Version` yourself; the data layer does. A change endpoint must call `CheckIfMatch` before it looks at the body.
- Do not reference another module's tables, entities or Infrastructure. Use its `Contracts` lookups, and keep only its ids in your tables.
- A document that must not change after it is issued takes a snapshot of what it needs from other modules (ADR 0009, rule 4).
- The module ships no migrations: the application owns them (`docs/data-layer.md`).

## What the platform does for you (so you do not write it again)

- **Idempotency**: `.Idempotent()` on an endpoint makes the platform read the `Idempotency-Key`, replay the stored response for a repeat, and refuse a reused key with another body. The claim is saved in the same transaction as the work, which is why a use case must save through `IUnitOfWork.CommitAsync`: an idempotent endpoint whose use case saves any other way is not protected (the platform logs a warning).
- **Concurrency**: `.RequiresIfMatch()` and `.EmitsETag()` declare the contract; the endpoint calls `CheckIfMatch` and `SetETag`, the data layer sets `Version`.
- **Tenant isolation, audit and the outbox** come from the data layer and the unit of work.

## Tests

`dotnet test tests/Eolent.Invoicing.Tests`. Write the rules as tests of the use cases with the store replaced by a list in memory (see `InvoiceServiceTests`); add a test on a real database for anything the database enforces (unique indexes, constraints) in the data tests of the repository. Name each test after the PRD requirement it checks.

The store tests of the template run on the in-memory provider: they do not check how a query is translated or how the database compares text and ids. Text search (`Contains`) follows the database collation: on SQL Server it is usually case-insensitive and on PostgreSQL case-sensitive, so decide the rule you want and normalise in the store. The repository's data tests check the patterns the template uses (paging by sort value and id) on a real PostgreSQL and SQL Server (`KeysetPagingContract`); add a test there for any other query shape you introduce.

## The print link (PRD I12)

`POST /api/v1/invoices/{id}/print-link` makes a one-minute, single-use URL (`/api/v1/print/{token}`) that opens the printable page of a confirmed invoice without a bearer header; the page has a strict Content-Security-Policy, `Referrer-Policy: no-referrer` and `Cache-Control: no-store`. Only the SHA-256 of the secret is stored (`invoicing_print_link`, no tenant filter: the link names its tenant), and consuming is one conditional `UPDATE`. The module never logs the link. **The host must keep the request path out of its logs**: the framework's request logging writes it, so set the level of `Microsoft.AspNetCore.Hosting.Diagnostics` to Warning (the sample host does; the HTTP tests of the module do).

The link is consumed by a `GET`, so anything that fetches the URL before the user does (a link preview, an e-mail scanner, a browser prefetch) uses it up: the user then gets `410` with a message that says the link was used or expired and asks for a new one, which costs one request. The URL of a new link is built from `Invoicing:PublicBaseUrl` when that is configured (use it behind a proxy that does not forward the host reliably), otherwise from the address the request came to. The page is loaded before the link is consumed, so a failed read leaves the link usable.
