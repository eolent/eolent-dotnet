# Integrations: calling outside services, secrets and webhooks

How a module of an Eolent application talks to the outside world: calls to outside services (a register, a bank, a rates feed), the credentials they need, and webhooks in both directions. The decisions behind it are the hub's ADR 0020 (secret settings) and ADR 0021 (webhooks in and out); the plan of this implementation is `docs/plans/integrations-i3.md`.

## 1. A typed client per outside service

Each outside service gets one interface in the module's Application layer and one implementation in its Infrastructure layer, registered in the module's `ConfigureServices` with the package `Eolent.Kernel.Http`:

```csharp
services.AddEolentHttpClient<IRatesClient, CnbRatesClient>("Rates.Cnb", o =>
{
    o.BaseAddressSetting = "Rates.Cnb.BaseAddress";   // a string setting the module declares; tests and staging change it, not the code
});
```

The client then has:

- **Timeouts, always.** 10 seconds per attempt and 30 seconds for the whole call with its retries (`AttemptTimeout`, `TotalTimeout`). The `HttpClient`'s own 100-second timeout is turned off, so the pipeline decides.
- **Retries only when they are safe.** A transient failure (a timeout, a connection error, `408`, `429`, `5xx`) of a `GET`, `HEAD` or `OPTIONS` is tried again twice, with jittered exponential waits (`MaxRetries`, `RetryDelay`). A `POST`, `PUT`, `PATCH` or `DELETE` is **never repeated**, because a repeat could create something twice, unless the request carries the service's own idempotency key and is marked so: `request.SetRetryable()`.
- **A circuit breaker** per client: when half the calls of the last minute failed (with at least 10 calls), the circuit opens for 30 seconds and calls fail at once (kind `CircuitOpen`, below), so a service that is down does not hold every job run for its full timeout. A job that meets it fails its attempt and is retried by the scheduler later.
- **One log line per attempt**: client, method, path **without the query**, status or failure, duration, attempt. No header and no body is ever logged; the factory's default loggers, which write headers, are removed. The span of each call comes from OpenTelemetry's HTTP client instrumentation (the template turns it on with `OTEL_EXPORTER_OTLP_ENDPOINT`), under the trace of the request or of the job run that made it. Calls are not stored in the database.
- **No redirects followed.** A redirect is returned to the caller as it is.

### How a call fails: four kinds

A call that fails throws `OutgoingCallException` with a `Kind`, whatever went wrong inside: the application switches on the kind and never names the exceptions of Polly or of the connection (they stay inside it, as its `InnerException`, for the log).

The kind (`OutgoingCallFailureKind`) and the exception live in the core kernel, `Eolent.Kernel` (namespace `Eolent.Kernel.Outgoing`), not in `Eolent.Kernel.Http`: the Application layer references only the core kernel, so a use case can catch the exception and decide. The two subclasses `OutgoingCredentialMissingException` and `OutgoingAddressRefusedException` stay in `Eolent.Kernel.Http`; a use case catches them as `OutgoingCallException` of the kind `NotConfigured`.

| `Kind` | What happened | What the other side did | What the caller usually does |
| --- | --- | --- | --- |
| `NotConfigured` | No base address, a credential or a required header setting without a value, or a target the client may not reach (`OutgoingCredentialMissingException`, `OutgoingAddressRefusedException` are this kind). | Nothing: the call was not sent. | Fail the operation, `503` or a message to the operator: a setting is missing. |
| `CircuitOpen` | The circuit breaker rejected the call before it was sent, after repeated failures. Only a refused first attempt is `CircuitOpen`: when the circuit opens between the retries of a call, the call ends with the outcome of the attempt before (its `5xx` answer, returned as the response, or `NoAnswer`). | Nothing. | Try again after the break; a job fails its attempt and the scheduler retries it. |
| `NoAnswer` | A timeout, or a connection that could not be made or was lost (`HttpRequestError` says which). | Maybe the work: the request may have arrived. | Read the other side's state before repeating, or repeat only a call that carries its idempotency key. |
| `Refused` | The answer's status is not a success (`StatusCode`, `ResponseBody`: the start of the body). | Answered with that status. A `4xx` turned the request down; **a `5xx` proves nothing about the work**, which may have been done before the answer (a gateway, a crash after the save). | Map it to a problem of the module (a `404`, a `409` of your own); never pass the body to a browser. |

