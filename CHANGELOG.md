# Changelog

Every released version of the `Eolent.*` packages, newest first. While the version is `0.x` a breaking change is allowed but must be recorded here (ADR 0004); [docs/stability.md](docs/stability.md) says what each kind of change promises, and [docs/upgrade-notes-template.md](docs/upgrade-notes-template.md) is the shape of the notes of a release that needs work from you.

## Unreleased

- **Copies, blind copies and attachments in outgoing mail** (hub ADR 0032, `spec/mail.md` section 1). `MailMessage` gains `Cc`, `Bcc` and `Attachments` (`MailAttachment`: name, content type, bytes): `To`, `Cc` and `Bcc` hold at most 50 addresses in all, at most 5 attachments of 10 MiB together, a name of 1 to 255 characters without a path separator, double quote or control character. A blind copy is a recipient of the transfer only and is written to no header; an address in two lists is sent once; a name that is not plain ASCII is written as RFC 2231 requires; base64 lines are wrapped at 76. Attachments are held with the message and erased when it ends. Nothing about a copy or an attachment is logged. **An application with migrations adds one:** three nullable text columns on `eolent_mail_messages` (`CcJson`, `BccJson`, `AttachmentsJson`). The sample claims the new conformance capability `mailRich`.
- **`module add` refuses a new module whose name has a capital inside.** `ContractRegister` made the generated permissions (`ContractRegister.Contracts.Read`) disagree with the manifest, which expects the PascalCase of the lower-case name (`Contractregister.`), and the check failed late; `eolent module add` (and the `add_module` tool) now stop at once and say to name the module with one word and keep the longer name for an entity. A module that already exists (its project folder is there) still takes a second run, so applications that worked around the problem by hand are not locked out.
- **The deployment guide says how to move existing files to a bucket.** Which files to copy (those with a row), the key with and without a prefix, and a check of each file's content instead of a count.
- **Files in an S3-compatible bucket.** `Eolent:Files:S3:Bucket` (with `Endpoint`, `Region`, `Prefix`, `PathStyle`, `AccessKey`, `SecretKey`) selects `S3FileStore` instead of the folder; naming both stops the start. The files are then not in the database backup: the generated scripts say so, and the deployment guide shows the bucket versioning, the rule that expires noncurrent versions and the rule that aborts incomplete multipart uploads. Adds the package AWSSDK.S3 to `Eolent.Files`.

## 0.2.0-alpha.12 (outgoing failure kinds in the kernel, files on a record, natural keys and row actions, Excel export)

Released with eolent-react and eolent-kotlin at the same version. An outside service's failure has one exception with four kinds, in the core kernel so a use case can decide; the Application layer may no longer use `Eolent.Kernel.Http`. The files module keeps files on the records of an entity, and the kit's record page shows them. The command line writes mirrors of an outside service (natural keys, server fields, `--no-create --no-update`) and row actions. Every list of the kit exports to Excel, with the names of linked records.

**Upgrade from `0.2.0-alpha.11`:**
- Change `EolentVersion` in `Directory.Packages.props` and the version in `.mcp.json` (and `eolentVersion` in `eolent.json`) to `0.2.0-alpha.12`. Restore, and commit the `packages.lock.json` files it changes.
- Code that catches the HTTP library's exceptions of a kernel client catches `OutgoingCallException` (`using Eolent.Kernel.Outgoing;`) and checks its `Kind`: see the note below. A use case catches the kind, not `OutgoingCredentialMissingException` or `OutgoingAddressRefusedException`.
- An Application project that references `Eolent.Kernel.Http` or uses its namespace fails the architecture checks: move the call behind a client interface that Infrastructure implements.
- Files on a record in an application made earlier: `eolent attachments add` adds the module; the volume, the `Dockerfile` line and the backup are in the entry below.
- A web project: `npx --yes --package @eolent/web@0.2.0-alpha.12 eolent-web upgrade --web web --eolent-version 0.2.0-alpha.12`. A list gets _Export to Excel_ without a change; the entry of `filter[id]` below says how a generated list exports names.
- New applications: `dotnet new install Eolent.Templates@0.2.0-alpha.12`.

**Breaking for code that catches the HTTP library's exceptions of a kernel client** (hub plan `client-of-an-outside-service`, decision 4). A client registered with `AddEolentHttpClient` now throws one type, `OutgoingCallException`, with a `Kind`: `NotConfigured`, `CircuitOpen`, `NoAnswer` or `Refused`; Polly's `TimeoutRejectedException` and `BrokenCircuitException` and the connection's `HttpRequestException` no longer reach the caller. A catch site that names them changes to the kernel's type and switches on the kind:

```csharp
// before
catch (Exception e) when (e is HttpRequestException or TimeoutRejectedException or BrokenCircuitException) { ... }

// after
using Eolent.Kernel.Outgoing;

catch (OutgoingCallException e)
{
    switch (e.Kind)
    {
        case OutgoingCallFailureKind.NotConfigured: ... // nothing was sent: a setting is missing
        case OutgoingCallFailureKind.CircuitOpen: ...   // nothing was sent: try again after the break
        case OutgoingCallFailureKind.NoAnswer: ...      // the other side may have done the work
        case OutgoingCallFailureKind.Refused: ...       // e.StatusCode, e.ResponseBody
    }
}
```

The kind and the exception live in `Eolent.Kernel` (namespace `Eolent.Kernel.Outgoing`; hub plan `collection-actions-and-failure-kinds`, decision 4), so a use case in the Application layer, which does not reference `Eolent.Kernel.Http`, can catch them and decide; the two subclasses of 0.2.0-alpha.11, `OutgoingCredentialMissingException` and `OutgoingAddressRefusedException`, stay in `Eolent.Kernel.Http`. **Breaking for an application whose Application layer uses `Eolent.Kernel.Http`** (decision 6 of the same plan): the Application layer's `BannedSymbols.txt` bans the namespace and `ArchitectureChecks.References` refuses a reference from Application to the package or project; move the call behind a client interface that Infrastructure implements, and catch `OutgoingCallException` in the use case. The library's exception stays the `InnerException`, so a log or a test that reads it keeps its detail. `OutgoingCallException` derives from `HttpRequestException`, so a catch of `HttpRequestException` alone still catches every kind. `OutgoingCredentialMissingException` and `OutgoingAddressRefusedException` keep their names and are caught as before; both now derive from `OutgoingCallException` (kind `NotConfigured`), so `OutgoingCredentialMissingException` is no longer an `InvalidOperationException`. The caller's own cancellation is still an `OperationCanceledException`. An answer that is not a success is still returned as it is: `await response.EnsureSuccessOrThrowAsync()` (in place of `EnsureSuccessStatusCode()`) makes it `Refused`. An address refused when the connection is made is now thrown as `OutgoingAddressRefusedException` itself, no longer inside an `HttpRequestException`.

### Fixed

- **Fixed: a circuit that opens between retries no longer hides a sent attempt** (`Eolent.Kernel.Http`). When an attempt's `5xx` or timeout opened the circuit, the next attempt was refused and the call threw `CircuitOpen`, which says nothing was sent. Now only a refused first attempt is `CircuitOpen`; a refused later attempt ends the call with the outcome of the attempt before: its `5xx` answer, returned as the response (`EnsureSuccessOrThrowAsync` makes it `Refused` with its status and body), or `NoAnswer`.
- **Fixed: a kept answer releases its connection before the retry's wait** (`Eolent.Kernel.Http`). The `5xx` answer kept for the next attempt held its content stream, and so its pooled connection, through the wait and until the call ended. It is now read into memory (its status, its headers and at most 1 MiB of its body) and the original disposed before the wait. Reading the kept body is bounded by the attempt timeout: a body that does not arrive in time leaves the attempt without an answer (`NoAnswer` if the circuit then refuses the next attempt). A body longer than 1 MiB is cut and keeps the service's own `Content-Length` (larger than what was kept, so a reader sees it is incomplete), or none when the service declared none.

### Added

- **Added: `Idempotent(fingerprint)`** (`Eolent.Kernel.AspNetCore`): an `Idempotency-Key` for an operation whose body can be the same content in other bytes, such as a multipart message. The description now shows `Accepts<IFormFile>("multipart/form-data")` and a `Stream` response as binary content; before, a `Stream` response was described as JSON.

- **Added: the files module** (`Eolent.Files`, hub ADR 0029, `spec/files.md`): files that belong to a record of another module. `IRecordFiles` adds, finds, removes and opens them by the record and the file's id, in the caller's unit of work, with limits on size and type (`Files.Upload.MaxBytes`, `Files.Upload.AllowedTypes`), the events `files.file.added` and `files.file.removed`, and a `read` audit entry for every opening. The content is in a folder, `Eolent:Files:Folder`, which is required outside Development; removed content stays for 7 days and is then cleaned up. `IFileScanner` connects an antivirus. `endpoints.MapRecordFiles(...)` maps list, upload, download and removal under the path of a record, with the permissions and the visibility rule of that record; content is always served as a download. The deployment kit of the application template has a volume `files`, and `backup.sh`, `restore-drill.sh` and `restore.sh` cover the files: each is copied once, next to the dumps, and checked against its checksum. Its tables come with your migrations once you add `new FilesModule(configuration)`. The files of a record go with its row: its module registers the entity with `services.AddRecordFiles<TEntity>(module, id)`, and every delete through the unit of work removes them in the same transaction.
- **Added: `eolent attachments add <Module> <Entity>` and `entity add --attachments`** (MCP tool `add_attachments` and `attachments` of `add_entity`): files on the records of an entity, with the operations, the tests, the dependency in the manifest and, the first time, the files module in the host. An application made before this release also needs the volume, the `Dockerfile` line and the backup scripts of a new application; the command says so.
- **Added: `IDeletionHandler`** (`Eolent.Kernel.Data`): a module that keeps something about the rows of other modules removes it when such a row is deleted, in the same unit of work. It sees tracked deletions, not a delete by query or a database cascade.

