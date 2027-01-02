using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Eolent.Cli;

/// <summary>
/// The commands of <c>eolent</c>. Exit codes: 0 done, 1 a step failed, 2 the command line is wrong. With <c>--json</c> the only output on stdout is one <see cref="Report"/>; with <c>--dry-run</c> nothing is changed
/// and the report lists what would be done.
/// </summary>
public sealed partial class CliApp(IProcessRunner runner, TextWriter output, Hosting.HostingEnvironment? hosting = null)
{
    /// <summary>
    /// The runner of the MCP server (<c>eolent mcp</c>): a real runner that drops the signature variable, because the
    /// server's environment comes from an application's <c>.mcp.json</c>, which sets it for <c>dnx</c> only. A test's own
    /// runner is used as it is.
    /// </summary>
    internal static IProcessRunner ServerRunner(IProcessRunner runner)
        => runner is ProcessRunner ? new ProcessRunner { DropsSignatureVerification = true } : runner;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private const string Usage = """
        eolent new <Name> [--eolentVersion <version>] [--tenancy single|multi] [--here] [--web]
            Creates an application from the eolent-app template (needs: dotnet new install Eolent.Templates) in a new folder <Name>; --here makes it in the current folder instead (which may hold hidden files such as .git and the files of a repository: README*, LICENSE*, LICENCE*, COPYING*, NOTICE*, CODE_OF_CONDUCT.md, CONTRIBUTING.md and SECURITY.md, and nothing else; none of them is changed, and an existing README.md is kept instead of the application's own; any other file that the template also writes, such as .gitignore, stops the command, because the template never overwrites; the name still names the projects);
            --web (give it last) also creates its web project, with @eolent/web (see web add).
            [--auth oidc|own|proxy] chooses how people sign in: --auth own makes a host that issues and checks its own tokens (HS256, Tokens:SigningKey; AddEolentOwnTokens) for the accounts of the application: no identity provider, no identity module, a grant store of your own, a development token (--mint-token),
            and a deployment kit that asks for TOKENS_SIGNINGKEY instead of the identity provider's settings. The default, oidc, signs people in at an external identity provider. With --web the web project signs in with a password form
            over the application's own login (a login endpoint is yours to write). --auth proxy makes the host of oidc, whose Authentication:Authority is the issuer of your proxy in front of the application (it signs people in and adds
            the token), and with --web a web project that signs in at that proxy and holds no token (hub guide "Using your company's sign-in and permission services").
            [--tenancy single|multi] chooses the deployment mode (hub ADR 0017): single (the template's default) is one organisation's application, with one built-in tenant, no tenants module and no host operators; multi is a platform
            for many tenants, with the tenants module, tenant resolution and host operators.
        eolent web add [--eolentVersion <version>] [--auth oidc|proxy]
            Creates the web project (web/) of an existing application: with the password form when the host issues its own tokens, else signing in at the identity provider (oidc, the default) or at your proxy (--auth proxy). The web commands and --ui run @eolent/web of the application's Eolent version (0.2.0-alpha.5 or later) through npx: they need Node.js 22.18 or newer;
            EOLENT_WEB_PACKAGE names a packed @eolent/web to run instead.
        eolent web sync [--host <Host.csproj>]
            Has the host write its OpenAPI description (the host runs with --openapi and exits), then @eolent/web copies it to web/openapi/v1.json and generates the typed client from it. Needs npm install in web/.
        eolent module add <Name> --entity <Entity> [--plural <Plural>] [--field name:type[:required|:<length>|:precision=P,S|:ref=Entity|:values=A|B|C[:default=A]|:group=Title]]... [--lookup [--row Code[=Name]]...] [--no-create] [--no-update] [--prefix <Prefix>] [--external true|false] [--host <Host.csproj>] [--ui] [--import|--no-import]
            Creates a module from the eolent-module template and wires it into the host (reference, using, registration, endpoints). --field gives its first entity its fields, as for `entity add` (default: one required text field, name);
            --external true is a module with the application's own prefix, outside the Eolent. namespace (the default outside the eolent-dotnet repository). --ui also writes the screens of its first entity in the web project. --no-create / --no-update make its first entity without the native create or update, as for `entity add` (a mirror that a sync writes).
        eolent entity add <Entity> --module <Module> [--plural <Plural>] [--field name:type[:required|:<length>|:precision=P,S|:ref=Entity|:values=A|B|C[:default=A]|:group=Title]]... [--lookup [--row Code[=Name]]...] [--prefix <Prefix>] [--ui] [--web <folder>] [--delete [--hard-delete] [--delete-permission <Name>]] [--no-create] [--no-update] [--key <field> [--key-within <parent field>]] [--server <field>]... [--number <Field>] [--sortable <field>]... [--filterable <field>]... [--attachments] [--history] [--owned person|department] [--bulk] [--import|--no-import] [--lines-of <Record> [--total name=a*b]]
            Adds an entity to an existing module: its files in all layers, its registration and endpoint mapping, its permissions and the manifest. Fields: string, text (long text, up to 40000 characters, default 20000), int, long, decimal, bool, date, datetime, guid, json (a JSON object of any shape, at most 20000 characters or the length given, up to 40000: left out of the items of a list, never sorted or filtered), secret (a value that is written and never read back: its name ends in Password, Secret, Token, ApiKey or PrivateKey, required is its only option, and --ui is refused)
            (default: name:string:required). group=Title puts a field into a section of that title on the form and the record page (group=Billing address, quoted in a shell; fields of one title are one group, the rest come first). A row is named in lookups by the first required string field, else the first optional one, else the --key when it is a number, else a short id (the last 8 hex digits of its id). Does not create a migration.
            --number <Field> (entity add) numbers every new record from a gap-free series of the tenant: a read-only text such as 000001 that names the record; no request holds it.
            values=A|B|C gives a string field a fixed list of codes the code relies on (a status: values=Open|InProgress|Closed, quoted in a shell), default=A the value a new row takes; a list a tenant manages is a lookup: --lookup makes an entity with the fields name, code and sortOrder, a list that sorts by sortOrder and starting rows (--row Low --row 'Urgent=Very urgent', sortOrder 10, 20, ...) that the module adds to every tenant, and a ref= to it is a select of all its rows.
            Every entity gets its definition for the web project, src/<Prefix>.<Module>/entities/<Entity>.json. --ui also writes the screens of the entity (list, create form, detail, texts, tests) into the web project (web/, or --web <folder>)
            from that definition, with @eolent/web, and registers them; it needs the web project (eolent web add) and writes files only: run `eolent web sync` and the web project's tests afterwards.
            --delete also writes the delete operation: DELETE /api/v1/<plural>/{id} with If-Match, the <Module>.<Plural>.Delete permission, the service's DeleteAsync and the store's Remove, with their tests. With --ui the detail of the entity also gets a Remove button (a question first, If-Match, a stale notice) shown to a person who holds that permission.
            The delete keeps the row, hidden, until it is restored or purged (soft delete, hub ADR 0039): the class implements ISoftDeletable (a migration adds IsDeleted, DeletedAt and DeletedBy), the entity gets the permissions <Module>.<Plural>.Restore and .Purge with POST .../{id}/actions/restore and .../actions/purge, and its list answers filter[deleted]=true to a person who holds one of them.
            --hard-delete removes the row for good instead, as releases before this one did (no restore, no purge, no deleted list); it needs --delete.
            --delete-permission <Name> gates the operation, the manifest row and the button by <Module>.<Plural>.<Name> (for example Moderate) instead of Delete.
            --no-create / --no-update leave out the native create (POST) or update (PATCH) of an entity whose rows are made or changed by something else (an account made by registration, a comment that is never edited): the endpoint, its permission and manifest row,
            and with --ui the create form and the menu entry, or the edit form of the detail (a read-only view). The service still has CreateAsync and UpdateAsync, for the application's own code.
            --attachments gives every record files (list, add, download and remove under /api/v1/<plural>/{id}/files), as `eolent attachments add` does for an entity that exists.
            --lines-of makes the entity the lines of an entity of the same module (spec/lines.md): saved, read and deleted only with their record, with a preview and a list of their own. --total total=quantity*unitPrice adds an amount to each line and its sum to the record.
            With --ui the record's screens are written with its lines when the record has no page yet; else the report says which files to delete first.
            A new entity with a create and --ui has an import, as `eolent import add` gives one to an entity that exists; where it cannot have one, it is left out and the report says why. --no-import leaves it out; --import asks for it
            also without --ui (and refuses where it cannot be). With --import a field ref=<this entity> is allowed (not required, and without --ui), and a row may name an earlier one.
        eolent import add --entity <Entity> [--module <Module>] [--prefix <Prefix>]
            The import of an entity that exists (spec/import.md): POST /api/v1/<plural>/actions/import checks ("dryRun": true) or creates many rows, all of them or none; it takes <Module>.<Plural>.Import and .Create.
            A row has the properties of the create request. A reference of the module may be given as a text (partnerId as "partner"): the linked record's key, else its name, or the code or name of a lookup; a record
            named by a short id cannot be looked up, so the row gives its id, as for a department. A row whose key a record has is skipped. Writes the operation and its tests (they need Docker), the permission and
            the manifest; in code changed by hand it says what to add where a place is not found. A repeat changes nothing.
            A list screen written before gets the Import from Excel button (eolent-web import; `eolent web sync` does the same); a screen changed where the button goes is left and named.
        eolent bulk add <Module> <Entity> [--prefix <Prefix>]
            Delete, change and restore several records of an existing entity in one request (spec/many-rows.md): POST /api/v1/<plural>/actions/delete-many, change-many and restore-many (those the entity has the operation
            for one record of), all records or none; they take <Module>.<Plural>.DeleteMany or .ChangeMany and the permission for one record. change-many sets the properties of the update, without the unique key and
            secrets. Writes <Entity>Bulk.cs and its tests and adds lines to the module's own. `entity add --bulk` does it for a new entity. A repeat changes nothing.
        eolent attachments add <Module> <Entity> [--prefix <Prefix>]
            Gives the records of an existing entity files (spec/files.md): the operations under /api/v1/<plural>/{id}/files, who may read the record lists and downloads them and who may update it adds and removes them, with their tests;
            the files go when the record is deleted. Writes new files and adds lines to the module's own; the first time it also puts the files module into the host (then: eolent migrations add AddFiles). Needs the entity's update operation.
        eolent history add <Module> <Entity> [--prefix <Prefix>]
            Gives the records of an existing entity a history (spec/history.md): GET /api/v1/<plural>/{id}/history says who changed the record and when, with the old and new values, from the audit log. It takes <Module>.<Plural>.ReadHistory
            and .Read. Writes the operation and its tests, the permission and "history": true in the manifest and in the definition for the web project. The host needs the audit module (a new application has it). `entity add --history` does the same for a new entity.

        eolent entity soft-delete <Module> <Entity> [--prefix <Prefix>] [--web <folder>]
            Makes the delete of an entity that exists keep the row (hub ADR 0039): from now on a delete hides the row, a person with <Module>.<Plural>.Restore or .Purge lists the deleted rows (filter[deleted]=true), restores or purges one, and the administrator holds both.
            It converts the delete the entity has (never adds one) in the class, the store, the service, the endpoints, the manifest, the web definition and the tests, then names the migration (eolent migrations add SoftDelete<Entity>). A change by hand that it cannot find stops it with the line to change before any file is written; a repeat changes nothing.
            In an application with a web project (web/, or --web <folder>) the screens of the entity are changed too, with eolent-web soft-delete: the removal's question, Undo, the Deleted view and their tests.
        eolent client add <Module> <Service> [--base-address <https url>] [--auth none|key|bearer|basic] [--header <name>] [--prefix <Prefix>]
        eolent action add <Module> <Entity> <verb> [--collection [--ui [--web <folder>]]] [--request name:type[:required|:<length>],...] [--response entity|<Record>] [--prefix <Prefix>]
            Adds POST /api/v1/<plural>/{id}/actions/<verb> to an entity: its request and answer, the permission <Module>.<Plural>.<Verb> after the entity's own, the use case <Entity><Verb>Action to fill in,
            its registration and mapping, and a test with and without the permission; then runs the module's tests so module.json gets the operation. The answer is the entity unless --response names a record.
        eolent job add <Module> <Name> [--tenancy perTenant|host|boundTenant] [--cron "<minute hour day month weekday>" [--time-zone <IANA zone>] [--calendar <name>]] [--no-run-permission] [--queue] [--prefix <Prefix>]
            Adds a background job to a module (spec/jobs.md): its class in the Application layer (<Name> without dots + Job, implementing IJob), its registration and its manifest entry, with the run permission
            <Module>.Jobs.Run (<Module>.HostJobs.Run for a host job) that lets a person start it, unless --no-run-permission. <Name> is PascalCase segments, the module prefix added (Cnb.Load gives <Module>.Cnb.Load).
            Without --cron the job runs only when started. Calendars: workingDays, workingDays:CZ, workingDays:US or one the application registers. The host needs the jobs module (the command says so).
            --queue makes it a queued job (spec/jobs.md section 9): code adds entries with IJobEntries.Add(job, key) and each entry is one run. It takes no schedule, its tenancy is perTenant or boundTenant, and it has the run permission, which runs a failed entry again.
        eolent add kafka
            Adds the optional Kafka module (spec/kafka.md) to the host, with the jobs module it needs: the Eolent.Kafka package and its licence row, a development broker in compose.dev.yaml, Eolent:Kafka in
            appsettings.Development.json (the events of the application's modules go to the topic "events") and, in the template's Dockerfile, the SASL library the client needs. Reading a topic is configured by hand.
        eolent db import --module <Name> [--provider postgresql|sqlserver] [--schema <schema>] [--connection <ENV_VARIABLE>] [--tables a,b,c] [--describe <names.json>] [--driver <Host.dll>] [--for-load]
            Reads an existing database, without changing it, says what changed since the last time (import/<Name>.changes.md) and writes the report import/<Name>.import.json (a person edits it; a repeat keeps the answers), import/<Name>.import.md and the adoption and rollback
            scripts, which a person reviews and runs. The connection string is read from the environment variable --connection names (EOLENT_DB_CONNECTION), or asked for without
            echo; it is never an argument. --for-load reads for a load into an application of its own (`eolent load add`): no adoption or rollback script, and no question that only an adoption needs. --dry-run writes nothing and lists the files. SQL Server uses the driver of the built application (one that references Eolent.Kernel.Data.SqlServer).
        eolent load add [--source <name>] [--describe <names.json>]
            Makes the load project of the application (src/<App>.Load) and load/mapping.json with its checks from import/*.import.json (`eolent db import`), or from the description file alone, lists every gap in load/gaps.md
            and makes the load key (load/load-key.env, never committed). It never overwrites a file that exists.
        eolent load plan|duplicates|run|check|close [--mapping <file>] [--tenant <id>] [--folder <folder>]; run: [--overwrite <Module.Entity>]... [--delete-gone] [--confirm-changes] [--reopen] [--history-retention-days <n>]; close: [--confirm]
            Runs the load project (spec/load.md, docs/load.md). APP_CONNECTION, EOLENT_LOAD_SOURCE and, for run, EOLENT_LOAD_KEY come from the environment. Nothing can be asked here: what needs a yes needs its option.
        eolent db import --module <Name> --generate [--prefix <Prefix>] [--external] [--host <Host.csproj>] [--ui] [--web <folder>]
            Generates, from the answered report alone, the module over the tables: entities with their lists, lookups and screen definitions, read-only unless the report switches writing on. Nothing is
            generated while the report has open questions. A second run writes what is new or changed and records it in import/<Name>.generated.json; a file that a person changed is never overwritten: it is named, with
            the difference in import/<Name>.patch. --ui also writes the screens of the new entities into the web project (web/, or --web <folder>).
        eolent db adopt --module <Name> [--rollback | --window] [--apply [--database <name>]] [--connection <ENV_VARIABLE>] [--driver <Host.dll>]
            Shows the adoption script of the module (or the rollback, or SQL Server's blocking steps) with the server and the database it would run on; --apply runs it, after the name of the database is typed
            (--database <name> where there is no terminal). It refuses a database that changed since the import, and records what it ran in import/<Name>.applied.json.
        eolent migrations add <Name> [--provider postgresql|sqlserver] [--host <Host.csproj>]
        eolent migrations apply [--host <Host.csproj>]
            Creates or applies an EF migration in the host project (needs: dotnet tool install --global dotnet-ef).
        eolent deploy [<folder>] [--server <Console address>] [--app <short name>] [--set NAME=value]... [--secret NAME]... [--confirm-migrations] [--no-wait] [--no-create] [--include-large] [--timeout <minutes>]
            Packs the application's folder (without .git, bin, obj, node_modules, .env files, keys, databases, logs and files over 20 MB, and says what it left out), finds or creates the application at the Console you are signed in at, sets the values you give, uploads the source, starts the deployment and follows it until the application is online or has failed (the failing step and the end of its log are in the report). The short name comes from --app, else eolent.json (hosting.application, written after the first success), else the folder's name when that is a valid short name. A secret's value is read from the environment variable of its name, or asked for, never taken from an argument. Exit code 0 online, 1 failed, 2 wrong command line, 3 not signed in or refused. With EOLENT_TOKEN and EOLENT_SERVER set no sign-in is needed.
        eolent login <Console address> | eolent login status | eolent logout [<Console address>]
            Signs in at a Console with the identity provider's device flow (it shows an address and a code to enter in a browser, on any computer) and keeps the sign-in in ~/.eolent/credentials.json, which only you can read; it is renewed without asking. `login status` says where you are signed in, `logout` forgets a sign-in. A build server sets EOLENT_TOKEN to a token of its own instead.
        eolent mcp [--root <folder>] [--allow-database]
            Serves the development-time MCP server over stdin and stdout (tools to list modules and manifests, search documents, and run the commands above). --allow-database adds the tool that applies migrations.
        Every command takes --json (one JSON report on stdout) and --dry-run (change nothing, list the steps).
        """;

