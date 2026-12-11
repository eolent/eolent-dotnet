# Secrets in an application

| The secret | Where it lives |
|---|---|
| A value the deployment needs to start (database password, identity provider keys) | environment variables or the platform's secret store |
| One value per deployment or tenant, set by an operator (an outside service's API key) | a [secret setting](integrations.md): `valueType` `secret` in the manifest |
| One value **per record** (a password per source system, a token per environment) | a protected column of the module's table, below |

The contract is `spec/settings.md` sections 2 and 2a of the hub (ADRs 0020 and 0026).

## A secret per record

The webhooks module is the working example (`WebhookSecrets`, `WebhookAdministration`, `WebhookDispatcher`).

For a new entity the command line writes all of the below: `--field apiPassword:secret[:required]` on `eolent entity add` and `module add`. The name ends in `Password`, `Secret`, `Token`, `ApiKey` or `PrivateKey`, and `--ui` is refused, because the web screens have no write-only input yet. The steps below are for an entity that exists.

### 1. The column

A `string` property on the entity, with no length limit or one that fits the protected text, which is much longer than the secret (a 44 character secret becomes about 200 characters; allow `4/3 × (UTF-8 bytes + 100)` and round up). The key of the entity is a `Guid`. Give the property a name that ends in `Password`, `Secret`, `Token`, `ApiKey` or `PrivateKey`, **and** list it in the entity's `sensitiveProperties` in `module.json` (camelCase, as in the API):

```json
{ "name": "Source", "auditing": true, "sensitiveProperties": ["password"] }
```

The audit log then records a change of it as `redacted`, and an event that carries it is refused.

### 2. Declare and register the column

In the module's Infrastructure layer:

```csharp
public static class SourceSecrets
{
    // module, entity, property of the mapped class, table, id column, tenant-scoped
    public static readonly SecretColumn Password = new("billing", "Source", "Password", "billing_sources", "Id", true);
}
```

In the module class:

```csharp
services.AddEolentSecretColumn(SourceSecrets.Password);
```

This also registers the module's secret storage, so a Production host refuses to start without a kept key ring, and the host needs `AddEolentDataProtection(configuration)`.

### 3. Write and read through `RecordSecret`

```csharp
source.Password = secrets.Protect(SourceSecrets.Password, source.Id, password);
// ...
var password = secrets.Reveal(SourceSecrets.Password, source.Id, source.Password); // null when it cannot be read
```

The purpose names the module, the entity, the property and the record's id, so a protected text copied to another row or column cannot be read there. Moving a value between columns therefore means revealing it and protecting it again. `Reveal` returns null and logs the row's id and the property when the key is gone or the text is damaged; answer that as "set it again".

### 4. The API

- The value is accepted on a write (`400 Eolent.Validation` when empty) and **never returned**: not by a read, a list, a search or an export. A read shows `isSet` or the time it was set.
- Never put it into an event's `data`, a log, a trace or an exception message.
- Deleting the row deletes the secret. A copy or clone of a row leaves it unset.

### 5. Rotating the key ring

Install the settings module and run the scheduler (`AddEolentJobs`, the jobs module). `Settings.Secrets.Reencrypt` (each active tenant) and `Settings.HostSecrets.Reencrypt` (host rows) rewrite every registered column after the settings tables, so an old key can be removed once no value uses it. A rewrite does not change the row's version. A value that cannot be read is left and logged with its id.

The key ring is the single point of failure: back it up with the database (see the deployment kit), kept apart from the dumps.

### Moving an existing column

Give the column the purposes it was written under, as `LegacyPurposes`. Values are read under the record purpose first and then under each of those; the jobs rewrite what only a legacy purpose reads, and the host warns at start-up while any row (of any tenant) is on one. While a legacy purpose exists, a legacy text copied between rows still decrypts. Remove it in a later release, and only after the warning is gone everywhere; the release notes must say so, because a row still on it then is unreadable. A suspended tenant's rows are rewritten only after it is active again.

The check costs something: while a column lists a legacy purpose, every start of every instance reads and decrypts all its rows, in the background and in pages of 200, also when none is left on it (only decrypting tells which purpose a value is on). Removing the legacy purpose ends it.

### Tests to have

Round trip; a text copied to another row does not decrypt; re-encryption after a key change; the value absent from the list, the audit entry, the events and the log.
