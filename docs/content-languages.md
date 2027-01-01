# Texts of a record in several languages

The contract is the hub's `spec/content-languages.md` (ADR 0054). The plain property always holds the main language; other languages are stored apart, in one table of the kernel, `eolent_translations`.

## Turning it on

1. In the module's manifest, depend on `localization` and list the properties: `"translatedProperties": ["name", "description"]`. Only a text property that is no key, code, enumeration, secret or sensitive one.
2. In the module class: `services.AddEolentTranslations<Product>("catalog", "Product")`.
3. Add a migration.

The tenant chooses the languages with the setting `Localization.ContentLanguages`, the main one first, for example `cs,en,de`.

## In the operations

The operations of the module find the record as they always do (tenant, record access, soft delete) and then call `ContentTranslations`:

| Operation | Call |
|---|---|
| create | `ApplyAsync(record, body, TranslationWrite.Merge, …)` after the record is added |
| update (merge patch) | the same; set the record's time of change when it returns true, and publish the update event |
| replace (`PUT`) | `ApplyAsync(record, body, TranslationWrite.Replace, …)` |
| read of one, and the answers of the writes | `ReadAsync` for `translations`; with `ContentLanguageQuery.Read(request)`, `LocalizeAsync` for `localized` |
| list | `LocalizeAsync` for the page, naming the properties the list does not have; `SearchAsync` for `q` |

Declare the parameter with `.AcceptsContentLanguage()`. The request types have a `JsonElement? Translations` property, so that an import row may state them as a create request does.

`eolent_translations` follows the record: its rows are removed with a hard delete or a purge in the same unit of work, their changes are items of the record's audit entry, and a change of a text gives the record a new version.

## Imported entities

The other application's table holds no version of the translations: add `await translations.VersionPartAsync(record, …)` to the parts of `RowVersions.Combine`.

## Not included

A load writes the main language only. Screens are the module's own.
