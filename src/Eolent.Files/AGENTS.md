# The files module (`Eolent.Files`)

Stores the files that other modules attach to their records (hub ADR 0029, `spec/files.md`). It has **no endpoints**: the module of the record declares them, checks the record with its own rules, and calls `Eolent.Files.Application.IRecordFiles`.

- **Install** with `builder.AddModule(new FilesModule(configuration))` next to `AddEolentData`, `AddEolentSettings()`, the audit module and `AddEolentAudit()`; migrations create `eolent_files` and `eolent_file_contents`. Outside Development the host does not start without `Eolent:Files:Folder`, a folder on a volume that is backed up with the database.
- **A file is found by its record and its id**, never by the id alone (`FileOwner(type, id)`, the type is the audit resource type: `Contracts.Contract`). `IRecordFiles` checks the tenant and the record, **not a permission**: code that acts for a signed-in person first reads the record with that person's permissions.
- **Adding and removing join the caller's unit of work**: nothing is there until the caller commits. Where a module deletes the row of a record it calls `RemoveAllAsync(owner)` in the same unit of work; for a soft delete it does not, because a restored record has its files back.
- **Every opening writes a `read` audit entry** in a transaction of its own before the content is released; when that fails, nothing is opened (503). Never add a way around `OpenAsync`.
- **Order**: the content is stored completely and flushed, then the row. Content stays 7 days after its file was removed, counted from `RemovedAt` in `eolent_file_contents`, because a backup takes the database first and the content second. `FileCleanup` removes it then, and the content of failed uploads. When the database knows no content at all it removes nothing: that is more likely the wrong database.
- **Never** put a storage key, a checksum or content into an event, audit entry, response or log line; never use the given name as a path.
- **Extension points**: `IFileStore` (where content is) and `IFileScanner` (an antivirus; every registered one must accept).
- **Operator settings**: `Files.Upload.MaxBytes`, `Files.Upload.AllowedTypes`.
- **Tests**: `tests/Eolent.Files.Tests` (names, types, the folder, the start) and `tests/Shared/FilesContract` (PostgreSQL and SQL Server).
