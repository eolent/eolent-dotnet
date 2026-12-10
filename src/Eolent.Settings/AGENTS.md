# AGENTS.md: the settings module

The settings module stores the values of the settings that installed modules declare in their manifests (spec/settings.md of the hub, ADR 0020 for secret settings) and serves the operations of section 3. The plan is `docs/plans/integrations-i3.md`.

## What it owns

- `SettingValue` (tenant-scoped, table `eolent_setting_values`): a tenant's value, or a user's within a tenant (`UserId`, the nil UUID for the tenant's own value, so the unique key `(TenantId, Name, UserId)` holds no NULL).
- `HostSettingValue` (`tenancy` none, table `eolent_host_setting_values`): the deployment's values (the global level).
- `EfSettingStore`, the `ISettingStore` of the kernel's `ISettings` (it replaces the in-memory one when the module is installed). A write is saved at once through the unit of work of the scope, together with its audit entry.
- The jobs `Settings.Secrets.Reencrypt` (per tenant) and `Settings.HostSecrets.Reencrypt` (host): they write values protected with an older key of the key ring again with the current key, and then the secret columns that modules registered (`SecretColumn`, `docs/secrets.md`; a module without this module installed has no re-encryption). They run where the host runs the scheduler.

## Rules

- **A secret's value never leaves `ISettings`.** The store sees the protected text only (`ISecretProtector`, purpose = the setting's name); the operations show `isSet` and `updatedAt`, never `value`; the audit entry's change at `/value` is `redacted`; no log line, exception message or event holds it.
- **Audit is the module's own.** The rows implement `IAuditedByModule`, so the data layer does not record them; the store records an `update` of `Settings.SettingValue` or `Settings.HostSettingValue` whose resource id is the setting's name, with one change at `/value` (`AuditChange.Created`, `Changed`, `Removed`, or `Secret`).
- Tenant and user values are read and written in the tenant they belong to (`AmbientTenantContext.Use`), never across tenants; the tenant operations never show a setting with scope `global`, and the host operations are host-only (hidden in a single deployment).
- The operations are declared with `EolentOperation`; `module.json` `operations` are generated from them (`EOLENT_UPDATE_MANIFESTS=1` on the module's tests).

## Wiring

`builder.AddModule(new SettingsModule())`, `services.AddEolentSettings()`, `services.AddEolentDataProtection(configuration)` (the key ring: `Eolent:DataProtection:KeysPath` in Production), `AddEolentData`, `AddEolentAudit()`; map with `endpoints.MapEolentSettings()`. The application's migrations create the two tables (the context applies `SettingsModel`).

## Tests

`tests/Eolent.Settings.Tests` (the operations through the pipeline, the manifest) and `tests/Shared/SettingsContract` on PostgreSQL and SQL Server (levels, tenants, protected storage, re-encryption).