- **An answer is returned, as `HttpClient` does.** `NotConfigured`, `CircuitOpen` and `NoAnswer` are thrown by the call; a `4xx` or `5xx` answer (after the retries of a safe call) comes back as the response. `await response.EnsureSuccessOrThrowAsync(cancellationToken)` (in place of `EnsureSuccessStatusCode()`) throws it as `Refused` with the status and the body. The helpers of `HttpClient` that check the status themselves (`GetStringAsync`, `GetFromJsonAsync`) throw a plain `HttpRequestException` for an answer that is not a success; use `GetAsync` or `SendAsync` and `EnsureSuccessOrThrowAsync` instead.
- **Only the call's own failures are mapped.** A settings store that fails while the kernel reads the base address or a credential reaches the caller as it is (it is not `NoAnswer`: nothing was sent).
- **The caller's own cancellation stays an `OperationCanceledException`**, so a request that the client of your API aborted, or a job that is stopping, is not reported as a failure of the other side.
- `OutgoingCallException` derives from `HttpRequestException`, and `Client` names the client. A connection that SocketsHttpHandler closes before any byte of an answer may be sent again by the handler itself on a new connection; that is the connection's own behaviour, not a retry of the pipeline.

The client in Infrastructure checks the answer and lets the kernel's exception through; it does not map the kinds to an exception of its own:

```csharp
using Eolent.Kernel.Http;   // EnsureSuccessOrThrowAsync

public async Task<BookingConfirmation> ConfirmAsync(string id, CancellationToken cancellationToken)
{
    using var response = await http.PostAsync("bookings/" + id + "/confirm", content, cancellationToken);
    await response.EnsureSuccessOrThrowAsync(cancellationToken);
    return ToConfirmation(await response.Content.ReadFromJsonAsync<SupplierBooking>(cancellationToken));
}
```