- **Added: `JsonBody.ReadJsonBodyAsync<T>` reads a request's JSON body** (`Eolent.Kernel.AspNetCore`). An empty body, a body of `null` and a body that is not JSON are `400 Eolent.Validation` with `Eolent.Validation.Malformed`, and a value of the wrong type is `Eolent.Validation.Invalid` at its pointer. The create, update (merge patch) and action endpoints the generator writes use it. Before, an empty body (`Content-Length: 0`) on a create or update answered 500: in an endpoint generated earlier, replace `ReadFromJsonAsync<T>(...) ?? throw ...` and `JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, ...)` with `context.Request.ReadJsonBodyAsync<T>(context.RequestAborted)`.
- **Added: outgoing failures have four kinds** (`Eolent.Kernel` and `Eolent.Kernel.Http`, see the note above and `docs/integrations.md` section 1): `OutgoingCallException` with `Kind`, `Client`, `StatusCode` and `ResponseBody`, and `OutgoingResponses.EnsureSuccessOrThrowAsync`. A client with no base address, or whose base address setting has no absolute address, now fails as `NotConfigured` before anything is sent. The webhooks module records a failed delivery by its kind.
- **Added: optional and conditional headers of an outgoing client** (`docs/integrations.md` section 2). `EolentHttpClientOptions.OptionalHeaderSettings` works like `HeaderSettings` but sends the header empty when its setting has no value, instead of stopping the call; `ConditionalHeaders` (`new ConditionalHeader("Octo-Env", "test", "Booking.Octo.TestMode")`) sends a fixed header while a `boolean` setting is true. Both are read per request, in the tenant context of the call. A header named twice across the header options is refused when the client is registered.
- **Added: `IConflictRetry`** (`Eolent.Kernel.Persistence`, registered by `AddEolentData`): `ConflictRetry` for the Application layer, which may not reference `Eolent.Kernel.Data`. Its attempts and waits are `services.Configure<ConflictRetryOptions>(...)`. A use case that commits, calls an outside service with no transaction open, and commits the result runs each commit through it, so a lost version race repeats the commit and not the call.
- **Added: `search_docs` indexes the manifest's JSON schema** (the copy this version checks `module.json` against): `eolent-docs/schema/module.schema.md`, one section per definition (`setting`, `error`, `localization` ...) with its properties and its JSON.
- **Added: `docs/agents/module-manifest.md` in a new application** (`eolent-app` template, listed in its `llms.txt`): the manifest's `errors` and `localization` blocks with an example (a `409` with an argument), the setting value types and the .NET type each is read as, and how to keep an outside service's local date-time with its offset.
- **Added: a generated list takes `filter[id]`** (`eolent module add`, `eolent entity add`, the `eolent-module` template): up to 100 ids, separated by commas, answer the rows of the tenant that have one of them. It is there so that a client can read the names of many linked records in one call; the export to Excel of the `@eolent/shell` of the same release does. The order of a lookup (`sort=sortOrder`) now applies the filters of the request. An entity made earlier keeps working; to add it, declare `new ListFilterSpec("id", ListFilterType.Uuid)` in its `ListQuerySpec` and give its store the ids, as a newly generated entity does.
- **Added: `module add --no-create --no-update`** (tool `add_module`: `noCreate`, `noUpdate`), as `entity add` has them: a new module's first entity without the native create or update (a mirror that a sync writes), with their permissions, operations and pinned test names left out. Found by the OCTO client's agent spike.
- **Added: natural keys and server fields** (`eolent entity add --key <field> [--key-within <parent>]`, the field option `server` or `--server <field>`; tool `add_entity`: `key`, `keyWithin`, a field's `server`; hub plan client-of-an-outside-service, decision 1). A key gives a unique index on (tenant, [parent,] key) instead of the plain one and the store `FindByKeyAsync` and `RemoveAsync`; a key without native create or update is a mirror, named in the module's `AGENTS.md`. A server field is in the answer and in no request, validator, generated sample body or web definition. A required server field of an entity with the native create needs `default=` (the create takes no value for it); the command refuses it otherwise.
- **Added: `eolent action add <Module> <Entity> <verb>`** (tool `add_action`, whose request fields have a shape of their own: name, type, required, length, precision, scale; decision 2): `POST /api/v1/<plural>/{id}/actions/<verb>` with its request and answer, the permission `<Module>.<Plural>.<Verb>` after the entity's own, the use case to fill in and a test with and without the permission.
- **Changed: `eolent job add` wires the jobs module into the host the first time** (decision 3): the package and its version, the module, the scheduler, the operations, the usings and the row of `THIRD-PARTY.md`. The generated job goes on past a failed item and fails the run at the end; a test shows how to build a `JobContext`; the answer names the migration, the `Idempotency-Key` header of the run and the endpoint that reads a run.
- **Added: an administrator in development for `--auth own`** (decision 6): `OwnGrantStore` gives the accounts of `Accounts:Administrators` every permission (a tenant's administrator; at host level every host permission). `appsettings.Development.json` lists the account the guide mints a token for, so it can set settings; `appsettings.json` lists nobody. An application made earlier keeps its own `OwnGrantStore`.
- **Added: `THIRD-PARTY.md` in the `eolent-app` template**, the licences of the host's direct packages.
- **Changed: the client that `eolent client add` writes checks an answer with `EnsureSuccessOrThrowAsync`** (tool `add_client`): a status that is not a success is an `OutgoingCallException` of the kind `Refused`, with the status and the start of the body, and the generated test asserts that kind instead of `HttpRequestException`. A client made earlier keeps `EnsureSuccessStatusCode()`; change that one line to `await response.EnsureSuccessOrThrowAsync(cancellationToken).ConfigureAwait(false);` (with `using Eolent.Kernel.Http;`).
- **Changed: what the command line writes passes `dotnet format --verify-no-changes`** (decision 7): the usings of every file it writes or edits are sorted System first, also for a prefix that sorts after `Microsoft`; `module add` sorts those of the template's files.
- **Changed: the use-case tests of an entity share one store in memory** (`Memory<Entity>Store` in the test project, decision 9) instead of a private class in each test file. Tests made earlier keep theirs.
- **Changed: a module's `AGENTS.md` is short** (decision 10): a generated block of at most 2 KiB and the module's own text, which alone counts against its 8 KiB; the reference part moved to the module's `docs/agents/module-guide.md` (linked from its `llms.txt`, returned by `get_module_guide`).
- **Fixed: the API reference that the command line serves (`search_docs`, `read_doc`) has `Eolent.Kernel.Http`**: `AddEolentHttpClient`, `EolentHttpClientOptions` (`Authentication`, `Headers`, `HeaderSettings`) and `OutgoingAuthentication` were missing.

## 0.2.0-alpha.11 (outgoing client authentication in the kernel, the new-version notice)

Released with eolent-react and eolent-kotlin at the same version. The kernel now authenticates an application's outgoing calls (API key header, bearer token, basic), with the credential read per request from the tenant's settings and sent only to the client's own base address; a web project tells an open page that a new version was deployed.

**Upgrade from `0.2.0-alpha.10`:**
- Change `EolentVersion` in `Directory.Packages.props` and the version in `.mcp.json` (and `eolentVersion` in `eolent.json`) to `0.2.0-alpha.11`. Raise the Microsoft packages you pin to at least 10.0.16 (see _Changed_ below). Restore, and commit the `packages.lock.json` files it changes.
- A client made by `eolent client add --auth key` before this release keeps working: it adds its header itself. To let the kernel do it (per tenant, only to the base address), move it to the option; `docs/integrations.md` section 2 shows the one-line move.
- A web project: `npx --yes --package @eolent/web@0.2.0-alpha.11 eolent-web upgrade --web web --eolent-version 0.2.0-alpha.11`. A proxy or CDN of your own in front of the site must pass the `Cache-Control` of `index.html` and `version.json` (see _Added_).
- New applications: `dotnet new install Eolent.Templates@0.2.0-alpha.11`.

### Added

- **Added: the kernel authenticates outgoing calls** (hub plan `outgoing-client-auth`). `EolentHttpClientOptions.Authentication` (`OutgoingAuthentication.ApiKeyHeader`, `Bearer`, `Basic`), `Headers` and `HeaderSettings`: the settings are read per request in the tenant context of the call, the credential goes only to the base address's origin (and outside Development only over `https`), a missing setting stops the call with `OutgoingCredentialMissingException`, and a header the request sets itself wins. `eolent client add --auth` (tool `add_client`) takes `bearer` and `basic` besides `key`, and the generated client no longer adds the header: the registration sets the option. A client made earlier keeps working; `docs/integrations.md` section 2 shows the one-line move.
- **Added: a notice that a new version of the web project was deployed** (hub plan `new-version-prompt`). It comes with the kit at the same version: the shell's `versionCheck` and the web template's build id, `version.json` and cache headers. A proxy or CDN of your own in front of the site must pass `Cache-Control` of `index.html` and `version.json` as it is or revalidate them, and never cache them; `eolent-web upgrade` moves the four template files you have not edited (`Caddyfile`, `vite.config.ts`, `src/App.tsx`, `src/vite-env.d.ts`) and lists the others. See section 6 of the application's `DEPLOYMENT.md`.

### Changed

- **The .NET packages move from 10.0.15 to 10.0.16** (ASP.NET Core, EF Core and `Microsoft.Extensions.Logging`). An application with central package management must raise the ones it pins in `Directory.Packages.props` (`Microsoft.AspNetCore.Authentication.JwtBearer`, `Microsoft.AspNetCore.TestHost`, `Microsoft.EntityFrameworkCore.Design`, `Microsoft.EntityFrameworkCore.InMemory`, `Microsoft.Extensions.Logging`) to at least 10.0.16, otherwise the restore stops with `NU1109` (package downgrade). A new application has them.

## 0.2.0-alpha.10 (the standard list and record screens, the fixed tenant removed)

Released with eolent-react and eolent-kotlin at the same version. The screens of the platform modules and the screens `entity add --ui` writes now have one layout: a `ListPage` with the search, the filters and the page's actions in fixed places, and a `RecordSection` that shows the open record as text and edits it in place after _Edit_. What changed in the kit is in the changelogs of the `@eolent/*` packages. None of the known limitations in [stability](docs/stability.md), section 8, is gone in this release.

**Upgrade from `0.2.0-alpha.9`:**
- Look for `Eolent:Tenancy:FixedTenantId` in your configuration and replace it first (see _Removed_ below). With `AddEolentTenancy(section)` a host that still has it stops at start-up; a host that binds the section itself and uses the delegate overload gets no error, and its fixed tenant just no longer applies.
- Change `EolentVersion` in `Directory.Packages.props` and the version in `.mcp.json` (and `eolentVersion` in `eolent.json`) to `0.2.0-alpha.10`. Restore, and commit the `packages.lock.json` files it rewrites.
- `deploy/Caddyfile`: stop compressing `/api/*` (see _Fixed_ below).
- A web project: `npx --yes --package @eolent/web@0.2.0-alpha.10 eolent-web upgrade --web web --eolent-version 0.2.0-alpha.10`, with `--name`, `--auth` and `--api-url` for a project made before this release, then `npm install` and its tests. It moves the `@eolent/*` pins and the template's files, leaves a file that you edited and lists it, and lists the screens that draw plain tables or description lists. The screens of the platform modules change with the version. Your own screens, the generated ones too, stay as they are and keep working. A property that the description no longer lists as required is optional in the typed client, so code that read it without a guard needs one (see _Changed_ below). A variable typed `ToastTone` that is passed to `notify` of `useToast` is typed `NoticeTone` now (`ToastTone` also has `error`, which `notify` does not take).
- A browser test that typed into an open record of a platform screen now presses _Edit_ first.
- New applications: `dotnet new install Eolent.Templates@0.2.0-alpha.10`.

### Fixed

- **Starting the record of the group mapping twice at once is no longer an error in the in-memory provider.** Two callers that both found no start time (the recorder of a request's token and the report) raced to insert it; a relational provider reports the loser as a unique violation and the store read the winner's row, but the in-memory provider of tests reports an `ArgumentException`, which was not caught and made the report answer `500`. The store treats both as a lost race, in the start time and in the batch write.

- **The deployment kit's `Caddyfile` no longer compresses `/api/*`.** Caddy changes the ETag of a response it compresses (`"…-gzip"`), and the host refused that tag when a client sent it back in `If-Match` (412), so no record could be changed through the proxy. Applications generated earlier: in `deploy/Caddyfile` (and `web/Caddyfile` of a web project), replace `encode zstd gzip` with `@compress not path /api/*` and `encode @compress zstd gzip`.

- **The report of the group mapping lost a batch of updates** when it held two updates of one row, for example an external check answered once allowed and once denied: the second add of the same key threw, the whole batch was logged as "not recorded", and a token without the groups claim in it was not counted for the next five minutes. The store now merges the updates of one row before it writes.

### Removed

- **`TenancyOptions.FixedTenantId` and the fixed tenant** (hub ADR 0017, plan `remove-fixed-tenant`): the resolver no longer has a fixed-tenant step, and the job scheduler no longer falls back to it. A host that still has `Eolent:Tenancy:FixedTenantId` in its configuration stops at start-up with an error that names the single mode (the key is checked by name; the check itself is removed in the release after this one). **Migration:** replace `FixedTenantId` with `Eolent:Tenancy:Mode` = `Single` plus `Eolent:Tenancy:BuiltInTenantId` (see `docs/single-deployment.md`), or with `Multi` and no fixed tenant if the deployment really has several tenants. The sample fixtures no longer set `deployment.fixedTenant`.

  What else changes: code that sets `TenancyOptions.FixedTenantId` no longer compiles (it was only obsolete before). A key `FixedTenantId` in the configuration used to be ignored silently, and now stops start-up, so a configuration that appeared to work fails for that reason. A multi deployment that relied on the fixed tenant now answers `400 Eolent.TenantRequired` to a tenant-scoped request that names no tenant (token, header or host name), a host principal that named none no longer acts in it, and its `perTenant` jobs need an `IActiveTenantList` (the tenants module registers one) or fail at start-up. The key is checked only by `AddEolentTenancy(section)`; a host that binds the section itself and uses the delegate overload gets no error, so check your own configuration.

### Changed

- **The description no longer lists as required a response property that is left out when null** (hub `spec/api-conventions.md` section 4, plan `docs/plans/required-but-omitted.md`): a property marked `JsonIgnore(WhenWritingNull)` or `WhenWritingDefault` is not in `required` of its schema and keeps `null` in its type. The answers do not change. In the generated TypeScript client of `@eolent/api-client` such a property becomes optional (`startedAt?: string | null`), so code that read it without a guard needs one. Affects the settings (`value`, `updatedAt`), jobs, webhooks, group mapping and tenants answers. The rule applies to every type the description is made of; no request body type of the platform carries `JsonIgnore(WhenWritingNull)`, so no request schema changes.

## 0.2.0-alpha.9 (mail module, IPrincipalDirectory, the mail contract, `eolent new --here` in an existing repository)

Adds outgoing e-mail as a kernel capability (hub ADR 0027) and the people directory that add-on modules such as Approvals route work with. Released with the add-on modules at the same version. None of the known limitations in [stability](docs/stability.md), section 8, is gone in this release.

**Upgrade from `0.2.0-alpha.8`:**
- Change `EolentVersion` in `Directory.Packages.props` and the version in `.mcp.json` (and `eolentVersion` in `eolent.json`) to `0.2.0-alpha.9`.
- Restore, and commit the `packages.lock.json` files it rewrites.
- To send e-mail: add `new MailModule()` to `AddEolent`, add the migration for the mail table, and set `Mail.Smtp.*` and `Mail.Sender.*`. An application that does not install the module is unchanged (the kernel's fallback refuses to queue).
- New applications: `dotnet new install Eolent.Templates@0.2.0-alpha.9`.

### Added

- **The mail module** (`Eolent.Mail`, hub ADR 0027, `spec/mail.md`): replaces the kernel's `IMailSender` with one that queues the message in the caller's unit of work (nothing is sent if it rolls back, a key queues once per tenant), and a dispatcher that sends after the commit through the operator's SMTP relay with STARTTLS (MailKit 5.1.0, MIT, behind `IMailTransport`), with a doubling backoff, `mail.message.sent`/`failed` events that never hold an address, and the host job `Mail.Messages.Prune`. Settings `Mail.Smtp.*` and `Mail.Sender.*` (a tenant's own sender applies only in a domain of `Mail.Sender.TenantDomains`). The relay is the outgoing client `mail` (`AddEolentOutgoingClient` in `Eolent.Kernel.Http` registers a client that is not HTTP). Add `new MailModule()` to `AddEolent`; the table comes with your migrations.

- **`IPrincipalDirectory` in `Eolent.Identity.Contracts`**: the active holders of a role by its name and the contacts (e-mail address, display name) of active users, for modules that route work to people. Additive; invited and disabled users are never returned.

- **The mail sender contract of the kernel** (hub ADR 0027, `spec/mail.md`): `IMailSender.QueueAsync(MailMessage, ct)` in `Eolent.Kernel.Mail`, the message rules (`MailMessage.Validate`, `MailLimits`) and `UnavailableMailSender`, which `AddEolent` registers so an application without the mail module queues nothing and still refuses an invalid message. The module that queues and sends is the next change.

- **`eolent new --here` works in an existing repository** (#289). The folder may now also hold the files a repository starts with, next to the hidden ones: `README*`, `LICENSE*`, `LICENCE*`, `COPYING*`, `NOTICE*`, `CODE_OF_CONDUCT.md`, `CONTRIBUTING.md` and `SECURITY.md` (any other file still refuses and is named). None of them is changed. The template also writes a `README.md`: an existing one is kept and the application's own is left out, reported as the step `keep` (also in `--dry-run` and `--json`). Any other file that the template writes (`.gitignore`, `.editorconfig`, ...) still stops the command and is left as it was. The description of the MCP tool field `here` still says the root must be empty apart from hidden files: that text is the hub's contract (`spec/tooling/tools.v1.json`), which changes in the hub first. For this the `eolent-app` and `eolent-saas` templates get the option `--readme` (default `true`; `false` leaves the application's README.md out).

### Fixed

- **A new application passes the checks its own `AGENTS.md` lists** (#286). The `Program.cs` of the `eolent-app` template failed `dotnet format --verify-no-changes` (`IMPORTS`): the using of the identity module was out of order in every application with `--auth oidc`, and `using <Name>.Host;` sorted correctly only for names that sort before `Eolent`. The host's own namespace is now a global using in `GlobalUsings.cs`, so no name can put it in the wrong place. `build/check-templates-external.sh` now generates an application (single and multi, with and without `--web`) and runs the commands of its "Checks" section as they are written in the generated guide.

- **`DEPLOYMENT.md` and `deploy/.env.example` of a generated application describe the `WEB_CONNECT_ORIGINS` check that ships** (#287): `scripts/start-web.sh` of the web image (`@eolent/web` `0.2.0-alpha.8` and later) refuses a value that is not an origin and exits 1; the documents said the check was not there yet. They also say that a `command:` that replaces the image's own command skips the check.

### Changed

- **The `AGENTS.md` of a generated application leaves room for the application's own rules** (#288). It was 21,947 bytes (22,289 for `--tenancy multi`) against its own 22 KiB limit, which left about 580 bytes. The deployment kit, the web project and "Run it locally" now have the detail in `docs/agents/deployment.md`, `docs/agents/web-project.md` and `docs/agents/run-locally.md` (listed in the application's `llms.txt`, found by `search_docs`), and the root file keeps what an agent needs first with a pointer to each. The generated file is now at most about 16.5 KiB (16,912 bytes), the file says that at least 4 KiB of the 22 are the application's, and `build/check-templates-external.sh` fails a template version that is over 18 KiB in any combination of `--tenancy` and `--auth`.

## 0.2.0-alpha.8 (security fix for Microsoft.Bcl.Cryptography; secrets of records, the secret field type, allowed private networks)

**Security: `0.2.0-alpha.7` locks `Microsoft.Bcl.Cryptography` at 10.0.2, which has the advisory GHSA-jhxf-6qff-p2jg (high).** This release pins `10.0.16` (the pin also reaches your application as a dependency of the packages), and the `packages.lock.json` files hold it. Upgrade from `0.2.0-alpha.7` for this reason alone, if for no other.

Besides the fix, this release brings the secrets of records and the secret field type of the generators (hub ADR 0026), allowed private networks for outgoing calls (hub ADR 0025), the report of a tenant without an administrator, and fixes to the webhook secrets and the generated image. Released together with `@eolent/*` `0.2.0-alpha.8`. None of the known limitations in [stability](docs/stability.md), section 8, is gone in this release.

**Upgrade from `0.2.0-alpha.7`:**
- Change `EolentVersion` in `Directory.Packages.props` and the version in `.mcp.json` (and `eolentVersion` in `eolent.json`) to `0.2.0-alpha.8`.
- Restore, and commit the `packages.lock.json` files it rewrites (the Eolent versions change, and `Microsoft.Bcl.Cryptography` moves to 10.0.16).
- If your outgoing traffic goes only through an HTTP proxy, allow the application direct egress to its targets before you upgrade (see Changed).
- Install the settings module and run the scheduler so the webhook secrets are rewritten per row (see Changed); upgrade every instance together.
- Add `PGGSSENCMODE=disable` to the `Dockerfile` or deployment of an application generated before this release (see Fixed).
- A web project: raise the `@eolent/*` versions in `web/package.json` to `0.2.0-alpha.8`; then `npm install`.
- New applications: `dotnet new install Eolent.Templates@0.2.0-alpha.8`.

### Added

- **A secret field type in the generators** (hub ADR 0026): `--field apiPassword:secret[:required]` on `eolent entity add` and `module add` (and `type` `secret` of the MCP tools). The value is protected per row, written and never read back (`apiPasswordIsSet`), redacted in the audit log, with its generated tests. `--ui` is refused for such an entity.
- **The report of the mapping** (`spec/permissions.md` section 2, Checking the mapping): `GET /api/v1/group-mapping` (`identityGroupMappingGet`, host permission `Identity.GroupMapping.Read`) shows, over the last 90 days, when each mapped group was last carried by a token, the groups that tokens carried and no row maps (at most 200), the tokens without the groups claim (the count the specification asks for with a SHOULD) and, where grants come from an external source, when each mapping row was last allowed. It shows what tokens carried, never what exists at the company. A background service writes the sightings, at most once per name per five minutes per instance, so a count is a lower bound; the new table `identity_group_sightings` needs a migration in an application that has them. Group names are stored (no principal, tenant or token) and rows nobody touched for 90 days are dropped.
- **A tenant without an administrator is reported** (`spec/permissions.md` section 2): the tenant list and the read of one tenant carry `administrator` (`active`, `invited` or `none`) where the identity module is installed, so a host operator sees a tenant whose last administrator a group removal took. Another module that holds the roles implements `ITenantAdministratorReport`.
- **Allowed private networks for outgoing calls** (hub ADR 0025, `spec/events.md` section 9; `docs/integrations.md`). The operator lists, per client, the private networks a client that checks addresses may reach (`Eolent:OutgoingAddresses:Clients:<name>:AllowedNetworks`, or `EolentHttpClientOptions.AllowedNetworks`), instead of turning the check off. Loopback, link-local, unspecified, multicast and cloud metadata addresses stay refused, and `Webhooks.Delivery` takes no list. New: `OutgoingAddressGuard.ForClient` and `OutgoingClientAddressOptions`.
- **Secrets of records** (hub ADR 0026, `spec/settings.md` section 2a; `docs/secrets.md`): `SecretPurposes.Record`, `SecretColumn`, `RecordSecret` and `AddEolentSecretColumn` for a secret per row of a module's data. The re-encryption jobs of the settings module now also rewrite registered columns.

### Changed

- **The copies of Parties and Invoicing, their tests and the ERP sample are deleted from this repository** (hub ADR 0013, plan add-ons out of the kernel, step 6). The modules are in `eolent-parties-dotnet` and `eolent-invoicing-dotnet`, the sample that combines them in `eolent-erp-sample-dotnet`. No package of this repository changes: none of them was published from here since `0.1.0-alpha.1`.
- **A client that checks addresses no longer uses an HTTP proxy** (`HTTP_PROXY`, `HTTPS_PROXY`, the system's settings), webhook deliveries included: it needs a direct route to its targets. If your outgoing traffic goes only through a proxy, allow the application direct egress to those targets before you upgrade. When a proxy is configured for a target, a warning names the client once. Clients without the check use the proxy as before.
- **The webhook signing secrets are protected per row** instead of under one purpose. Existing rows are read as before and rewritten by the jobs `Settings.Secrets.Reencrypt` and `Settings.HostSecrets.Reencrypt`, so install the settings module and run the scheduler; the host warns at start-up while a row is still on the old purpose. A suspended tenant's rows are rewritten once it is active again. A later release removes the old purpose: do not upgrade to it while the warning appears.
- Upgrade every instance together: an instance of the previous release cannot read a secret this one has written, so a delivery it makes of such a subscription fails and is retried.
- `ISecretReencryption` has a new member, `ReencryptColumnsAsync`, and the constructors of `WebhookAdministration` and `EfSecretReencryption` changed.
- **Changed: a body value of the wrong type is `Eolent.Validation.Invalid` with a pointer** (`/roleIds/0` for `"roleIds": [""]`), not `Eolent.Validation.Malformed` without one. `Malformed` stays for a body that cannot be parsed.
- **Changed: an unknown role id in an invitation** is reported at its place (`/roleIds/<index>`), one item for each, not once at `/roleIds`.

### Fixed

- **Microsoft.Bcl.Cryptography is pinned at 10.0.16** (GHSA-jhxf-6qff-p2jg, high; #262).
- **A webhook delivery whose current signing secret cannot be read now fails**, with the message to rotate the secret, also while the previous secret is still valid. Before, it went out signed with the previous one only, which the receiver may already have dropped.
- **A generated application's image no longer crashes now and then when it starts** (exit code 139). Npgsql asks for Kerberos (GSSAPI) encryption first, and in the crashes examined (Alpine image, arm64) that call segfaulted; the template's `Dockerfile` sets `PGGSSENCMODE=disable`. **An application generated before this release adds that variable to its own `Dockerfile` or deployment.**

## 0.2.0-alpha.7 (background jobs, settings with secrets, outgoing calls and webhooks; the single-tenant template)

The integration pieces of the kernel (hub ADRs 0019 to 0021): background jobs with schedules and working-day calendars, tenant and host settings with secrets, a convention for outgoing HTTP calls, outgoing webhooks and a helper for incoming ones, each with its generator command. Four new packages: `Eolent.Jobs`, `Eolent.Settings` and `Eolent.Webhooks` (modules) and `Eolent.Kernel.Http` (outgoing calls, so Polly reaches only applications that call out). The application template makes a single deployment by default, and the conformance suite runs in both tenancy modes (hub ADR 0017, steps S3 to S5). Released together with `@eolent/*` `0.2.0-alpha.7`, which brings the jobs, settings and webhooks screens and registers them in the web project. None of the known limitations in [stability](docs/stability.md), section 8, is gone in this release.

**Upgrade from `0.2.0-alpha.6`:**
- Change `EolentVersion` in `Directory.Packages.props` and the version in `.mcp.json` (and `eolentVersion` in `eolent.json`) to `0.2.0-alpha.7`.
- Restore, and commit the `packages.lock.json` files it rewrites (only the Eolent versions change).
- The new modules are opt-in: nothing changes until an application adds one. Adding the jobs, settings or webhooks module adds its tables: add a migration (`eolent migrations add <Name>`) and apply it.
- Secret settings need a kept Data Protection key ring: the deployment kit keeps and backs it up (see Added); a deployment of your own must keep the key ring too, or stored secrets cannot be read after a restart.
- A web project: raise the `@eolent/*` versions in `web/package.json` to `0.2.0-alpha.7`, add `@eolent/settings`, `@eolent/jobs` and `@eolent/webhooks`, and register their screens as the template now does (`registerPlatformModule` and the client providers); then `npm install`.
- New applications: `dotnet new install Eolent.Templates@0.2.0-alpha.7`.

The hub documents of the command line tool move from `eolent/eolent` at `eb8b4c0` to `5e41132`: the guide "Using your company's sign-in and permission services", the Kotlin libraries of ADR 0014 and the MCP tools contract with values, default, lookup and rows (eolent/eolent#121).

### Added

- **Background jobs** (hub ADR 0019, `spec/jobs.md`; #225 to #229). A module declares `jobs` in its manifest (cron within the contract, IANA zone, calendars, durations); `IJob`, `AddEolentJob<T>`, `AddEolentCalendar` and the scheduler (`AddEolentJobs`) claim the latest due occurrence once, skip an overlap, honour pause and suspended tenants and record missed runs. The jobs module (`Eolent.Jobs`) stores the runs and serves the operations of `spec/jobs.md` section 5 for tenant and host jobs, with holiday overrides and audited run, pause and resume. The minimal sample runs the hub's jobs conformance tests. `eolent job add` (MCP tool `add_job`) writes a job, registers it and adds its manifest entry and run permission.
- **Secret settings and the settings module** (hub ADR 0020, `spec/settings.md`; #240, #242). Secret settings in the kernel, encrypted with a Data Protection key ring that the deployment kit keeps and backs up; the settings module (`Eolent.Settings`) serves the tenant and host settings, and a secret is never returned.
- **Outgoing HTTP calls** (`Eolent.Kernel.Http`, #244): the convention for calling outside services (typed clients, timeouts, retries, allowed addresses), described in `docs/integrations.md`. `eolent client add` (MCP tool `add_client`, #253) adds a typed client of an outside service to a module.
- **Webhooks** (hub ADR 0021, `spec/events.md` sections 9 and 10). `MapEolentIncomingWebhook` (#248) maps a signed incoming webhook outside `/api/`; the webhooks module (`Eolent.Webhooks`, #252) delivers events to tenant and host subscriptions with Standard Webhooks signatures, retries, resend and a prune job.
- **Entity definition version 2 and lookups** (S2; #239, #246, #247, #249, #250, #251). A version 2 definition has fixed values with a default, a reference's plural and a lookup (a short list a tenant manages, with starting rows: `eolent entity add --lookup --row ...`, `module add --lookup`); the kernel runs a module's `ITenantSeed` for every tenant; every generated entity gets API tests of isolation and permission (`<Module>ApiHost`); the MCP tools `add_module` and `add_entity` take `values`, `default`, `lookup` and `rows` (the contract of eolent/eolent#121). `@eolent/web` `0.2.0-alpha.7` writes the screens of version 2.
- **The single-tenant template** (hub ADR 0017; #236, #238, #254). `eolent-app` makes a single deployment by default (`--tenancy single|multi`), the conformance suite runs in both modes, and a single deployment can become multi and keep its data (no product code was needed).
- `eolent new <Name> --auth proxy` (with `--web`) and `eolent web add --auth proxy`: an application behind your own proxy, which signs people in and adds the token (hub ADR 0016 and its guide "Using your company's sign-in and permission services"). The host is the one of `oidc`, with `Authentication:Authority` and `Authentication:Audience` set to the proxy's issuer and audience; the web project is `@eolent/web`'s proxy variant (`createProxySession`, no OIDC client), which needs `@eolent/web` 0.2.0-alpha.7 or later: with an older Eolent version (and no `EOLENT_WEB_PACKAGE`), `--auth proxy` with a web project is refused before anything is written. The MCP tool `new_application` passes `auth` through already; its description names `proxy` once this repository moves to the hub commit that has it.

## 0.2.0-alpha.6 (single-tenant kernel, external groups and grants, the web commands run @eolent/web)

The kernel and the identity module can run a deployment with one built-in tenant and no host principals (hub ADR 0017, steps S1 to S3; conformance follows), and the application template, now `eolent-app`, makes one by default, and a module dependency can be optional (hub ADR 0023). Identity takes roles from the `groups` claim of a token and can ask a company's permission service for grants (hub ADR 0016, #210 to #212). The web commands of the command line run `@eolent/web` of the application's Eolent version, and the `eolent-web` template and the C# screen generator are gone (#206, #207): released together with `@eolent/*` `0.2.0-alpha.6`, which brings the `DataGrid` and the `@eolent/ui` contract. In this repository the Parties and Invoicing copies are frozen; those modules are released from `eolent-parties-dotnet` and `eolent-invoicing-dotnet`. None of the known limitations in [stability](docs/stability.md), section 8, is gone in this release.

**Upgrade from `0.2.0-alpha.5`:**
- Change `EolentVersion` in `Directory.Packages.props` and the version in `.mcp.json` (and `eolentVersion` in `eolent.json`) to `0.2.0-alpha.6`.
- Restore, and commit the `packages.lock.json` files it rewrites (only the Eolent versions change).
- **Schema change** (identity, roles from groups): add a migration (`eolent migrations add GroupRoles`) and apply it; see Added.
- A web project: raise the `@eolent/*` versions in `web/package.json` to `0.2.0-alpha.6` and run `npm install`; then `npm run api:generate` writes the new `src/generated/sortable.ts`. A web project made with `dotnet new eolent-web` keeps working; new ones come from `eolent web add`.
- `TenancyOptions.FixedTenantId` still works but is obsolete (see Changed).
- New applications: `dotnet new install Eolent.Templates@0.2.0-alpha.6`. `dotnet new eolent-app` (and `eolent new`, and the MCP tool `new_application`) now makes a **single** deployment; add `--tenancy multi` (`tenancy: "multi"` for the tool) for the application you got before. An agent prompt or script that called `new_application` without `tenancy` and expects tenants and host operators must pass it now. `dotnet new eolent-saas` still makes a multi one, with a notice, for this release.

The hub documents of the command line tool, and the conformance suite of the tutorial check, move from `eolent/eolent` at `fcfef5c` to `3541f4d` (the hub with the MCP tool `add_job` and `new_application`'s `tenancy`).

### Added

- **Single-tenant deployments, the template** (`docs/plans/single-mode-tenancy.md`, S3).
  - `eolent-app --tenancy single|multi` (single by default): a single application has no tenants module, a built-in tenant whose id is generated into `appsettings.json` (`Eolent:Tenancy`), `Identity:Bootstrap:TenantAdministrators` (`ADMINISTRATOR_EMAIL` in the deployment kit) for its first administrators, and no host operators; with `--auth own` its tokens carry no tenant. Its deployment kit, restore drill, `DEPLOYMENT.md` and `AGENTS.md` follow the mode.
  - `eolent new --tenancy single|multi`.
  - `OpenApiDocument.ServedOperations(services)`: the operations a host serves, so a description written to a file (`--openapi=`, which `eolent web sync` types the client from) leaves out a single deployment's host-only operations as `/openapi/v1.json` does.
  - **From single to multi** (S5). A single application becomes a multi one and keeps its data: the tenants module's bootstrap gets the built-in tenant's id, with no first administrator. The procedure is in the template's `DEPLOYMENT.md`, and `SingleToMultiTests` (identity) proves it on one database: the data is read in multi, nobody is invited twice, and a token without a tenant claim is a host principal's again.
  - `deploy/reference-idp/host-env.sh --single`: the settings of a single host against the reference provider.
  - The MCP tool `new_application` takes `tenancy` (S4; the hub's `tools.v1.json` at the new pin).
  - `docs/single-deployment.md`: a single application made, signed in to and checked by the hub's conformance suite in single mode; `build/check-tutorial.sh` runs it after the tutorial, so CI runs the suite against a multi and a single application (S4).
- **Single-tenant deployments, identity part** (hub ADR 0017; `docs/plans/single-mode-tenancy.md`, S2).
  - The identity module runs without the tenants module, whose dependency is now optional (hub ADR 0023).
  - A token without a tenant claim is a user of the built-in tenant, never a host operator.
  - At startup the built-in tenant's administrator role is ensured, and `Identity:Bootstrap:TenantAdministrators` (e-mail addresses) are invited with it, each only while no principal has the address.
  - Host-operator settings are refused in a single deployment, and `TenantAdministrators` in a multi one.
- **Optional module dependencies** (hub ADR 0023). A manifest dependency may say `"optional": true`: the application starts without it, and when it is installed its version range and order hold as for a required one. `ManifestDependency` gains `Optional`.

- **Single-tenant deployments, kernel part** (hub ADR 0017, `spec/tenancy.md` section 2a; `docs/plans/single-mode-tenancy.md`, S1).
  - **Configuration.** `TenancyOptions.Mode` (`TenancyMode.SingleTenant` or `MultiTenant`, the default) and `BuiltInTenantId`, and `AddEolentTenancy(IConfiguration)`, which reads `Eolent:Tenancy` (`Mode` `Single` or `Multi`, `BuiltInTenantId`, `BuiltInTenantName`, `BaseDomain`, `ReservedLabels`).
  - **Behaviour of a single deployment.** It has one built-in tenant (`BuiltInTenantDirectory`, always active), no tenant resolution (`X-Eolent-Tenant` and the host name are ignored) and no host principals. A token without `tenant_id` is a user of the built-in tenant; one naming another tenant is `401`. Host-only operations (`none` tenancy with a host permission) are neither served (`404`) nor described in the OpenAPI document.
  - **Refused at start-up.** Settings that do not fit together, and the tenants module in a single deployment.
  - **Other additions.** `GET /api/v1/me/access` returns `tenancy` (`single` or `multi`). `ITenancyMode` gives the mode to code that runs without a request.
  - **What is not here yet.** The template and conformance follow in S3 and S4.

- **Grants from an external source** (hub ADR 0016). `Identity:ExternalGrants:CheckUri` and `Identity:ExternalGrants:Mapping` take the ordinary permissions of users and host operators from a company's permission service, asked over HTTP one check at a time; administrators stay the identity module's. A service that cannot answer is `503`, never a pass. The operations that change roles, their grants or role assignments, and an invitation that names roles, answer `409 Eolent.ExternallyManaged` (a new platform code, `EolentException.ExternallyManaged()`).
- **Roles from the groups of a token** (hub ADR 0016, `spec/permissions.md` section 2, assignments from groups). `Identity:GroupRoles:TenantRoles:<group>` maps a group of the token's `groups` claim to a tenant role by name, or `@administrator` for the tenant's administrator role. A token's groups give and take those roles; a role given by hand stays; only a newer token (`iat`) changes anything; a token without the claim changes nothing. While the mapping is on, a token with groups needs an `iat` and may live at most `Identity:GroupRoles:MaxTokenLifetime` (60 s). Changes are audited with a `system` actor that carries `x-component` and `x-group` (`EventContext.ActorExtensions`). `TestTokenIssuer.IssueClaims` takes an `iat` among the claims as the token's issue time. `Identity:GroupRoles:HostRoles:<group>` does the same for host roles, from a host operator's token only. **Schema change:** the identity module adds the columns `FromGroups` and `GroupsOnly` to `identity_role_assignments` and `identity_host_role_assignments` (false for existing rows, which keeps them as given by hand) and the tables `identity_group_roles` and `identity_host_group_roles`: add a migration (`eolent migrations add GroupRoles`) and apply it.

- **The reference identity provider gets `password.sh` and `add-user.sh`** (`deploy/reference-idp`, #233). `./password.sh <login>` copies a test user's password to the clipboard and prints nothing (`--show` prints it, for a person in their own terminal, never for a coding agent); `./add-user.sh <e-mail> [organisation]` adds a person to an existing organisation (default Acme). `bootstrap.sh` names both and says to sign in at the web project.
- **The tutorial runs the conformance suite's host tests.** The hub's host tests now call `GET /api/v1/me/access`, which needs no permission, so a host operator that holds host permissions only can be tested (eolent/eolent#94). The tutorial registers a second host operator without the tenant-switching permission, made with the reference identity provider's new `add-host-user.sh`, and its conformance part now expects 47 tests to pass and 17 to be skipped, not 40 and 9: with the hub at `e9085c5` the suite also has the categories for groups, external grants, bound tenants, imported entities and the single mode, which the tutorial's application does not claim (the tutorial names them).

### Changed

- **The application template is `eolent-app`** (was `eolent-saas`, which stays for one release as the same template with `--tenancy multi` as its default and a notice). `eolent new` uses `eolent-app`, so a new application is a single deployment unless you pass `--tenancy multi`.
- **`HostService` takes `ITenantLookup` last and optional**, and **`TenantCreatedSubscriber` takes `ITenantAdministratorHandover` optional**, so both work without the tenants module. Code that constructs them by hand passes `tenants` as the last argument.
- **`TenancyOptions.FixedTenantId` is obsolete** (hub ADR 0017): a deployment with one tenant uses the single mode instead. The fixed tenant still works, and is removed once every implementation supports the single mode.
- **The web commands run `@eolent/web`** (docs/plans/web-delegation.md, #206 and this change). `eolent web add`, `eolent web sync`, `eolent new --web` and `--ui` on `entity add` and `module add` run `@eolent/web` of the application's Eolent version through npx, the web tooling the Kotlin command line uses too, so both stacks write the same web project and screens. They need Node.js 22.18 or later, and an application on 0.2.0-alpha.5 or later (`EOLENT_WEB_PACKAGE` names a packed `@eolent/web` to run instead). `entity add` writes each entity's definition, `src/<Prefix>.<Module>/entities/<Entity>.json`, which the screens are written from.

### Removed

- **The `eolent-web` template and the C# screen generator.** `Eolent.Templates` no longer installs `dotnet new eolent-web`: use `eolent web add`. A web project made before keeps working; nothing in it changes.

**Upgrade:** for an entity made before definitions existed, run its `eolent entity add` again with the fields it was made with (they are the properties of its class in the module's Domain project, `src/<Prefix>.<Module>/<Prefix>.<Module>.Domain/<Entity>.cs`) before you add an entity that refers to it with `--ui`. The files that are the same are skipped and the definition is written; if a file differs (the fields given are not the entity's, or the file was edited by hand), the command stops before it writes anything and names the file. It needs no migration of its own if the entity had one; the next steps say so.

## 0.2.0-alpha.5 (eolent.json and formatting rules)

A small release. An application made with `eolent new` now names its stack in `eolent.json`, so tools such as the Claude Code plugin can tell a .NET application from a Kotlin one (#199). The repository and the application template get complete formatting rules, which the build and CI enforce (#201, #202). The Kotlin implementation joins this version line with its own `0.2.0-alpha.5`, and `@eolent/web` is released for the first time. None of the known limitations in [stability](docs/stability.md), section 8, is gone in this release.

**Upgrade from `0.2.0-alpha.4`:**
- Change `EolentVersion` in `Directory.Packages.props` and the version in `.mcp.json` to `0.2.0-alpha.5`.
- Restore, and commit the `packages.lock.json` files it rewrites (only the Eolent versions change).
- There is no schema change.
- Optional: add `eolent.json` at the application's root, as the template now writes it: `{ "stack": "dotnet", "eolentVersion": "0.2.0-alpha.5", "name": "<Name>", "database": "postgresql" }`. Without it, the plugin still recognises the application by its `<Name>.slnx`. Raise `eolentVersion` in it together with `EolentVersion` from now on.
- Optional: take the template's `.editorconfig` to get the formatting rules (see Added). The build then fails on layout and naming warnings until `dotnet format` has run.
- New applications: `dotnet new install Eolent.Templates@0.2.0-alpha.5`.

The hub documents of the command line tool move from `eolent/eolent` at `eea5d88` to `4c66a2f`: the MCP tools contract `spec/tooling/tools.v1.json`, ADR 0005/0014 licence text and the release checklist; the conformance suite is unchanged.

### Added

- **`eolent.json` in every new application** (#199): `stack` (`dotnet`), `eolentVersion`, `name` and `database`, the same shape the Kotlin `eolent new` writes. The template check verifies it. The application's `AGENTS.md` says to raise `eolentVersion` with the package version.
- **Formatting rules** (#201, #202): the C# layout (Allman braces, spacing, indentation, `System` usings first) and naming (`_camelCase` private fields and the usual cases) in `.editorconfig`, as warnings that fail the build. CI runs `dotnet format whitespace` and `dotnet format style` with `--verify-no-changes`, for the repository and for a generated application. The `eolent-saas` template carries the same `.editorconfig`.
- **The MCP tools contract is the hub's** (#203): CI compares the approved `tools.v1.json` of `eolent mcp` with the hub's `spec/tooling/tools.v1.json`, which the Kotlin server is checked against as well.

### Fixed

- **The password sign-in of a web project made with `--auth own` moves on to the application** (#200). A correct password left the person on the sign-in form; the form now starts loading the person's access. The OIDC variant is unchanged.
- The entity generator writes `"Other" }` with a space before the closing brace in a generated test, which the new format check requires (#202).

## 0.2.0-alpha.4 (a reference identity provider per clone)

A small release. The reference identity provider of `deploy/reference-idp` gives each folder its own Docker Compose project, so a reset in one clone no longer deletes another clone's data (#196). The `Microsoft.Extensions.*` dependencies of the packages move to 11.0.0 (#177, #179). None of the known limitations in [stability](docs/stability.md), section 8, is gone in this release.

**Upgrade from `0.2.0-alpha.3`:**
- Change `EolentVersion` in `Directory.Packages.props` and the version in `.mcp.json` to `0.2.0-alpha.4`.
- Restore, and commit the `packages.lock.json` files it rewrites: the `Microsoft.Extensions.*` entries move to 11.0.0 (see Changed).
- There is no schema change.
- A reference identity provider started before this release keeps its old project name until its next `./up.sh reset`, which deletes its data (see Fixed).
- New applications: `dotnet new install Eolent.Templates@0.2.0-alpha.4`.

The hub documents of the command line tool are unchanged (`eolent/eolent` at `eea5d88`).

### Fixed

- **Each folder of the reference identity provider has its own Docker Compose project** (#196). Every clone of `deploy/reference-idp` used the project `eolent-idp`, so two clones on one machine shared containers and volumes. A fresh clone mounted another clone's database and failed on its password, and `./up.sh reset` in one clone deleted the other clone's data. An agent dry run of the Claude Code plugin hit exactly this.
  - The first `./up.sh` in a folder now picks `eolent-idp-<8 hex of the folder's path>` and keeps it in `.stack/project`.
  - A stack made before this release keeps `eolent-idp`, so its data stays where it is.
  - `./up.sh` names another running provider, or one whose network was left behind by `docker stop`, instead of failing on port 8080. Two providers still cannot run at the same time.
  - `./up.sh` and `./up.sh reset` refuse a `.stack` copied or moved from another folder while that folder's containers exist. Do not copy `.stack` between clones: after `./up.sh down` the copy cannot be detected.

### Changed

- **`Microsoft.Extensions.DependencyInjection`, `Microsoft.Extensions.DependencyInjection.Abstractions` and `Microsoft.Extensions.Logging.Abstractions` move from 10.0.15 to 11.0.0** (#177, #179). The packages still target .NET 10. An application on .NET 10 gets these three libraries at 11.0.0 through Eolent; CI builds, tests and runs the image of a generated application with them. An application that pins any of them below 11.0.0 gets a downgrade error at restore: raise the pin or remove it.
- The code compiles cleanly with the analyzers of the .NET 11 SDK (CA1860, CA2026; #197). The behaviour is unchanged; the SDK of this repository is still .NET 10.

## 0.2.0-alpha.3 (the CLI for agents, Eolent.Architecture without NetArchTest.Rules and Mono.Cecil)

A small release. The `eolent` command line tool and its MCP server close two gaps that agent dry runs found (#192, #193, with #194), and `Eolent.Architecture` no longer ships an abandoned library to every application (hub ADR 0015). None of the known limitations in [stability](docs/stability.md), section 8, is gone in this release.

**Upgrade from `0.2.0-alpha.2`:** change `EolentVersion` in `Directory.Packages.props` and the version in `.mcp.json` to `0.2.0-alpha.3`, and restore. There is no schema change. Run the architecture tests: they can report violations that were invisible before (see Changed). New applications: `dotnet new install Eolent.Templates@0.2.0-alpha.3`.

The hub documents the command line tool packs for `search_docs` are those of `eolent/eolent` at `eea5d88` (before, `dfd1b83`): ADR 0005 and ADR 0014 amendments, the new ADR 0015, and an update of `using-with-coding-agents`; the conformance suite and the specification did not change between the two.

### Fixed

- **`eolent migrations add` and `migrations apply` restore the host first when it needs it** (#193). A fresh application from `eolent new`, or a host whose `.csproj` is newer than `obj/project.assets.json` (a module was wired in since), made `dotnet ef` fail with "Unable to retrieve project metadata". The commands now run `dotnet restore` on the host in those cases; a host with current assets is left alone, and a failed restore stops before `dotnet ef`. The MCP tools go through the same runner. An agent or script that ran `dotnet restore` itself before migrations can drop that step.
- **`add_entity` and `add_module` refuse a field whose name, type or reference holds a `:`, or a field without a name or type** (#194). These parts become the command line's `name:type:option` text, so a `:` (for example `Invoice:len=5`) added an option the caller had not set as a property, and a missing name or type failed with an exception instead of an error. The tools now answer with an error before the command line runs.

### Added

- **`add_entity` and the fields of `add_module` take a `reference`** (#193): the entity a guid field points to, written as `:ref=<Entity>` on the command line, which keeps all its checks. The approved tool list is extended with the optional property; nothing is renamed or removed. A caller that used the shell route for reference fields can use the tool.

### Changed

- **`Eolent.Architecture` no longer depends on `NetArchTest.Rules` and `Mono.Cecil`.** `TypeRules.Violations` is implemented on `System.Reflection.Metadata` ([hub ADR 0015](https://github.com/eolent/eolent/blob/main/docs/adr/0015-own-compiled-type-check.md)); the signature is unchanged. It finds banned dependencies NetArchTest missed (in `catch` clauses, in lambda and async bodies, in attributes on parameters, and in attribute arguments such as `typeof(X)`), so an architecture test that was green can report a violation after the upgrade, rightly. It throws `ArgumentException` for a dynamic or in-memory assembly. **Upgrade:** an application that used `NetArchTest.Rules` directly and got it only through `Eolent.Architecture` adds its own `PackageReference`; one that pinned `Mono.Cecil` only for it can drop the pin.

## 0.2.0-alpha.2 (the MCP server with NuGet's signature check, supported transitive packages)

A small release. Mainly for applications driven by a coding agent through the `eolent` MCP server: its tools failed on a clean machine when the signature check was on, which the application's `.mcp.json` turns on (found by an agent dry run of the stranger task with the Claude Code plugin). Also a fix for a tenant bootstrap race between instances that start together (#188), a fix to the OpenAPI description of PATCH bodies, and `.ProducesProblem(status)` for an operation's own error statuses (#186). The web kit (`@eolent/*` on npm) is released with the same version and no change. The command line tool carries the hub documents of `eolent/eolent` at `dfd1b83` (before, `90c4c97`): ADR 0005 and ADR 0014 amendments; the conformance suite and the specification did not change between the two.

**Upgrade from `0.2.0-alpha.1`:** change `EolentVersion` in `Directory.Packages.props` and the version in `.mcp.json` to `0.2.0-alpha.2`, and restore. There is no schema change and nothing in the source changes. Optionally add the transitive pins of the `eolent-saas` template (below) to `Directory.Packages.props`; the Eolent packages bring four of them already. New applications: `dotnet new install Eolent.Templates@0.2.0-alpha.2`.

### Fixed

- **The MCP server no longer passes NuGet's signature check on to the programs it starts** (#187). An application's `.mcp.json` sets `DOTNET_NUGET_SIGNATURE_VERIFICATION=true` for `dnx`, so that the download of `Eolent.Cli` is checked. The server passed the variable to every `dotnet` command its tools run (`add_entity`, `add_module`, `add_migration`, `sync_web_client` ...), and a restore with the check on fails with `NU3037`/`NU3028` on packages signed long ago with a timestamp whose certificate chain macOS distrusts. `eolent mcp` now removes the variable for the programs it starts; the commands run from a shell pass the person's own environment on unchanged.
- **`TenantProvisioner` threw a conflict for the tenant it was asked to ensure, when another instance created it at the same moment.** `FindAsync` reads the tenant by slug and, when that finds nothing, by id; the two reads are not one snapshot, so a tenant committed between them was found by id only and reported as "exists with another slug (\"x\") than the configured \"x\"", with the same slug twice. `TenantsBootstrap` then failed the start of every instance but one when several started together on an empty database (seen in the CI of the RealWorld example application, `BootstrapTests.Concurrent_starts_make_one_moderator...`). A tenant with the wanted id and exactly the wanted slug is now the wanted tenant, whichever read finds it; the same id under another slug is still a conflict.
- **The OpenAPI description of a PATCH no longer lists required properties in any body.** A PATCH reads every content type it accepts as a JSON Merge Patch, so a partial body is valid in `application/json` as well as in `application/merge-patch+json`; before, only the merge-patch body dropped the `required` list, and a client generated from the description had to send every field with `application/json`. The descriptions of hosts with PATCH operations that accept both types change (in the ERP sample, 14 bodies); the API itself does not.

### Changed

- **Old transitive packages are pinned to supported versions** (#189). `Microsoft.Extensions.Http`, `.Logging`, `.Configuration` and `.Configuration.Binder` came at 3.1.0 (out of support since December 2022) through the JSON Schema validator, and are now 10.0.15; the pins make them dependencies of the Eolent packages, so applications get them too. `Mono.Cecil` 0.11.3 → 0.11.6 (through `NetArchTest.Rules`, tests only). The `eolent-saas` template pins the same and `System.CodeDom` 10.0.15 (6.0.0, out of support since November 2024, came through `Microsoft.EntityFrameworkCore.Design`). Also: `Npgsql.EntityFrameworkCore.PostgreSQL` 10.0.4; `Microsoft.NET.Test.Sdk` 18.12.0 and `xunit.runner.visualstudio` 4.0.1 (it still runs xUnit v2 tests: the same 1401 tests are discovered); in the template `Npgsql.OpenTelemetry` 10.0.4 and `OpenTelemetry.*` 1.21.0.

### Added

- **An error status an operation answers beyond the standard ones** (for example the `410` of a link that can be used once) is declared on the endpoint with `.ProducesProblem(status)` and is described as a problem response (`application/problem+json`, the `Problem` schema), with the operation's summary as its description. A `4xx` declared with `Produces<T>(status)` keeps the schema of its type, and one declared with `Produces(status)` is described with no body. A status the kernel already describes for that operation (each of 400, 401, 403, 404, 412, 428, 422 and 503 only where it applies: 400 for a list, a path parameter or a tenant-scoped operation, for example) keeps the kernel's description; an operation with no summary gets "The request failed.", so give an operation that declares an error status a summary that says when it happens. Before, every declared `4xx` was left out of the description, so the description of an endpoint that declares one changes (none here does).

## 0.2.0-alpha.1 (the kernel without the sales modules)

The kernel release of the add-on split ([hub ADR 0013](https://github.com/eolent/eolent/blob/main/docs/adr/0013-add-on-modules.md)). `Eolent.Parties*` and `Eolent.Invoicing*` are not in it: their `0.2.0-alpha.1` comes from their own repositories (`eolent-parties-dotnet`, `eolent-invoicing-dotnet`), built against this release. The kernel, the platform modules and the HTTP contract are unchanged since `0.1.0-alpha.2`; the web kit (`@eolent/*` on npm) is released with the same version, without `@eolent/parties` and `@eolent/invoicing`. The command line tool carries the hub documents of `eolent/eolent` at `90c4c97` (before, `c507ba4`), which adds ADR 0013 and the module catalog among others; the conformance suite and the specification did not change between the two. None of the known limitations of [stability](docs/stability.md), section 8, is gone in this release.

**Upgrade from `0.1.0-alpha.2`:** change `EolentVersion` in `Directory.Packages.props` to `0.2.0-alpha.1` and restore; there is no schema change and nothing in the source changes. An application that references `Eolent.Parties*` or `Eolent.Invoicing*` does not take this release yet: it keeps `EolentVersion` at `0.1.0-alpha.2` (those two stay at `0.1.0-alpha.1`, the last version published from here, which works with the `0.1.0-alpha.2` kernel) and does not mix them with the `0.2` kernel. When their `0.2.0-alpha.1` is published from the new repositories, it moves the kernel and them to `0.2.0-alpha.1` in one change. New applications: `dotnet new install Eolent.Templates@0.2.0-alpha.1`.

### Added

- **Test packages for add-on modules** ([hub ADR 0013](https://github.com/eolent/eolent/blob/main/docs/adr/0013-add-on-modules.md)), all three for tests only and NuGet development dependencies, so nothing built on a project that references them carries them:
  - `Eolent.Kernel.Testing`, the test token issuer, is now published. Before, it was used here by project reference only.
  - `Eolent.Kernel.Testing.Data.PostgreSql` (new): `PostgreSqlTestServer`, a PostgreSQL in Docker with a database per test.
  - `Eolent.Kernel.Testing.Data.SqlServer` (new): `SqlServerTestServer`, the same for SQL Server. It depends on the optional `Eolent.Kernel.Data.SqlServer` and so brings its two Microsoft-licensed binaries, which hub ADR 0005 accepts in this test package too.

  The kernel's own data tests run on these servers.

### Changed

- **The `eolent-saas` template's `.mcp.json` starts the MCP server through `dnx`** (`dnx Eolent.Cli@<version> --yes mcp`, with `DOTNET_NUGET_SIGNATURE_VERIFICATION=true`) at the application's Eolent version, instead of `eolent mcp`, which needed a global install of the tool. The template's `AGENTS.md` and `CLAUDE.md` say to raise that version together with `EolentVersion`, and to use `eolent mcp` from an installed tool when the packages come from a local feed. **Upgrade:** none needed; an application generated before can keep its entry, or take the new one from a freshly generated project.

## 0.1.0-alpha.2 (second alpha)

The version of the `Eolent.*` packages that fixes the template package of `0.1.0-alpha.1` (below). The kernel, the modules and the HTTP contract are unchanged; the web kit (`@eolent/*` on npm) is released with the same version, because a generated web project asks npm for the kit at the version of the tool that made it. **Upgrade from `0.1.0-alpha.1`:** change `EolentVersion` in `Directory.Packages.props` to `0.1.0-alpha.2` and restore; there is no schema change and nothing in the source changes. New applications: `dotnet new install Eolent.Templates@0.1.0-alpha.2`.

### Changed

- **`Eolent.Parties*` and `Eolent.Invoicing*` are no longer packed from this repository.** They become add-on modules with repositories of their own (`eolent-parties-dotnet`, `eolent-invoicing-dotnet`; [ADR 0013](https://github.com/eolent/eolent/blob/main/docs/adr/0013-add-on-modules.md)). Their package ids do not change. `0.1.0-alpha.1` was the last version published from here, and their next version, `0.2.0-alpha.1`, will come from the new repositories. `0.1.0-alpha.1` itself is on nuget.org and contains them, and stays there. Until the new repositories exist, the code stays here and is built and tested as before. The version in `Directory.Build.props` moves to `0.2.0-alpha.1` with the next kernel release. **Upgrade:** none for now. An application that references them keeps `0.1.0-alpha.1` until the `0.2` add-ons are released, and taking those will also need the `0.2` kernel.

### Fixed

- **`Eolent.Templates` `0.1.0-alpha.1` packed `Dockerfile` and `Caddyfile` as folders.** The template files with no extension (`Dockerfile` of `eolent-saas` and `eolent-web`, `deploy/Caddyfile`, `Caddyfile`) were stored in the package at doubled paths (`content/eolent-saas/content/Dockerfile/content/Dockerfile`), so `dotnet new eolent-saas` and `eolent-web` from the published package wrote **folders** named `Dockerfile` and `Caddyfile`, and no image or Compose build of a generated application worked until they were fixed by hand. The pack now puts every file at the path it has in the template folder, and `build/check-packages.py` compares the template package with the folders, so a file cannot be packed anywhere else again; `build/check-templates-external.sh` installs the templates from the packed package (before, from the folders, which is why the fault was not seen). **Upgrade:** none needed beyond installing a version with the fix (`dotnet new install Eolent.Templates@<version>`); an application that was generated from the broken package and fixed by hand has nothing to change.
- **The `eolent-saas` template's `AGENTS.md` said the packages are not published.** It told the agent or the person to build a feed folder, a source mapping and kit tarballs before the first image build. The packages are on nuget.org and npm, so that section now says nothing needs preparing and keeps the feed and tarball steps only for packages you build yourself; the template's `DEPLOYMENT.md` and the comments of its `Dockerfile`s say the same.

## 0.1.0-alpha.1 (first public alpha, published on nuget.org)

**The first version to be published.** `0.1.0-alpha.1` is the version of the `Eolent.*` packages that the first publication carries (the repository carried `0.1.0-alpha.0` before, which was never released). It is an alpha: anything may change in any release, every breaking change is recorded here, and [docs/stability.md](docs/stability.md) says what an alpha promises. **Read section 8 of that page first: it lists what this alpha does not have or decide yet.**

What it contains: the kernel (`Eolent.Kernel*`: modules, tenancy, permissions, the outbox, audit, validation, the data layer on PostgreSQL and SQL Server), the platform modules (`Eolent.Identity`, `Eolent.Tenants`, `Eolent.Audit`, `Eolent.Localization`, each in its layer packages), the sales modules `Eolent.Parties` and `Eolent.Invoicing`, `Eolent.Architecture` (the architecture rules as a package), the `eolent` command line tool (`Eolent.Cli`, with the hub documents and the API reference inside) and the `dotnet new` templates (`Eolent.Templates`: `eolent-saas`, `eolent-web`, `eolent-module`).

### Breaking changes

There is no published version to break, so none of the changes below breaks an application that uses a release. They are listed because the version in `Directory.Build.props` was already `0.1.0-alpha.0` while the work was done: a change that breaks an application written against the previous commit is listed here from now on, with the surface it belongs to (the names in the table of `docs/stability.md`).

- **The HTTP contract, permissions (the identity module): a grantor gives only what they hold** (finding S1 of the first security review; [ADR 0011](https://github.com/eolent/eolent/blob/main/docs/adr/0011-grants-within-the-callers-permissions.md), spec/permissions.md section 2). `POST /api/v1/roles/{roleId}/grants`, `PUT /api/v1/users/{userId}/roles/{roleId}` and `POST /api/v1/users` with `roleIds` now answer `403 Eolent.PermissionNotHeld` (one error item per permission) unless the caller holds every permission that is given; the administrator role needs a caller who holds every tenant permission, in practice an administrator, and so does taking it from a user. The refusal is audited as a denied attempt. **Upgrade:** a role manager who is not an administrator needs the permissions it delegates, in addition to `Identity.Roles.Grant` and `Identity.Users.AssignRoles`; administrators are not affected; there is no schema change. A change of what a caller holds takes effect within the cache of effective permissions (30 seconds by default, at most 60), so a role manager who has just been given the delegated permissions may be refused for that long, and a grantor who has just lost a permission may still give it for that long. The same rule binds the host-level roles: `POST /api/v1/host/roles/{roleId}/grants`, `PUT /api/v1/host/operators/{operatorId}/roles/{roleId}` and `DELETE` of the host administrator role (a caller must hold every host permission, in practice a host administrator); `IdentityService` and `HostService` take an `IPermissionChecker` and an `ICallerAccessor` (the module registers them, so only code that constructs them by hand changes), and a call without a current caller is refused; the bootstrap of the first host operator is exempt. **Upgrade for host role managers:** a host operator who manages host roles or operators and is not a host administrator needs the host permissions it delegates, in addition to `Identity.HostRoles.Manage` and `Identity.HostOperators.Manage`, or it is refused with `403 Eolent.PermissionNotHeld`; the check comes before the "already assigned" case, so a script that re-assigns a role it cannot fully give is refused too; and the cache lag above applies to host operators as well (a host operator who has just been given the delegated host permissions may be refused for up to the cache time).

### Added

- The `eolent-saas` and `eolent-module` templates carry a `CLAUDE.md` that imports their `AGENTS.md` (`@AGENTS.md`), so Claude Code and other coding agents follow the same rules; the application's one adds the notes that are specific to Claude Code (the project-scoped MCP server approval, the checks that fail fast).
- `eolent entity add --ui` writes a complete Czech block next to the English one: the sentences (nothing yet, changed meanwhile, remove this record) are translated, and the entity's own words (title, menu entry, field labels) are written out in English at the top of the block, marked, to be translated by the application.
- The web template has the screens of the platform from the start (users and roles, the audit log, and for host operators the tenants): the template depends on `@eolent/identity`, `@eolent/tenants` and `@eolent/audit` and registers them after the application's own modules. An application that moves to this version gets new menu entries for the people who hold the permissions; a screen of its own at one of their paths wins, with a warning in the browser's console. The checks that generate an application compare the host's platform operations with the description the kit ships.
- The deployment kit of a generated application (image, compose, backup and restore drill, deployment guide), the getting started page and the ticket-tracker tutorial, the stability policy.