    [GeneratedRegex("^[A-Z][A-Za-z0-9]*$")]
    private static partial Regex PascalName();

    /// <summary>Runs a command line in a folder and returns the exit code.</summary>
    public async Task<int> RunAsync(IReadOnlyList<string> words, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(words);
        var args = new Args(words);
        var json = args.Flag("json");
        var dryRun = args.Flag("dry-run");
        var positional = args.Positional;
        if (positional.Count == 0 || positional[0] is "help" || args.Flag("help"))
        {
            var missing = positional.Count == 0 && !args.Flag("help");
            if (json)
            {
                Write(new Report("help", !missing, false, [], missing ? "no command given" : null), true);
            }
            else
            {
                output.WriteLine(Usage);
            }

            return missing ? 2 : 0;
        }

        if (positional[0] == "mcp")
        {
            var unknown = args.Unknown(["root", "allow-database", "help"]);
            if (unknown.Count > 0 || positional.Count != 1)
            {
                output.WriteLine("eolent mcp [--root <folder>] [--allow-database]: " + (unknown.Count > 0 ? "unknown option --" + unknown[0] : "no further words"));
                return 2;
            }

            return await Mcp.McpHost.RunAsync(Path.GetFullPath(args.Get("root") ?? workingDirectory, workingDirectory), args.Flag("allow-database"), ServerRunner(runner), default).ConfigureAwait(false);
        }

        if (positional[0] is "login" or "logout")
        {
            return await HostingAsync(positional, args, json, dryRun).ConfigureAwait(false);
        }

        if (positional[0] == "deploy")
        {
            return await DeployAsync(positional, args, json, dryRun, workingDirectory).ConfigureAwait(false);
        }

        if (words.Count > 1 && words[0] == "load" && words[1] is "plan" or "duplicates" or "run" or "check" or "close")
        {
            return await LoadForwardAsync(words, workingDirectory).ConfigureAwait(false);
        }

        var session = new Session(runner, workingDirectory, dryRun);
        var key = string.Join(' ', positional.Take(positional[0] == "new" ? 1 : 2));
        string? usage = key switch
        {
            "new" => await NewAsync(session, args).ConfigureAwait(false),
            "module add" => await ModuleAddAsync(session, args).ConfigureAwait(false),
            "entity add" => await EntityAddAsync(session, args).ConfigureAwait(false),
            "entity soft-delete" => await EntitySoftDeleteAsync(session, args).ConfigureAwait(false),
            "client add" => ClientAdd(session, args),
            "job add" => JobAdd(session, args),
            "add kafka" => KafkaAdd(session, args),
            "import add" => await ImportAddAsync(session, args).ConfigureAwait(false),
            "bulk add" => await BulkAddAsync(session, args).ConfigureAwait(false),
            "attachments add" => await AttachmentsAddAsync(session, args).ConfigureAwait(false),
            "history add" => await HistoryAddAsync(session, args).ConfigureAwait(false),
            "action add" => await ActionAddAsync(session, args).ConfigureAwait(false),
            "web add" => await WebAddAsync(session, args).ConfigureAwait(false),
            "web sync" => await WebSyncAsync(session, args).ConfigureAwait(false),
            "load add" => Check(args, ["source", "describe"], 2) ?? await LoadAdd.RunAsync(session, args).ConfigureAwait(false),
            "db import" => await DbImportAsync(session, args).ConfigureAwait(false),
            "db adopt" => await DbAdoptAsync(session, args).ConfigureAwait(false),
            "migrations add" => await MigrationsAddAsync(session, args).ConfigureAwait(false),
            "migrations apply" => await MigrationsApplyAsync(session, args).ConfigureAwait(false),
            _ => "unknown command \"" + string.Join(' ', positional) + "\"",
        };
        if (usage is not null)
        {
            // The usage text is for a person at a terminal; a report for a program (--json, so also every MCP tool) carries the one line that says what is wrong.
            var bad = new Report(key, false, dryRun, [], json ? usage.Split('\n')[0] : usage + "\n" + Usage);
            Write(bad, json);
            return 2;
        }

        var report = session.ToReport(key);
        Write(report, json);
        return report.Ok ? 0 : 1;
    }