The use case in Application, which references `Eolent.Kernel` and not `Eolent.Kernel.Http` (the layer rules and the architecture checks refuse that reference: the HTTP package belongs to Infrastructure), catches it and switches on `Kind`: `NoAnswer`, and `Refused` with a `5xx`, mean the other side may have done the work, so keep the booking "unknown, check with the supplier" and read its state later; `Refused` with a `4xx` means it did not (the whole flow is [A call between two commits](#a-call-between-two-commits)):

```csharp
using Eolent.Kernel.Outgoing;

try
{
    var confirmation = await supplier.ConfirmAsync(id, cancellationToken);
    // store the confirmation
}
catch (OutgoingCallException failure)
{
    throw failure.Kind switch
    {
        OutgoingCallFailureKind.Refused when failure.StatusCode == HttpStatusCode.Conflict => EolentException.Of("Booking.Bookings.Unavailable", 409),
        OutgoingCallFailureKind.NoAnswer => new EolentUnavailableException("The supplier did not answer; the booking is checked by the next refresh.", failure),
        _ => new EolentUnavailableException("The supplier cannot take the booking now.", failure),
    };
}
```

### A call between two commits

A use case that changes a row because of the call (book something at a supplier, then store the answer) never holds a transaction open across the call. It commits that the call is **in flight**, with a reference of its own, makes the call, then loads the row again and commits the result. The example below is compiled and tested on PostgreSQL and SQL Server (`tests/Shared/OutsideCallContract`): a booking that is confirmed at a supplier, the job that settles what was left unanswered, and a test for each case named here. The code on this page is that code; a test fails when they differ. A real module puts the parts in its layers: the entity in Domain, the two interfaces, the use case and the job in Application, the client and the store in Infrastructure.

**The row says where it stands.** `Open`, `InFlight`, `Confirmed` or `Refused`, with our reference, which is set once and kept. The entity is `IVersioned`, so a commit that would overwrite another writer's change fails.

<!-- excerpt: tests/Shared/OutsideCallContract/Booking.cs transitions -->
```csharp
public void Send(DateTimeOffset now)
{
    State = BookingState.InFlight;
    Reference ??= "BK-" + Id.ToString("N");
    SentAt = now;
    AskedAt = now;
    Sending++;
    ReportedAt = null;
}

public void Confirm(string supplierNumber) => (State, SupplierNumber) = (BookingState.Confirmed, supplierNumber);

public void Refuse() => State = BookingState.Refused;

/// <summary>The supplier certainly does not have it, so it can be sent again, with the same reference.</summary>
public void Reopen() => State = BookingState.Open;
```

**The first commit** records that the call is in flight. It runs through `IConflictRetry` (`Eolent.Kernel.Persistence`, registered by the data layer), which repeats the work in a new scope when it loses a version race: resolve the unit of work and the stores from the scope it gives, not from the use case's constructor. Only an `Open` booking is sent, so **the same request sent twice, one after the other or at once, makes one booking**: the loser of two commits reads the booking again, finds it in flight and makes no call.

<!-- excerpt: tests/Shared/OutsideCallContract/ConfirmBooking.cs first-commit -->
```csharp
var (booking, send) = await retry.RunAsync(
    async (services, token) =>
    {
        var booking = await services.GetRequiredService<IBookingStore>().FindAsync(id, token).ConfigureAwait(false)
            ?? throw EolentException.NotFound();
        if (booking.State != BookingState.Open)
        {
            return (booking, false); // the same request again, or a second user: no second call
        }

        booking.Send(time.GetUtcNow());

        // Of two requests at once one commits; the other loses the version race, runs again and finds the booking in flight.
        await services.GetRequiredService<IUnitOfWork>().CommitAsync(token).ConfigureAwait(false);
        return (booking, true);
    },
    cancellationToken).ConfigureAwait(false);
if (!send)
{
    return booking;
}
```

**The call** is made with no transaction open, and never inside the work of a commit, which may run again.

<!-- excerpt: tests/Shared/OutsideCallContract/ConfirmBooking.cs call -->
```csharp
SupplierAnswer answer;
OutgoingCallException? failed = null;
try
{
    var number = await supplier.BookAsync(booking.Reference!, booking.Item, cancellationToken).ConfigureAwait(false);
    answer = new SupplierAnswer(SupplierOutcome.Booked, number);
}
catch (OutgoingCallException failure)
{
    (answer, failed) = (SupplierAnswer.Of(failure), failure);
}
catch (UnreadableAnswerException)
{
    // It answered "yes" in a way nobody can read: it probably has the booking, and the job asks for the number.
    answer = new SupplierAnswer(SupplierOutcome.Unknown);
}

// Not the caller's token: a caller that has gone away must not lose the answer.
booking = await BookingAnswers.RecordAsync(retry, id, booking.Sending, answer, CancellationToken.None).ConfigureAwait(false);
return answer.Outcome == SupplierOutcome.NotBooked
    ? throw new EolentUnavailableException("The supplier cannot take the booking now.", failed!)
    : booking;
```

**Say "nothing was booked" only when the failure proves it.** `Refused` is the kind of every answer that is not a success, a `502` from a gateway and a `500` after the work included, so its status decides.

<!-- excerpt: tests/Shared/OutsideCallContract/Answers.cs failures -->
```csharp
/// <summary>What a failed call to book says. Only a failure that proves that nothing was booked may say so.</summary>
public static SupplierAnswer Of(OutgoingCallException failure) => new(failure.Kind switch
{
    // Nothing was sent.
    OutgoingCallFailureKind.NotConfigured or OutgoingCallFailureKind.CircuitOpen => SupplierOutcome.NotBooked,

    // The status the supplier documents for "no".
    OutgoingCallFailureKind.Refused when failure.StatusCode == HttpStatusCode.Conflict => SupplierOutcome.Refused,

    // The request itself was turned away (a bad credential, a bad request). 408 and 429 prove nothing for certain.
    OutgoingCallFailureKind.Refused when (int?)failure.StatusCode is >= 400 and < 500
        and not (408 or 429) => SupplierOutcome.NotBooked,

    // No answer, or a 5xx: a gateway or a crash after the work answers like this too.
    _ => SupplierOutcome.Unknown,
});
```

**The second commit** loads the row again. Another writer may have changed it since the first one: a change that is committed before the row is loaded is simply there, and one that lands while the answer is being stored makes this commit fail and run again. **The commit is repeated, the call is not.** When someone else has settled the booking in the meantime, the answer is dropped, so it is stored, and published, once; an answer that arrives after the booking was sent again is dropped too, which is what `Sending` is for.

<!-- excerpt: tests/Shared/OutsideCallContract/Answers.cs second-commit -->
```csharp
public static Task<Booking> RecordAsync(IConflictRetry retry, Guid id, int sending, SupplierAnswer answer, CancellationToken cancellationToken)
    => retry.RunAsync(
        async (services, token) =>
        {
            // Loaded again: the row of the first commit is stale, another writer may have changed it since.
            var booking = await services.GetRequiredService<IBookingStore>().FindAsync(id, token).ConfigureAwait(false)
                ?? throw EolentException.NotFound();
            if (booking.State != BookingState.InFlight || booking.Sending != sending)
            {
                return booking; // settled by someone else, or sent again since: this answer is not stored
            }

            var outbox = services.GetRequiredService<IOutbox>();
            switch (answer.Outcome)
            {
                case SupplierOutcome.Booked:
                    booking.Confirm(answer.Number!);
                    outbox.Publish("bookings.booking.confirmed", new { bookingId = booking.Id, supplierNumber = booking.SupplierNumber });
                    break;
                case SupplierOutcome.Refused:
                    booking.Refuse();
                    outbox.Publish("bookings.booking.refused", new { bookingId = booking.Id });
                    break;
                case SupplierOutcome.NotBooked:
                    booking.Reopen();
                    break;
                default:
                    return booking; // stays in flight
            }

            await services.GetRequiredService<IUnitOfWork>().CommitAsync(token).ConfigureAwait(false);
            return booking;
        },
        cancellationToken);
```

The client is a plain typed client (section 1). The `POST` is never repeated by the kernel; the `GET` is.

<!-- excerpt: tests/Shared/OutsideCallContract/Infrastructure.cs client -->
```csharp
public async Task<string> BookAsync(string reference, string item, CancellationToken cancellationToken)
{
    using var response = await http.PostAsJsonAsync("bookings", new { reference, item }, cancellationToken).ConfigureAwait(false);
    await response.EnsureSuccessOrThrowAsync(cancellationToken).ConfigureAwait(false);
    return await NumberAsync(response, cancellationToken).ConfigureAwait(false);
}

public async Task<string?> FindAsync(string reference, CancellationToken cancellationToken)
{
    using var response = await http.GetAsync(new Uri("bookings/" + Uri.EscapeDataString(reference), UriKind.Relative), cancellationToken).ConfigureAwait(false);
    try
    {
        await response.EnsureSuccessOrThrowAsync(cancellationToken).ConfigureAwait(false);
    }
    catch (OutgoingCallException failure) when (failure.StatusCode == HttpStatusCode.NotFound && SaysNoBooking(failure.ResponseBody, reference))
    {
        return null;
    }

    return await NumberAsync(response, cancellationToken).ConfigureAwait(false);
}

// The supplier's own "no such booking". Any other 404 (a wrong address, a proxy) says nothing about the booking.
private static bool SaysNoBooking(string? body, string reference)
{
    try
    {
        return JsonSerializer.Deserialize<Missing>(body ?? "null", JsonSerializerOptions.Web) is { Code: "booking_not_found" } missing
            && missing.Reference == reference;
    }
    catch (JsonException)
    {
        return false;
    }
}

private static async Task<string> NumberAsync(HttpResponseMessage response, CancellationToken cancellationToken)
{
    try
    {
        var booked = await response.Content.ReadFromJsonAsync<Booked>(cancellationToken).ConfigureAwait(false);
        return booked?.Number is { Length: > 0 } number ? number : throw new UnreadableAnswerException();
    }
    catch (Exception unreadable) when (unreadable is JsonException or NotSupportedException or InvalidOperationException)
    {
        throw new UnreadableAnswerException();
    }
}
```

Two answers need care. **A `404` does not by itself say that there is no booking:** a wrong base address, a proxy or a gateway without the route answers `404` to every question, and a job that believed it would open every booking in flight. So the client takes only the supplier's own answer, a `404` whose body names the missing booking (here `{"code":"booking_not_found","reference":"BK-…"}`); any other `404` stays a failed call. **A success answer that cannot be read** says nothing either: the client throws `UnreadableAnswerException`, without the body. In the use case it ends the request like any failure and the booking stays in flight.

#### What is left in flight: a job

A booking stays `InFlight` when no answer came, and when the process stopped between the call and the second commit: nothing claims success, and a second request does not call again. A job asks the supplier with the reference and settles what it learns. It leaves alone a booking sent less than five minutes ago, which may still be on its way.

**Every booking gets its turn.** The job reads pages of 100 and goes through them until none is left, at most 1,000 bookings in one run. It takes them by the time of the last question (at first the time sent) and the id, and notes that time before each question. So bookings that the supplier never answers for do not hide the later ones, within a run or between runs. Noting the question sets one column: it is not a change of the booking, so it makes no new version and no audit entry.

<!-- excerpt: tests/Shared/OutsideCallContract/Infrastructure.cs paging -->
```csharp
public async Task<IReadOnlyList<Booking>> InFlightAsync(DateTimeOffset sentBefore, DateTimeOffset askedBefore, Booking? after, int limit, CancellationToken cancellationToken)
{
    var due = context.Set<Booking>().AsNoTracking()
        .Where(b => b.State == BookingState.InFlight && b.SentAt < sentBefore && b.AskedAt < askedBefore);
    if (after is not null)
    {
        due = due.Where(b => b.AskedAt > after.AskedAt || (b.AskedAt == after.AskedAt && b.Id.CompareTo(after.Id) > 0));
    }

    return await due.OrderBy(b => b.AskedAt).ThenBy(b => b.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
}

// One column, set in the database: no new version, so nobody's edit is refused for it, and no audit entry every five minutes.
public Task MarkAskedAsync(Guid id, DateTimeOffset at, CancellationToken cancellationToken)
    => context.Set<Booking>().Where(b => b.Id == id).ExecuteUpdateAsync(s => s.SetProperty(b => b.AskedAt, at), cancellationToken);
```

The job itself:

<!-- excerpt: tests/Shared/OutsideCallContract/SettleBookingsJob.cs job -->
```csharp
private const int PageSize = 100;

/// <summary>One run asks about this many at most; the next run goes on with those not asked for the longest.</summary>
public const int MostPerRun = 1000;

public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
{
    var unanswered = 0;
    await foreach (var booking in ToAskAsync(time.GetUtcNow(), cancellationToken).ConfigureAwait(false))
    {
        string? number;
        try
        {
            number = await supplier.FindAsync(booking.Reference!, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is OutgoingCallException or UnreadableAnswerException)
        {
            // Nothing is known about this booking, so nothing changes. The others are still asked about.
            unanswered++;
            var call = failure as OutgoingCallException;
            LogUnanswered(logger, booking.Id, call?.Kind.ToString() ?? "unreadable answer", (int?)call?.StatusCode);
            await ReportAsync(booking, cancellationToken).ConfigureAwait(false);
            if (call?.Kind is OutgoingCallFailureKind.NotConfigured or OutgoingCallFailureKind.CircuitOpen)
            {
                break; // the next call would fare no better
            }

            continue;
        }

        // "No booking with this reference", asked long after the call, means that it never arrived.
        var answer = number is null
            ? new SupplierAnswer(SupplierOutcome.NotBooked)
            : new SupplierAnswer(SupplierOutcome.Booked, number);
        await BookingAnswers.RecordAsync(retry, booking.Id, booking.Sending, answer, cancellationToken).ConfigureAwait(false);
    }

    if (unanswered > 0)
    {
        // The run fails, so the scheduler retries it and it shows among the failed runs.
        throw new EolentUnavailableException("The supplier could not be asked about every booking in flight.");
    }
}

// Page after page, the longest unasked first. Each is marked before its question, so whatever comes of it, another is first next time.
private async IAsyncEnumerable<Booking> ToAskAsync(DateTimeOffset started, [EnumeratorCancellation] CancellationToken cancellationToken)
{
    Booking? last = null;
    for (var asked = 0; asked < MostPerRun; asked += PageSize)
    {
        var page = await store.InFlightAsync(started - SettleAfter, started, last, PageSize, cancellationToken).ConfigureAwait(false);
        foreach (var booking in page)
        {
            await store.MarkAskedAsync(booking.Id, started, cancellationToken).ConfigureAwait(false);
            yield return booking;
        }

        if (page.Count < PageSize)
        {
            yield break;
        }

        last = page[^1];
    }
}
```

- **"No booking with this reference" opens the booking again.** This is safe only because the supplier books one reference once: should the first call still arrive, or a person send the booking again, there is one booking. With a supplier that does not promise that, do not reopen it: leave it in flight and give a person an action that settles it.
- **When a question settles nothing** (no answer, a refusal that is not "no such booking", an unreadable body), that booking stays as it is, the job logs its id with the kind of failure, never the body, and goes on with the others. Only a client that is not configured or has an open circuit stops the run. The run fails, so the scheduler retries it and it shows among the failed runs; a day after it was sent the booking publishes `bookings.booking.unsettled`, once, for a person to look at. With a supplier that offers no way to ask, there is no job to write: publish that event when the answer is missing and let a person settle it.

The module declares the events and the job, and registers it with `services.AddEolentJob<SettleBookingsJob>("Bookings.Jobs.Settle")`:

<!-- excerpt: tests/Shared/OutsideCallContract/BookingsModule.cs manifest -->
```csharp
private const string Manifest = """
    {
      "manifestVersion": "0.2",
      "name": "bookings",
      "version": "0.1.0",
      "entities": [{ "name": "Booking" }],
      "events": [
        { "name": "bookings.booking.confirmed", "direction": "publishes", "entity": "Booking" },
        { "name": "bookings.booking.refused", "direction": "publishes", "entity": "Booking" },
        { "name": "bookings.booking.unsettled", "direction": "publishes", "entity": "Booking" }
      ],
      "jobs": [{ "name": "Bookings.Jobs.Settle", "tenancy": "perTenant", "schedule": { "cron": "*/5 * * * *" } }]
    }
    """;
```

#### What it leaves behind

A confirmed booking leaves an audit entry for its creation, one for the change to `InFlight`, one for the change to `Confirmed`, each with the properties that changed, and one event, `bookings.booking.confirmed`, committed in the same transaction as the change (`refused` and `unsettled` likewise). Reopening a booking is an audited change with no event.

#### On an endpoint

The use case returns the booking: answer `200` when it is `Confirmed` or `Refused` and `202` when it is `InFlight`; a supplier that could not be reached at all is `503 Eolent.Unavailable`, and the booking is `Open`. Add `.Idempotent()` to the operation too, so a client that repeats its request with the same `Idempotency-Key` gets the first answer back; the state of the row is what protects the supplier.

## 2. Credentials are secret settings

A secret that belongs to a record (one per source, one per environment) is not a setting: it is a protected column, see [secrets](secrets.md).

An API key, a password or a client secret of an outside service is a **secret setting**, never a constant, a configuration file of the repository or an environment variable of the application (ADR 0020; the deployment's own secrets, such as the database password, are the exception and stay in the environment):

```json
{ "name": "Rates.Cnb.ApiKey", "valueType": "secret", "scope": "tenant" }
```

**The kernel sends it, not the module's code** (hub plan `docs/plans/outgoing-client-auth.md`). The client's registration names how the service authenticates, and `Eolent.Kernel.Http` reads the settings for every request, in the tenant context of the call:

```csharp
services.AddEolentHttpClient<IOctoClient, OctoClient>("Booking.Octo", o =>
{
    o.BaseAddressSetting = "Booking.Octo.BaseAddress";
    o.Authentication = OutgoingAuthentication.Bearer("Booking.Octo.ApiKey");   // or ApiKeyHeader(setting, "X-Api-Key"), Basic(userSetting, passwordSetting)
    o.Headers["Octo-Env"] = "test";                                             // a fixed header every call gets (never a secret)
    o.HeaderSettings["Octo-Capabilities"] = "Booking.Octo.Capabilities";        // a header whose value is a setting, read per call
    o.OptionalHeaderSettings["Octo-Reseller"] = "Booking.Octo.Reseller";        // the same, sent empty when the setting has no value
    o.ConditionalHeaders.Add(new ConditionalHeader("Octo-Env", "test", "Booking.Octo.TestMode"));   // a fixed header while a boolean setting is true
});
```

- `HeaderSettings` are treated as credentials whatever their declared type (a token may be declared as a plain string); a value every call needs that is not a credential belongs in `Headers`. The credential and every header setting go **only to the origin** (scheme, host and port) of the base address, and outside Development only over `https`; a request to another address gets no credential, and a warning says so once.
- **A tenant that sets the base address gets only its own credential there** (ADR 0022 decision 5): when the tenant (or a user) set the base address setting, every setting of `Authentication` (a plain one too, such as Basic's user) and every header setting must be set by that tenant too; the deployment's value is never sent to a tenant's address, and the call stops with `OutgoingCredentialMissingException` instead.
- A setting without a value **stops the call before it is sent** with `OutgoingCredentialMissingException` (kind `NotConfigured`), which names the setting and never a value.
- **An optional header setting** (`OptionalHeaderSettings`) is for a header the service accepts empty: a setting without a value sends the header empty instead of stopping the call. It is otherwise a header setting: only to the base address's origin, and on an address the tenant set only the tenant's own value (without one, the header is empty).
- **A conditional header** (`ConditionalHeaders`) is a fixed header, like `Headers`, that is sent only while the `boolean` setting it names reads true for the call, for example a test-mode header while the tenant's test mode is on. A header the request carries itself wins here too.
- The setting of a conditional header must be a declared `boolean`: a client registered in a module's `ConfigureServices` (or after `AddEolent`) is refused at registration otherwise, one registered earlier fails its calls as `NotConfigured`, naming the setting.
- Both are read for every request in the tenant context of the call, so a changed setting applies to the next call. A header name may appear only once across `Headers`, `HeaderSettings`, `OptionalHeaderSettings` and `ConditionalHeaders`; the registration refuses a repeat.
- A header the request already carries **wins**: the kernel adds nothing under that name and does not read its setting. A client written before this option, which adds its own header, keeps working; to move it, set the option and delete the line that adds the header.
- `eolent client add <Module> <Service> --auth key|bearer|basic` (tool `add_client`) declares the settings and writes the option; the generated client does not touch the credential. Its sample call checks the answer with `EnsureSuccessOrThrowAsync`, and its test asserts `OutgoingCallException` of the kind `Refused` for a `5xx`.

An operator sets it through `PUT /api/v1/settings/Rates.Cnb.ApiKey` (or the host operation for a global one); the API never returns it. The value is encrypted with the Data Protection key ring of the deployment (`Eolent:DataProtection:KeysPath`), which the deployment kit keeps on a volume and backs up into a folder of its own.

## 3. Addresses a tenant or an operator can set

When the target of a call comes from data a tenant or an operator controls (a webhook URL, a callback address, a partner's endpoint), set `o.CheckAddresses = true`. Every connection then goes through the `OutgoingAddressGuard`: the host is resolved, and the call is refused (`OutgoingAddressRefusedException`) when any of its addresses is private, loopback, link-local, unspecified, shared or multicast (IPv4 and IPv6, IPv4-mapped IPv6 included), unless the operator listed its private network for that client (below). The connection is made to the address that passed, so a second, different DNS answer cannot reach an internal service. `https` is required outside Development. Such a client **never uses an HTTP proxy** (`HTTP_PROXY`, `HTTPS_PROXY`, the system's settings), because a proxy resolves the name itself: it needs a direct route to its targets, webhook receivers included. When a proxy is configured for a target, a warning names the client once. Clients without the check use the proxy as usual. Check an address when it is stored too, with `OutgoingAddressGuard.CheckAsync(uri)`, so a person sees the refusal as a `400` and not as a failing delivery later.

### A system on a private network

An outside system that the company runs itself (a source-code server, an ERP) often has a private address, which the check refuses. Do not turn the check off for it: that also drops the pinning, the `https` requirement and the refusal of the cloud metadata address. Instead the operator lists the networks that one client may reach (hub ADR 0025), by the name the client was registered under:

```json
{
  "Eolent": {
    "OutgoingAddresses": {
      "Clients": {
        "Git.Server": { "AllowedNetworks": [ "10.20.0.0/16", "fd00:1234::/48" ] }
      }
    }
  }
}
```

As environment variables the entries are `Eolent__OutgoingAddresses__Clients__Git.Server__AllowedNetworks__0`, `__1` and so on. The client needs `o.CheckAddresses = true`.

- A private address is allowed only when the **resolved** address is inside one of the client's networks. A name with several addresses is allowed only when every one of them is public or allowed, and a call that needs the list is made to the first address of the answer only: if that address cannot be reached, the call fails and no other one is tried (for example a private name that also has an IPv6 address on a network without IPv6, when the resolver gives that one first). Pinning and `https` outside Development stay.
- Loopback, link-local (the cloud metadata address `169.254.169.254` and `fe80::/10`), unspecified and multicast addresses are refused whatever the list says, and so are the cloud metadata addresses `169.254.169.254`, `fd00:ec2::254`, `100.100.100.200` and `192.0.0.192`, although a listed range may cover them; an IPv4-mapped IPv6 address is judged as its IPv4 address.
- The host does not start, and the message names the entry or the client, when an entry is not a CIDR range, overlaps the addresses above, is not wholly inside `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, `100.64.0.0/10` or `fc00::/7`, when a name is not a registered client, when that client does not check addresses, or when the name is `Webhooks.Delivery`: subscriber addresses are tenant data and keep the strict check.
- Each client with a list is logged once at start-up, as a warning.
- The list comes from the deployment's configuration. `EolentHttpClientOptions.AllowedNetworks` sets one in code, for fixed values only; never fill either from a setting, an entity, a request or a subscription.
- **Never list a client whose targets a tenant sets.** The host refuses a list for `Webhooks.Delivery` by its name, but it cannot tell that about a client of your own.
- **A broad range is broad.** `10.0.0.0/8` lets the client reach the whole company network, services that trust the network included; a cloud can have other internal services in `100.64.0.0/10` and `fc00::/7` than the metadata addresses above. List the networks of the system and no more.

A module that stores an operator's target for such a client checks it with `OutgoingAddressGuard.ForClient("Git.Server").CheckAsync(uri)`; the guard without `ForClient` allows no private address.

A test deployment may exempt named targets (`Eolent:OutgoingAddresses:Exempt`, `host:port` items, with `services.AddEolentOutgoingAddresses(configuration)`); a Production host refuses to start with one.

## 4. Tests: one per failure the caller must survive

Outgoing calls are tested with a stub `HttpMessageHandler` that answers from a script, put in place of the real handler:

```csharp
services.AddEolentHttpClient<IRatesClient, CnbRatesClient>("Rates.Cnb", o => o.BaseAddress = new Uri("https://rates.example.com/"))
    .ConfigurePrimaryHttpMessageHandler(() => new ScriptedHandler(Recorded("cnb-2026-12-08.txt")));
```

Keep the recorded answers next to the tests (an answer of the real service, with any personal data or credential removed). Write one test for each thing the caller must survive: a normal answer, a timeout, a `5xx`, a malformed body, an empty answer (a holiday with no rates), and, for a job, a run that is repeated. Assert on the kind (`Assert.ThrowsAsync<OutgoingCallException>` and its `Kind`), not on the library's exception. `tests/Eolent.Kernel.Http.Tests` shows the pattern, `OutgoingFailureTests` against a stub server on loopback. WireMock.Net was considered and not adopted: its dependency tree brings a licence outside the allow-list (hub ADR 0005).

## 5. Webhooks

- **Out:** the webhooks module (`Eolent.Webhooks`) delivers events to subscribers' URLs as CloudEvents, signed with Standard Webhooks; a receiver verifies with any Standard Webhooks library using the secret shown when the subscription was created. During a rotation both signatures are sent, the new secret's first: some libraries (the .NET StandardWebhooks package among them) check only the first signature, so update a receiver's secret when you rotate. A subscription whose deliveries fail for 3 days is paused: a tenant reactivates it with `PATCH` (`active` true); a host subscription, which has no `PATCH` in this version, is deleted and created again (with a new secret). See `src/Eolent.Webhooks/AGENTS.md`.
- **In:** a call from an outside service is received by the module that owns its effect, on an endpoint mapped with the incoming-webhook helper of `Eolent.Kernel.AspNetCore`, which limits the body, sets the tenant from the endpoint, verifies the signature on the raw bytes with a secret setting, claims the sender's event id and runs the handler as the `system` actor. The handler answers quickly and leaves long work to a job.

## 6. A screen that needs an outside service (route B)

When a screen needs an address lookup, a register entry or a status from an outside service, the default is that the screen calls **an operation of your module** and the module calls the service from the server with a typed client (section 1): the module keeps the credential, checks the permission, validates the answer and audits what it stores. A screen calls the service from the browser itself only in the cases of hub ADR 0022 (no secret, an answer the server does not trust, nothing to audit, a service that accepts the application's origin), with `createServiceClient` of `@eolent/api-client`. The Eolent access token goes to the application's own API only; the module never forwards it to the service.

- **One operation per use, with its own permission.** `GET /api/v1/vat-checks/{number}`, not "call this address". The request names what to look up and never where to call or what to forward; an operation that passes on a URL, a header or a body of its caller is an open relay with the application's credentials, and the platform has none (ADR 0022 decision 6).
- **A screen waits only for a short call.** Give the client a total time of about 5 seconds, with an attempt time under it (`o.AttemptTimeout = TimeSpan.FromSeconds(2); o.TotalTimeout = TimeSpan.FromSeconds(5);`, the total may not be shorter than one attempt), so the form answers instead of hanging for the 30 seconds of section 1. Work that takes longer is a background job: the operation starts it and answers `202`, and the screen reads the run, see the hub's `spec/jobs.md`.
- **Errors are the module's own.** A call that cannot be answered (kinds `NoAnswer`, `CircuitOpen` and `NotConfigured`, or a `5xx` after the retries) becomes `503 Eolent.Unavailable`, which the problem details carry with `Retry-After`; the client throws an exception of its own when the call fails, and the application code that uses it catches that and rethrows `EolentUnavailableException(message, cause)`, as `ExternalGrants` in `Eolent.Identity.Application` does with `ExternalGrantsUnavailableException` for the permission service. A `4xx` of the service is mapped to a problem of the module (not found, invalid input). The service's own error body is never passed to the browser (ADR 0022 decision 7), and the log line of the client has no body either.
- **Whose credential.** *B1*, the application's own: a secret setting (section 2). A `global` credential goes only to an address that tenants cannot change; an address that a tenant sets is used only with that tenant's own `tenant` credential (section 3 and ADR 0022 decision 5). If the service decides by person, B1 is wrong: do not send the key and a user id you choose. *B3*, a connection the user made once at a service that does not trust your identity provider: a row of the module per user and service, with the refresh token in an encrypted column ([secrets](secrets.md)), the scopes and the time of the last use, which the user can see and delete; the connect flow runs through the server, so the refresh token never reaches the browser; deleting the row also calls the provider's revocation endpoint when it has one. A secret setting is never user-scoped. *B2*, a token for the service issued on behalf of the user (RFC 8693 token exchange), is not built yet; until it is, use B1 or B3.
- **Audit and idempotency as for any operation.** A stored result is an audited change; an operation with a side effect at the service takes an `Idempotency-Key` and passes one to the service when it accepts it (`request.SetRetryable()` only then, section 1). An answer that does not depend on the person (a register entry for a VAT number) may be cached per tenant for a configured time, so a busy form does not reach the service's limit.
- **Test it like any client** (section 4), and add the test of the failure the screen sees: the operation answers `503` when the stub times out.

## 7. Kafka

Where the other system already works with Apache Kafka, and you (the operator) trust it: the optional module `Eolent.Kafka` (hub `spec/kafka.md`), added with `eolent add kafka`. Modules publish and subscribe as before.

- **Out:** the events of the types in `Eolent:Kafka:EventTypes` go to the topic `Eolent:Kafka:TopicOut`, at least once, with the key `<tenantid>/<subject>`.
- **In:** a topic of `Eolent:Kafka:TopicsIn` is read into events for the subscribers that name their type; each `source` and `id` has one effect within 7 days. A topic is `Trusted` (the message names its tenant) or belongs to one `Tenant`. A message is refused when, among other things, its `source` is the application's own (`urn:eolent:`, however written) or it carries `data_base64`. A refused message is logged by topic, partition and offset, never with its content.
- **Trust and erasure:** whoever reads the topic out reads the events of all tenants, so it is never a tenant's own system (that gets webhooks). What was written cannot be taken back: set a retention on each topic and do not compact the topic out.
- **Failures:** sending and handling are the queued jobs `Kafka.Messages.Send` and `Kafka.Messages.Handle`; a failed one is run again with `Kafka.Messages.Retry`.
- **Deployment:** TLS is required outside Development; the SASL password is the secret setting `Kafka.Sasl.Password`; an Alpine image needs the package `libsasl`. The client's licences: the package's `THIRD-PARTY-NOTICES.md`.
