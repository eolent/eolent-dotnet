# The module manifest: errors, messages, settings and an outside service's date-times

What a module's `module.json` (in its `Api` project) can declare beyond what `eolent entity add` writes. The full schema is in `search_docs` (`eolent-docs/schema/module.schema.md`, one section per definition: `error`, `localization`, `setting` ...); the rules are the hub's `spec/localization.md` and `spec/settings.md`.

## An error of the module, with its message

A refusal that a client must tell apart from others (a booking that is confirmed already, a name that is taken) is a code of the module, declared in `errors`, with a message in the module's resource files. Here a `409` with one argument:

```json
"errors": [
  {
    "code": "Booking.Bookings.AlreadyConfirmed",
    "status": 409,
    "description": "The booking was confirmed before.",
    "arguments": [ "reference" ]
  }
],
"localization": {
  "defaultCulture": "en",
  "resources": [ "i18n/en.json", "i18n/cs.json" ]
}
```

`i18n/en.json` beside `module.json` (and `cs.json` with the same keys, or fewer):

```json
{
  "Booking.Bookings.AlreadyConfirmed.Title": "The booking is confirmed already",
  "Booking.Bookings.AlreadyConfirmed.Detail": "The booking {reference} was confirmed before; it cannot be confirmed again."
}
```

The `Api` project embeds them under the path the manifest lists:

```xml
<EmbeddedResource Include="i18n\**\*.json" LogicalName="i18n/%(RecursiveDir)%(Filename)%(Extension)" />
```

The use case throws it with the argument's value:

```csharp
throw EolentException.Of("Booking.Bookings.AlreadyConfirmed", 409, ("reference", booking.Reference));
```

The answer is a problem details body with the code, the `title` and `detail` in the caller's language, and `reference` as a property of its own, so a client can show its own text.

- The code starts with the module's PascalCase name; every key of a resource file does too.
- Every code in `errors` needs its `.Title` in the file of `defaultCulture`; `.Detail` is optional. A key in another culture's file must also be in the default one.
- A `.Detail` uses only the arguments its code lists in `arguments` (names in camelCase).
- The host checks all of this when it starts and does not start while a rule is broken; the message names the module and the key.

## Setting value types and how they are read

`ISettings.GetAsync<T>(name)` reads a declared setting; reading it as another type throws. Without a value at any level the manifest's `default` applies, then the type's default.

| `valueType` | Read as | Without a value or default |
| --- | --- | --- |
| `boolean` | `bool` | `false` |
| `integer` | `long`, or `int` when it fits | `0` |
| `number` | `double` | `0` |
| `string` | `string` | empty |
| `secret` | `string`, decrypted; scope `global` or `tenant`, no `default`; the API never returns it | empty |

There is no date or decimal setting type: keep such a value in a `string` and parse it where it is read. A setting that turns a header of an outside call on is a `boolean` (`ConditionalHeaders` of `EolentHttpClientOptions`; `search_docs` finds it).

## A date-time of an outside service, with its offset

A supplier often sends the local time of a place with its offset (`2026-12-20T09:00:00+01:00`, the start of a tour). A `datetime` field (`DateTimeOffset`) keeps the instant, not the offset (PostgreSQL stores it in UTC), so the local time the supplier showed is lost. Keep it as the supplier sent it, and a date beside it for filtering:

```bash
eolent entity add Availability --module Booking --field 'startsAt:string:required' --field 'startDate:date:required'
```

- `startsAt` is the text as sent (ISO 8601 with its offset). Values of one place sort as written; do not compare the texts of two places with different offsets.
- `startDate` is the local date of that text (`2026-12-20`), written by the code that stores `startsAt`; lists filter and sort by it.
- Parse the text with `DateTimeOffset.Parse(..., CultureInfo.InvariantCulture)` where an instant is needed (to compare with now, to schedule a job).