    private async Task<int> HostingAsync(IReadOnlyList<string> positional, Args args, bool json, bool dryRun)
    {
        var problem = Check(args, [], positional[0] == "login" && positional.Count == 2 && positional[1] == "status" ? 2 : positional[0] == "login" ? 2 : positional.Count);
        if (positional[0] == "logout" && positional.Count > 2)
        {
            problem = "wrong number of words";
        }

        if (problem is not null)
        {
            Write(new Report(positional[0], false, dryRun, [], json ? problem : problem + "\n" + Usage), json);
            return 2;
        }

        var commands = new Hosting.LoginCommands(hosting ?? new Hosting.HostingEnvironment());
        var report = positional[0] switch
        {
            "login" when positional[1] == "status" => commands.Status(),
            "login" => await commands.LoginAsync(positional[1], dryRun, System.Threading.CancellationToken.None).ConfigureAwait(false),
            _ => commands.Logout(positional.Count > 1 ? positional[1] : null, dryRun),
        };
        Write(report, json);
        return report.Ok ? 0 : 1;
    }

    private async Task<int> DeployAsync(IReadOnlyList<string> positional, Args args, bool json, bool dryRun, string workingDirectory)
    {
        var problem = Check(args, ["server", "app", "set", "secret", "confirm-migrations", "no-wait", "no-create", "include-large", "timeout"], positional.Count == 2 ? 2 : 1);
        var minutes = 30;
        if (problem is null && args.Get("timeout") is { } timeout && !int.TryParse(timeout, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out minutes))
        {
            problem = "--timeout is a number of minutes";
        }

        if (problem is not null)
        {
            Write(new Report("deploy", false, dryRun, [], json ? problem : problem + "\n" + Usage), json);
            return 2;
        }

        var options = new Hosting.DeployOptions
        {
            Folder = positional.Count == 2 ? Path.GetFullPath(positional[1], workingDirectory) : workingDirectory,
            Server = args.Get("server"),
            App = args.Get("app"),
            Settings = args.GetAll("set"),
            Secrets = args.GetAll("secret"),
            ConfirmMigrations = args.Flag("confirm-migrations"),
            NoWait = args.Flag("no-wait"),
            NoCreate = args.Flag("no-create"),
            IncludeLarge = args.Flag("include-large"),
            Timeout = TimeSpan.FromMinutes(Math.Max(1, minutes)),
            DryRun = dryRun,
        };
        var (report, exit) = await new Hosting.DeployCommand(hosting ?? new Hosting.HostingEnvironment()).RunAsync(options, System.Threading.CancellationToken.None).ConfigureAwait(false);
        Write(report, json);
        return exit;
    }

    private void Write(Report report, bool json)
    {
        if (json)
        {
            output.WriteLine(JsonSerializer.Serialize(report, Json));
            return;
        }

        foreach (var step in report.Steps)
        {
            output.WriteLine($"[{step.Status}] {step.Action}: {step.Target}" + (step.Detail is null ? string.Empty : "\n    " + step.Detail.ReplaceLineEndings("\n    ")));
        }

        if (report.Next is { Count: > 0 })
        {
            output.WriteLine("Next: " + string.Join("; ", report.Next));
        }

        if (report.Error is not null)
        {
            output.WriteLine("Error: " + report.Error);
        }
        else if (report.DryRun)
        {
            output.WriteLine("Dry run: nothing was changed.");
        }
    }

    private static string? Check(Args args, IReadOnlyCollection<string> known, int positionalCount)
    {
        var unknown = args.Unknown([.. known, "json", "dry-run", "help"]);
        if (unknown.Count > 0)
        {
            return "unknown option --" + unknown[0];
        }

        return args.Positional.Count != positionalCount ? "wrong number of words" : null;
    }

    private static async Task<string?> NewAsync(Session session, Args args)
    {
        var problem = Check(args, ["eolentVersion", "web", "auth", "tenancy", "here"], 2);
        if (problem is not null)
        {
            return problem;
        }

        var auth = args.Get("auth") ?? "oidc";
        if (auth is not ("oidc" or "own" or "proxy"))
        {
            return "--auth is oidc (sign people in at an identity provider, the default), own (the host issues its own tokens) or proxy (your proxy in front of the application signs people in and adds the token)";
        }

        var tenancy = args.Get("tenancy");
        if (tenancy is not (null or "single" or "multi"))
        {
            return "--tenancy is single (one organisation, one built-in tenant: the default) or multi (a platform for many tenants)";
        }

        var name = args.Positional[1];
        if (!PascalName().IsMatch(name))
        {
            return "the application name starts with a capital letter and has letters and digits only";
        }

        // --here makes the application in the working directory, which must hold nothing but hidden files (.git, .gitignore of a new repository); the name still names the projects.
        var here = args.Flag("here");
        var folder = here ? session.WorkingDirectory : Path.Combine(session.WorkingDirectory, name);
        // Behind a proxy the web project needs an @eolent/web that has the variant: checked before the application is created, so the command does not stop at the web step.
        if (auth == "proxy" && args.Flag("web") && !session.DryRun && WebTool.ProxyProblem(args.Get("eolentVersion") ?? WebTool.CliVersion) is { } proxyProblem)
        {
            session.Fail(proxyProblem);
            return null;
        }

        // --web runs @eolent/web through npx: an old or missing Node stops the command before the application is created.
        if (args.Flag("web") && !session.DryRun && await WebTool.ProblemAsync(session, session.WorkingDirectory, args.Get("eolentVersion") ?? WebTool.CliVersion).ConfigureAwait(false) is { } nodeProblem)
        {
            session.Fail(nodeProblem);
            return null;
        }

        var keepReadme = false;
        if (here || Directory.Exists(folder))
        {
            if (File.Exists(Path.Combine(folder, name + ".slnx")))
            {
                session.Skip("check", folder, "the application already exists");
                return null;
            }

            if (!here)
            {
                session.Fail($"{folder} exists and is not an Eolent application; choose another name.");
                return null;
            }

            var entries = Directory.Exists(folder) ? Directory.EnumerateFileSystemEntries(folder).ToList() : [];
            var other = entries
                .Where(static e => !Path.GetFileName(e).StartsWith('.') && !IsRepositoryFile(e))
                .Select(static e => Path.GetFileName(e))
                .Order(StringComparer.Ordinal)
                .FirstOrDefault();
            if (other is not null)
            {
                session.Fail($"--here needs a folder that holds nothing but hidden files (such as .git) and the files of a repository (README, LICENSE, COPYING, NOTICE, CODE_OF_CONDUCT.md, CONTRIBUTING.md, SECURITY.md), and {folder} holds \"{other}\"; run the command in an empty folder, or leave out --here to make the application in a folder named {name}.");
                return null;
            }

            // The template also writes README.md: the one that is there stays as it is and the template's is left out.
            keepReadme = entries.Any(static e => File.Exists(e) && string.Equals(Path.GetFileName(e), "README.md", StringComparison.OrdinalIgnoreCase));
        }

        var arguments = new List<string> { "new", "eolent-app", "-n", name };
        if (here)
        {
            arguments.AddRange(["-o", "."]);
        }

        if (args.Get("eolentVersion") is { } version)
        {
            arguments.AddRange(["--eolentVersion", version]);
        }

        if (auth == "own")
        {
            arguments.AddRange(["--auth", "own"]);
        }

        // Passed only when asked for, so the template's own default (single) decides otherwise.
        if (tenancy is not null)
        {
            arguments.AddRange(["--tenancy", tenancy]);
        }

        if (keepReadme)
        {
            arguments.AddRange(["--readme", "false"]);
        }

        await session.RunAsync(session.WorkingDirectory, "dotnet", [.. arguments]).ConfigureAwait(false);
        if (keepReadme && !session.Failed)
        {
            session.Skip("keep", Path.Combine(folder, "README.md"), "the folder has a README.md: it is not changed and the application's own is not written");
        }

        // The template has now written the application's EolentVersion: the web step runs @eolent/web of that version, so it is checked again before anything is written in web/.
        var webVersion = args.Get("eolentVersion") ?? WebTool.ApplicationVersion(folder);
        if (!session.Failed && args.Flag("web") && !session.DryRun && WebTool.VersionProblem(webVersion) is { } webVersionProblem)
        {
            session.Fail(webVersionProblem + "; then run `eolent web add` in the application");
        }

        // The template wrote the application's version, which may not be the one checked above: behind a proxy it must have the variant too.
        if (!session.Failed && auth == "proxy" && args.Flag("web") && !session.DryRun && WebTool.ProxyProblem(webVersion) is { } writtenProxyProblem)
        {
            session.Fail(writtenProxyProblem + "; then run `eolent web add --auth proxy` in the application");
        }

        if (!session.Failed && args.Flag("web") && await AddWebProjectAsync(session, folder, name, webVersion, auth).ConfigureAwait(false))
        {
            // The next steps are said only once the web project exists.
            var webFolder = here ? "web" : name + "/web";
            session.Next.Add(auth switch
            {
                "own" => "cd " + webFolder + " && npm install",
                "proxy" => "cd " + webFolder + " && npm install   (the proxy's login and logout pages are /login and /logout; .env.example says how to change them)",
                _ => "cd " + webFolder + " && npm install && cp .env.example .env.local   (the settings of your identity provider; for the reference provider the web-env.sh of its folder writes the file: see deploy/reference-idp/README.md of the eolent-dotnet clone)",
            });
            session.Next.Add("eolent web sync");
            if (auth == "own")
            {
                AddOwnSignInNext(session, Path.Combine(folder, "src", name + ".Host", "Program.cs"));
            }
        }

        // Behind a proxy the host verifies the proxy's tokens, with or without a web project.
        if (!session.Failed && auth == "proxy")
        {
            session.Next.Add("set Authentication:Authority and Authentication:Audience of the host to your proxy's issuer and audience, and put the proxy in front of the host (and the web project) (the hub's guide \"Using your company's sign-in and permission services\")");
        }

        if (session.Failed)
        {
            session.Hint("If the template is missing: dotnet new install Eolent.Templates");
            if (here)
            {
                // A hidden file of the folder that the template also writes (.gitignore, .editorconfig) is never overwritten: dotnet new stops and names it.
                session.Hint("With --here, a file that the template also writes (.gitignore, .editorconfig, .dockerignore, .mcp.json, and so on; only README.md is kept as it is) is not overwritten and stops the command: move it away and merge it into the new one afterwards.");
            }
        }

        return null;
    }

    private static readonly string[] RepositoryFilePrefixes = ["README", "LICENSE", "LICENCE", "COPYING", "NOTICE"];

    private static readonly string[] RepositoryFileNames = ["CODE_OF_CONDUCT.md", "CONTRIBUTING.md", "SECURITY.md"];

    /// <summary>
    /// A file that a repository has before it has code (<c>eolent new --here</c> allows these next to the hidden files): a README, a licence, a notice, the code of conduct, the contributing
    /// guide and the security policy. Only a file counts, not a folder of that name. The command never changes one of them.
    /// </summary>
    private static bool IsRepositoryFile(string path)
    {
        var name = Path.GetFileName(path);
        return File.Exists(path)
            && (RepositoryFilePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                || RepositoryFileNames.Any(known => string.Equals(name, known, StringComparison.OrdinalIgnoreCase)));
    }

    private static async Task<string?> ModuleAddAsync(Session session, Args args)
    {
        var problem = Check(args, ["entity", "plural", "field", "prefix", "external", "host", "ui", "web", "lookup", "row", "no-create", "no-update", "key", "key-within", "server", "sortable", "filterable", "import", "no-import"], 3);
        if (problem is not null)
        {
            return problem;
        }

        var module = args.Positional[2];
        var entity = args.Get("entity");
        if (!PascalName().IsMatch(module) || entity is null || !PascalName().IsMatch(entity))
        {
            return "give a module name and --entity, both starting with a capital letter (letters and digits only)";
        }

        var plural = args.Get("plural") ?? Db.Naming.Plural(entity);
        if (!PascalName().IsMatch(plural))
        {
            return "--plural starts with a capital letter (letters and digits only)";
        }

        // A lookup as the first entity (a list a tenant manages, which the module's later entities refer to): its fields are fixed, so they count as given.
        var lookup = args.Flag("lookup");
        if (lookup && args.GetAll("field").Count > 0)
        {
            return "a lookup has the fields name, code and sortOrder: leave out --field (a list with fields of its own is an ordinary entity)";
        }

        if (!lookup && args.GetAll("row").Count > 0)
        {
            return "--row gives a lookup its starting rows: give --lookup too";
        }

        var (rows, rowProblem) = EntityDefinition.ParseRows(args.GetAll("row"));
        if (rowProblem is not null)
        {
            return rowProblem;
        }

        IReadOnlyList<string> givenFields = lookup ? ["lookup"] : args.GetAll("field");
        var (fields, fieldProblem) = lookup ? (EntityDefinition.LookupFields, null) : EntityDefinition.ParseFields(givenFields);
        if (fieldProblem is not null)
        {
            return fieldProblem;
        }

        (fields, fieldProblem) = EntityDefinition.MarkServer(fields, args.GetAll("server"));
        if (fieldProblem is not null)
        {
            return fieldProblem;
        }

        (fields, fieldProblem) = EntityDefinition.MarkQueried(fields, args.GetAll("sortable"), args.GetAll("filterable"));
        if (fieldProblem is not null)
        {
            return fieldProblem;
        }

        var (key, keyWithin, keyProblem) = EntityDefinition.CheckKey(fields, args.Get("key"), args.Get("key-within"), lookup);
        if (keyProblem is not null)
        {
            return keyProblem;
        }

        if (EntityDefinition.CheckServerDefaults(fields, !args.Flag("no-create")) is { } serverProblem)
        {
            return serverProblem;
        }

        if (args.GetAll("server").Count > 0 || args.GetAll("sortable").Count > 0 || args.GetAll("filterable").Count > 0 || key is not null)
        {
            // These shape the generated entity, as --field does: they count as given.
            givenFields = [.. givenFields, "server-or-key"];
        }

        var first = new EntityDefinition(entity, plural, fields, Create: !args.Flag("no-create"), Update: !args.Flag("no-update"), Lookup: lookup, Rows: lookup ? rows : null, Key: key, KeyWithin: keyWithin);

        if (fields.Any(f => string.Equals(f.Name, entity, StringComparison.OrdinalIgnoreCase)))
        {
            return $"the field \"{entity}\" has the name of the entity, which C# does not allow for a member; choose another name";
        }

        if (fields.FirstOrDefault(static f => f.Reference is not null) is { } reference)
        {
            return $"{reference.Name} is ref={reference.Reference}: the first entity of a module has no other entity of the module to pick from; add the entity that holds the reference with `eolent entity add` once {reference.Reference} and its screens exist";
        }

        var root = HostWiring.FindRoot(session.WorkingDirectory);
        if (root is null)
        {
            return "no solution file found here or above; run the command inside an application (eolent new)";
        }

        string? hostProblem = null;
        var host = args.Get("host") is { } given ? Path.GetFullPath(given, session.WorkingDirectory) : HostWiring.FindHostProject(root, out hostProblem);
        if (host is null && hostProblem is not null)
        {
            return hostProblem;
        }

        if (host is not null && !File.Exists(host))
        {
            return "the host project " + host + " does not exist; name it with --host or run the command in the application.";
        }

        if (args.Flag("ui") && fields.Any(static f => f.IsSecret))
        {
            return SecretUiProblem;
        }

        string? web = null;
        if (args.Flag("ui"))
        {
            web = WebProject(root, session.WorkingDirectory, args.Get("web"), out var webProblem);
            if (webProblem is not null)
            {
                return webProblem;
            }
        }

        // A field of fixed values needs screens that read definitions of version 2: an application of an older release would get a text box for it.
        if (web is not null && fields.FirstOrDefault(static f => f.Values is not null) is { } coded && WebDefinition.VersionFor(WebTool.ApplicationVersion(root)) < 2)
        {
            return $"{coded.Name} has values, and the screens of this application's @eolent/web ({WebTool.ApplicationVersion(root)}) cannot show them: they need {WebDefinition.FirstVersion2Release} or later. Raise EolentVersion in Directory.Packages.props, or leave out --ui";
        }

        if (web is not null && fields.Any(static f => f.Group is not null) && WebTool.GroupsProblem(WebTool.ApplicationVersion(root)) is { } groupsProblem)
        {
            return groupsProblem;
        }

        if (web is not null && fields.FirstOrDefault(static f => f.Long) is { } longText && WebTool.LongTextProblem(longText.Name, WebTool.ApplicationVersion(root)) is { } longProblem)
        {
            return longProblem;
        }

        if (web is not null && fields.FirstOrDefault(static f => f.IsJson) is { } json && WebTool.JsonProblem(json.Name, WebTool.ApplicationVersion(root)) is { } jsonProblem)
        {
            return jsonProblem;
        }

        var inRepository = File.Exists(Path.Combine(root, "src", "Eolent.Kernel", "Eolent.Kernel.csproj"));
        var external = args.Get("external") is { } e ? args.Flag("external") : !inRepository;
        var prefix = args.Get("prefix") ?? (host is not null ? Path.GetFileNameWithoutExtension(host).Replace(".Host", string.Empty, StringComparison.Ordinal) : inRepository ? "Eolent" : null);
        if (prefix is null)
        {
            return "give --prefix (no host project to take it from)";
        }

        if (EntityNames.Problem(entity, prefix, module) is { } nameProblem)
        {
            return nameProblem;
        }

        var projectFolder = Path.Combine(root, "src", prefix + "." + module);
        first = first with { Existing = ApiRoute.Of(Path.Combine(projectFolder, prefix + "." + module + ".Api"), entity, plural) };
        var created = !Directory.Exists(projectFolder);
        if (created)
        {
            var (pathProblem, restored) = await PathProblemAsync(session, args, root, projectFolder, first.Route.Segment).ConfigureAwait(false);
            if (!restored)
            {
                return null;
            }

            if (pathProblem is not null)
            {
                return pathProblem;
            }
        }

        ImportShape? shape = null;
        // A module that exists is given no entity here unless fields are given: there is then nothing new to import.
        if (created || givenFields.Count > 0 || args.Flag("import"))
        {
            (shape, var importProblem) = ImportOfNew(session, args, projectFolder, prefix, module, first, new Dictionary<string, ReferenceTarget>());
            if (importProblem is not null)
            {
                return importProblem;
            }
        }

        // The manifest name is the lower-case module name and every permission must start with its PascalCase form (ManifestNaming.PascalModule): for a name with a capital inside
        // (ContractRegister) that form is "Contractregister", which no generated file spells, and the manifest check fails late and confusingly. One word is what works; a name that is
        // two words belongs to the entity (--entity ContractRegister is fine). A module that already exists is left as it is: the refusal is for a new one.
        if (created && module.AsSpan(1).ContainsAnyInRange('A', 'Z'))
        {
            return $"a module name is one word with a capital only at the start ({module} is not): the manifest name is the lower-case name, so the permissions of a name like {module} could not match it. Name the module with one word (for example Contracts or Register), and keep a longer name for an entity";
        }

        // --ui runs @eolent/web through npx: an old or missing Node stops the command before anything is written.
        if (web is not null && !session.DryRun && await WebTool.ProblemAsync(session, root, WebTool.ApplicationVersion(root)).ConfigureAwait(false) is { } nodeProblem)
        {
            session.Fail(nodeProblem);
            return null;
        }

        if (!created)
        {
            session.Skip("check", projectFolder, "the module already exists");
        }
        else
        {
            await session.RunAsync(root, "dotnet", "new", "eolent-module", "-n", module, "--entity", entity, "--plural", plural, "--prefix", prefix, "--external", external ? "true" : "false").ConfigureAwait(false);
        }

        if (session.Failed)
        {
            session.Hint("If the template is missing: dotnet new install Eolent.Templates");
            return null;
        }

        // The template's files have the module's usings where a prefix that sorts before Microsoft puts them; dotnet format wants them in order for any prefix.
        if (created)
        {
            SortUsings(session, [projectFolder, Path.Combine(root, "tests", prefix + "." + module + ".Tests")]);
        }

        // The template gives its first entity the one field name and a list without search. The generator of `entity add` writes the entity it was given (the one field name when none is given) over the files the template has just written, so
        // that the first entity is the same as every later one: its list searches (a picker of it works) and its fields are the ones asked for. For a module that exists, they must already be so when fields are given.
        // --no-create and --no-update shape the first entity of a new module; the operations of an existing one are changed by hand.
        if (!created && (!first.Create || !first.Update))
        {
            session.Fail($"the module {module} exists: --no-create and --no-update shape the first entity of a new module. Remove the endpoint, its permission and its tests by hand, or add another entity with `eolent entity add --no-create`.");
            return null;
        }

        if ((givenFields.Count > 0 || created) && !WriteFirstEntity(session, projectFolder, prefix, module, first, created))
        {
            return null;
        }

        if (givenFields.Count > 0 || created)
        {
            WriteApiTestSupport(session, root, projectFolder, prefix, module, first);
            var api = Path.Combine(projectFolder, prefix + "." + module + ".Api");
            AddSecrets(session, Path.Combine(api, module + "Module.cs"), Path.Combine(api, "module.json"), first);
            if (!first.Create || !first.Update)
            {
                session.Edit(Path.Combine(api, "module.json"), "without the native create or update of " + first.Name, json => ModuleWiring.RemoveNativeOperations(json, module, first.Plural, first.Create, first.Update));
                // The template's test pins the first entity's four operations by name; the ones left out are not pinned.
                var pins = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(Path.Combine(projectFolder, ApiTestGenerator.HostFile(prefix, module).Path)))!, "ManifestOperationsTests.cs");
                if (File.Exists(pins))
                {
                    session.Edit(pins, "the pinned operations of " + first.Name, code => ModuleWiring.UnpinNativeOperations(code, module, first.Plural, first.Create, first.Update));
                }
            }
        }

        if (givenFields.Count > 0 || created)
        {
            AddMirrorNote(session, projectFolder, first);
        }

        // A lookup's starting rows: the template's module class registers its first entity, and the seed is added to it.
        if (lookup && (givenFields.Count > 0 || created))
        {
            var moduleClass = Path.Combine(projectFolder, prefix + "." + module + ".Api", module + "Module.cs");
            if (File.Exists(moduleClass))
            {
                session.Edit(moduleClass, "the starting rows of " + entity, code => ModuleWiring.AddTenantSeed(code, entity));
            }
            else if (session.DryRun)
            {
                session.Record(new ReportStep("edit", moduleClass, "planned", "the starting rows of " + entity));
            }
            else
            {
                // Without the registration the seed never runs, so the report says what to add.
                session.Skip("edit", moduleClass, $"no module class to register the starting rows of {entity} in: add services.AddEolentTenantSeed<{entity}Seed>(); (using Eolent.Kernel.Tenants) to the module's ConfigureServices by hand");
            }
        }

        // The first entity's definition for the web project (a first entity refers to nothing).
        if (givenFields.Count > 0 || created)
        {
            WriteDefinition(session, projectFolder, module, first, new Dictionary<string, ReferenceTarget>());
            if (first.Fields.Any(static f => f.IsJson && f.Client) && WebTool.JsonNote(entity, WebTool.ApplicationVersion(root)) is { } jsonNote)
            {
                session.Next.Add(jsonNote);
            }
        }

        var imported = false;
        if (shape is not null && !session.Failed)
        {
            // In a dry run the template's files and the entity's are not there: what the generator would write is read instead.
            var planned = session.DryRun
                ? EntityGenerator.Files(prefix, module, first).ToDictionary(f => Path.GetFullPath(Path.Combine(projectFolder, f.Path)), static f => f.Text, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            var written = new ModuleFiles(projectFolder, planned);
            imported = AddImport(session, root, written, prefix, module, shape);
            if (!session.Failed)
            {
                ImportNext(session, prefix, module, shape, written);
            }
        }

        if (host is null)
        {
            session.Skip("edit", "host project", "no *.Host project under src: the module is created but not wired; add the reference, the registration and the endpoint mapping by hand");
            await WriteImportOperationAsync(session, root, prefix, module, imported).ConfigureAwait(false);
            AddModuleNext(session, prefix, module, created && !imported);
            return null;
        }

        var hostFolder = Path.GetDirectoryName(host)!;
        var program = Path.Combine(hostFolder, "Program.cs");
        var include = Path.GetRelativePath(hostFolder, Path.Combine(projectFolder, prefix + "." + module, prefix + "." + module + ".csproj")).Replace('/', '\\');
        if (session.Edit(host, "reference " + prefix + "." + module, text => HostWiring.AddProjectReference(text, include)) && File.Exists(program))
        {
            session.Edit(program, "register and map " + module, text => HostWiring.AddEndpointMapping(HostWiring.AddModuleRegistration(HostWiring.AddUsing(text, prefix + "." + module + ".Api"), module), module));
        }
        else if (!File.Exists(program))
        {
            session.Fail($"{program} does not exist; wire the module by hand.");
        }

        if (!session.Failed && HostWiring.NeedsAccessEndpoint(program))
        {
            AddAccessEndpoint(session, root, program, projectFolder, prefix, module);
        }

        if (web is not null && !session.Failed)
        {
            // The module's first entity has the fields given, or one required text field, Name (the template's placeholder entity).
            if (givenFields.Count == 0 && !created && ExtraProperties(projectFolder, entity) is { Count: > 0 } extra)
            {
                session.Fail($"the first entity of the module has fields of its own ({string.Join(", ", extra)}) and --ui would write screens for the default one (name only): give the same --field options, or write the screens with `eolent entity add {entity} --module {module} --field ... --ui`.");
            }
            else
            {
                // Written above when the module was created or fields were given; here only for a module that exists and keeps its default first entity.
                if (givenFields.Count == 0 && !created)
                {
                    WriteDefinition(session, projectFolder, module, first, new Dictionary<string, ReferenceTarget>());
                }

                await AddWebScreensAsync(session, root, web, projectFolder, first.Name).ConfigureAwait(false);
            }
        }

        if (!session.Failed)
        {
            await WriteImportOperationAsync(session, root, prefix, module, imported).ConfigureAwait(false);
        }

        if (!session.Failed)
        {
            AddModuleNext(session, prefix, module, created && !imported);
        }

        return null;
    }

    /// <summary>The template's manifest lists the native operations only: the import's is written from the endpoints by the module's manifest test, as <c>entity add</c> and <c>import add</c> do it.</summary>
    private static Task WriteImportOperationAsync(Session session, string root, string prefix, string module, bool imported) =>
        imported ? RunModuleTestsAsync(session, root, prefix + "." + module) : Task.CompletedTask;

    /// <summary>Puts the usings of every C# file under the folders in the order of <c>dotnet format</c> (<see cref="CSharpUsings"/>); a file already in order is not touched or reported.</summary>
    private static void SortUsings(Session session, IEnumerable<string> folders)
    {
        foreach (var folder in folders.Where(Directory.Exists))
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories).Where(static f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            {
                var text = File.ReadAllText(file);
                if (CSharpUsings.Sort(text) != text)
                {
                    session.Edit(file, "the usings in the order of dotnet format", CSharpUsings.Sort);
                }
            }
        }
    }

    /// <summary>
    /// A host that issues its own tokens has no identity module, which would serve <c>GET /api/v1/me/access</c>: without it the web project cannot sign anyone in. The first module of such a host maps it, and lists it in its manifest and its manifest test.
    /// </summary>
    private static void AddAccessEndpoint(Session session, string root, string program, string projectFolder, string prefix, string module)
    {
        var key = module.ToLowerInvariant();
        var manifest = Path.Combine(projectFolder, prefix + "." + module + ".Api", "module.json");
        if (File.Exists(manifest))
        {
            session.Edit(manifest, "the operation of the access endpoint", json => ModuleWiring.AddAccessOperation(json, key));
        }
        else if (session.DryRun)
        {
            session.Record(new ReportStep("edit", manifest, "planned", "the operation of the access endpoint"));
        }
        else
        {
            session.Skip("edit", manifest, $"no module.json: map app.MapEolentAccess(\"{key}\") in the host and list it in the manifest by hand");
            return;
        }

        session.Edit(program, "map the access endpoint, GET /api/v1/me/access", code => HostWiring.AddAccessEndpoint(code, key));
        var test = Path.Combine(root, "tests", prefix + "." + module + ".Tests", "ManifestOperationsTests.cs");
        if (File.Exists(test))
        {
            session.Edit(test, "map the access endpoint in the manifest test", code => HostWiring.AddAccessEndpointToTest(code, module, key));
        }
    }

    /// <summary>What follows a module: more entities, its migration, the manifest check. (The web steps of <c>--ui</c> are added after them.)</summary>
    private static void AddModuleNext(Session session, string prefix, string module, bool generated)
    {
        if (generated)
        {
            // The template is proven in CI; the files the generator wrote over its first entity were not built by this command.
            session.Next.Add($"dotnet test tests/{prefix}.{module}.Tests   (this command did not build or test the first entity it generated)");
        }

        session.Next.Add($"eolent entity add <Entity> --module {module} --field name:type[:required] ...   (further entities; --dry-run shows the steps)");
        session.Next.Add($"eolent migrations add Add{module}   (the application owns the migrations)");
        session.Next.Add("dotnet run --project src/<Host> -- --manifests=check   (the manifest operations match the endpoints; needs no database)");
    }

    /// <summary>The properties of an existing first entity beyond those of the template's (the placeholder field name and the standard ones); empty when the file is not there.</summary>
    private static List<string> ExtraProperties(string projectFolder, string entity)
    {
        var standard = new HashSet<string>(["Id", "TenantId", "Name", "LegacyId", "CreatedAt", "Version", "UpdatedAt"], StringComparer.Ordinal);
        var file = Directory.EnumerateFiles(projectFolder, entity + ".cs", SearchOption.AllDirectories).FirstOrDefault(static f => f.Contains(".Domain", StringComparison.Ordinal));
        return file is null
            ? []
            : [.. PropertyName().Matches(File.ReadAllText(file)).Select(static m => m.Groups[1].Value).Where(name => !standard.Contains(name))];
    }

    [GeneratedRegex(@"public\s+[\w<>?\[\],]+\s+(\w+)\s*\{\s*get;", RegexOptions.None)]
    private static partial Regex PropertyName();

    /// <summary>
    /// Gives the first entity of a module the fields that were asked for: the generator of <c>entity add</c> writes its files over the ones the template wrote a moment ago. A module that already exists is left alone
    /// and must already have these files; one whose first entity differs is refused, as <c>entity add</c> refuses an entity that exists with another definition.
    /// </summary>
    private static bool WriteFirstEntity(Session session, string projectFolder, string prefix, string module, EntityDefinition entity, bool created)
    {
        var files = EntityGenerator.Files(prefix, module, entity).Select(f => (Path: Path.GetFullPath(Path.Combine(projectFolder, f.Path)), f.Text)).ToList();
        foreach (var (path, text) in files)
        {
            if (created)
            {
                session.ReplaceFile(path, text, "the fields of " + entity.Name);
            }
            else if (!File.Exists(path) || Session.Differs(path, text))
            {
                session.Fail($"the module exists and its first entity has another definition: {path} differs from what --field would write. Change it by hand, or leave out --field.");
                return false;
            }
            else
            {
                session.Skip("create", path, "already so");
            }
        }

        return true;
    }

    // The commands of a load are those of the application's load project, which holds its modules: they are passed on as they are.
    private async Task<int> LoadForwardAsync(IReadOnlyList<string> words, string workingDirectory)
    {
        var root = HostWiring.FindRoot(workingDirectory);
        var source = root is null ? null : Path.Combine(root, "src");
        var projects = source is not null && Directory.Exists(source) ? Directory.GetFiles(source, "*.Load.csproj", SearchOption.AllDirectories) : [];
        if (projects.Length != 1)
        {
            output.WriteLine(projects.Length == 0 ? "Error: there is no load project here (src/<Application>.Load): run `eolent load add` first." : "Error: more than one load project; run it with dotnet run.");
            return 1;
        }

        // Built first and run without building, so the answer holds nothing of the build.
        var (built, log) = await runner.RunAsync("dotnet", ["build", projects[0], "-nologo", "-v", "q"], root!).ConfigureAwait(false);
        if (built != 0)
        {
            output.WriteLine(log);
            output.WriteLine("Error: the load project does not build.");
            return 1;
        }

        var (exit, answer) = await runner.RunAsync("dotnet", ["run", "--no-build", "--project", projects[0], "--", .. words.Skip(1)], root!).ConfigureAwait(false);
        output.WriteLine(answer);
        return exit is 0 or 1 or 2 ? exit : 1;
    }

    private static async Task<string?> MigrationsAddAsync(Session session, Args args)
    {
        var problem = Check(args, ["provider", "host"], 3);
        if (problem is not null)
        {
            return problem;
        }

        var provider = (args.Get("provider") ?? "postgresql").ToUpperInvariant();
        var folder = provider switch
        {
            "POSTGRESQL" => "PostgreSql",
            "SQLSERVER" => "SqlServer",
            _ => null,
        };
        if (folder is null || !PascalName().IsMatch(args.Positional[2]))
        {
            return "give a migration name (letters and digits) and --provider postgresql or sqlserver";
        }

        var host = FindHost(session, args);
        if (host is not null && Directory.Exists(Path.Combine(Path.GetDirectoryName(host)!, "Migrations")) && Directory.EnumerateFiles(Path.Combine(Path.GetDirectoryName(host)!, "Migrations"), "*_" + args.Positional[2] + ".cs", SearchOption.AllDirectories).Any())
        {
            session.Skip("check", "migration " + args.Positional[2], "the migration already exists");
        }
        else if (host is not null && await RestoreIfNeededAsync(session, host).ConfigureAwait(false))
        {
            await session.RunAsync(Path.GetDirectoryName(host)!, "dotnet", "ef", "migrations", "add", args.Positional[2], "--project", host, "--startup-project", host, "--output-dir", "Migrations/" + folder).ConfigureAwait(false);
            HintEf(session);
        }

        return null;
    }

    private static async Task<string?> MigrationsApplyAsync(Session session, Args args)
    {
        var problem = Check(args, ["host"], 2);
        if (problem is not null)
        {
            return problem;
        }

        var host = FindHost(session, args);
        if (host is not null && await RestoreIfNeededAsync(session, host).ConfigureAwait(false))
        {
            await session.RunAsync(Path.GetDirectoryName(host)!, "dotnet", "ef", "database", "update", "--project", host, "--startup-project", host).ConfigureAwait(false);
            HintEf(session);
        }

        return null;
    }

    /// <summary>
    /// Restores the host when it was never restored (no <c>obj/project.assets.json</c>, a fresh application from <c>eolent new</c>) or when its project file is newer than that file (a module was wired
    /// in since, so the assets lack its reference): <c>dotnet ef</c> cannot read the project's metadata otherwise ("Unable to retrieve project metadata"; docs/plans/cli-agent-gaps.md).
    /// A host whose assets are newer than its project file is left alone. False when the restore failed, so nothing runs after it.
    /// </summary>
    private static async Task<bool> RestoreIfNeededAsync(Session session, string host)
    {
        if (IsRestored(host))
        {
            return true;
        }

        return await session.RunAsync(Path.GetDirectoryName(host)!, "dotnet", "restore", host).ConfigureAwait(false);
    }

    private static bool IsRestored(string host)
    {
        var assets = Path.Combine(Path.GetDirectoryName(host)!, "obj", "project.assets.json");
        return File.Exists(assets) && File.GetLastWriteTimeUtc(assets) >= File.GetLastWriteTimeUtc(host);
    }

    /// <summary>
    /// Why the path of a new entity is taken (see <see cref="ServedPaths"/>), or null. The host is restored first where it never was, since the installed packages are read from what a restore wrote;
    /// a dry run restores nothing and judges what is there. Restored is false when that restore failed.
    /// </summary>
    private static async Task<(string? Problem, bool Restored)> PathProblemAsync(Session session, Args args, string root, string moduleFolder, string segment)
    {
        var host = args.Get("host") is { } given ? Path.GetFullPath(given, session.WorkingDirectory) : HostWiring.FindHostProject(root, out _);
        if (host is not null && !File.Exists(host))
        {
            host = null;
        }

        // The installed packages are read from what a restore wrote, whichever file of the build names them.
        if (host is not null && !session.DryRun)
        {
            if (!await RestoreIfNeededAsync(session, host).ConfigureAwait(false))
            {
                return (null, false);
            }
        }
        else if (host is not null && !IsRestored(host))
        {
            session.Next.Add("the host has no restore that is as new as its project file and a dry run restores nothing, so the paths of its installed add-ons were not fully checked: the real run checks them");
        }

        return (ServedPaths.Problem(root, host, moduleFolder, segment), true);
    }

    private static string? FindHost(Session session, Args args)
    {
        if (args.Get("host") is { } given)
        {
            var path = Path.GetFullPath(given, session.WorkingDirectory);
            if (!File.Exists(path))
            {
                session.Fail("the host project " + path + " does not exist.");
                return null;
            }

            return path;
        }

        var root = HostWiring.FindRoot(session.WorkingDirectory);
        var host = root is null ? null : HostWiring.FindHostProject(root, out _);
        if (host is null)
        {
            session.Fail("no host project found (src/*.Host); name it with --host.");
        }

        return host;
    }

    private static void HintEf(Session session)
    {
        if (session.Failed)
        {
            session.Hint("If dotnet-ef is missing: dotnet tool install --global dotnet-ef");
        }
    }
}
