using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Audit.Api;
using Eolent.Bookings.Api;
using Eolent.Bookings.Application;
using Eolent.Bookings.Domain;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Shared.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Bookings.DataContract;

/// <summary>
/// The example of docs/integrations.md, "A call between two commits", on a real database: a booking that is confirmed at a supplier, with the
/// cases that are easy to get wrong. The supplier here is scripted behind the real HTTP client of the kernel.
/// </summary>
public abstract class OutsideCallContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid Jana = Guid.Parse("cccccccc-0000-4000-8000-0000000000c1");
    private static readonly DateTimeOffset Start = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);

    /// <summary>The connection string of a new, empty database.</summary>
    protected abstract string EmptyDatabase();

    protected abstract void UseProvider(DbContextOptionsBuilder builder, string connectionString);

    [Fact]
    public async Task A_booking_the_supplier_takes_is_confirmed_and_leaves_its_entries_and_one_event()
    {
        await using var world = World.Open(this);
        var id = await world.AddAsync();

        var booking = await world.ConfirmAsync(id);

        Assert.Equal((BookingState.Confirmed, "S-1", "BK-" + id.ToString("N")), (booking.State, booking.SupplierNumber, booking.Reference));
        Assert.Equal(1, world.Supplier.Posts);

        // Created; marked in flight; the answer stored, with its event.
        Assert.Equal(["audit:create", "audit:update", "audit:update", "bookings.booking.confirmed"], (await world.OutboxAsync()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_booking_the_supplier_refuses_is_refused()
    {
        await using var world = World.Open(this);
        var id = await world.AddAsync();
        world.Supplier.Mode = Behaviour.Refuse;

        Assert.Equal(BookingState.Refused, (await world.ConfirmAsync(id)).State);
        Assert.Equal(BookingState.Refused, (await world.ConfirmAsync(id)).State);

        Assert.Equal(1, world.Supplier.Posts);
        Assert.Single(await world.OutboxAsync(), "bookings.booking.refused");
    }

    [Theory]
    [InlineData(Behaviour.LoseTheAnswer)]
    [InlineData(Behaviour.FailAfterTheWork)]
    [InlineData(Behaviour.AnswerUnreadably)]
    public async Task Without_an_answer_the_booking_stays_in_flight_and_nothing_claims_success(Behaviour behaviour)
    {
        await using var world = World.Open(this);
        var id = await world.AddAsync();
        world.Supplier.Mode = behaviour;

        Assert.Equal(BookingState.InFlight, (await world.ConfirmAsync(id)).State);
        Assert.Equal(BookingState.InFlight, (await world.ConfirmAsync(id)).State);

        Assert.Equal(1, world.Supplier.Posts);
        Assert.DoesNotContain(await world.OutboxAsync(), static type => type.StartsWith("bookings.", StringComparison.Ordinal));

        world.Clock.Advance(SettleBookingsJob.SettleAfter + TimeSpan.FromSeconds(1));
        await world.SettleAsync();
        Assert.Equal(BookingState.Confirmed, (await world.FindAsync(id)).State);
    }

    [Fact]
    public async Task A_call_that_certainly_booked_nothing_leaves_the_booking_open_to_be_sent_again_under_the_same_reference()
    {
        await using var world = World.Open(this);
        var id = await world.AddAsync();
        world.Supplier.Mode = Behaviour.TurnAway;

        await Assert.ThrowsAsync<EolentUnavailableException>(() => world.ConfirmAsync(id));
        var open = await world.FindAsync(id);
        Assert.Equal(BookingState.Open, open.State);

        world.Supplier.Mode = Behaviour.Book;
        var booking = await world.ConfirmAsync(id);

        Assert.Equal((BookingState.Confirmed, open.Reference), (booking.State, booking.Reference));
    }

    [Fact]
    public async Task When_the_process_stops_between_the_call_and_the_second_commit_the_job_finishes_the_booking()
    {
        await using var world = World.Open(this);
        var id = await world.AddAsync();

        // The supplier books; the process is gone before the answer is committed.
        world.Supplier.OnBooked = () =>
        {
            world.Stop.Armed = true;
            return Task.CompletedTask;
        };
        await Assert.ThrowsAsync<ProcessStopped>(() => world.ConfirmAsync(id));
        Assert.Equal(BookingState.InFlight, (await world.FindAsync(id)).State);

        // Too early to judge: the job leaves it alone.
        await world.SettleAsync();
        Assert.Equal((BookingState.InFlight, 0), ((await world.FindAsync(id)).State, world.Supplier.Gets));

        world.Clock.Advance(SettleBookingsJob.SettleAfter + TimeSpan.FromSeconds(1));
        await world.SettleAsync();
        await world.SettleAsync();

        var booking = await world.FindAsync(id);
        Assert.Equal((BookingState.Confirmed, "S-1"), (booking.State, booking.SupplierNumber));
        Assert.Equal((1, 1), (world.Supplier.Posts, world.Supplier.Gets));
        Assert.Single(await world.OutboxAsync(), "bookings.booking.confirmed");
    }

    [Fact]
    public async Task A_booking_the_supplier_never_received_is_opened_again_by_the_job()
    {
        await using var world = World.Open(this);
        var id = await world.AddAsync();
        world.Supplier.Mode = Behaviour.NeverArrives;
        await world.ConfirmAsync(id);

        world.Clock.Advance(SettleBookingsJob.SettleAfter + TimeSpan.FromSeconds(1));
        await world.SettleAsync();

        Assert.Equal(BookingState.Open, (await world.FindAsync(id)).State);
    }

    [Fact]
    public async Task While_the_supplier_cannot_be_asked_the_job_fails_and_after_a_day_tells_a_person_once()
    {
        await using var world = World.Open(this);
        var id = await world.AddAsync();
        world.Supplier.Mode = Behaviour.LoseTheAnswer;
        await world.ConfirmAsync(id);
        world.Supplier.Down = true;

        world.Clock.Advance(SettleBookingsJob.SettleAfter + TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<EolentUnavailableException>(world.SettleAsync);
        Assert.DoesNotContain("bookings.booking.unsettled", await world.OutboxAsync());

        world.Clock.Advance(SettleBookingsJob.ReportAfter);
        await Assert.ThrowsAsync<EolentUnavailableException>(world.SettleAsync);
        world.Clock.Advance(TimeSpan.FromMinutes(5));
        await Assert.ThrowsAsync<EolentUnavailableException>(world.SettleAsync);

        Assert.Equal(BookingState.InFlight, (await world.FindAsync(id)).State);
        Assert.Single(await world.OutboxAsync(), "bookings.booking.unsettled");

        world.Supplier.Down = false;
        world.Clock.Advance(TimeSpan.FromMinutes(5));
        await world.SettleAsync();
        Assert.Equal(BookingState.Confirmed, (await world.FindAsync(id)).State);
    }

    [Fact]
    public async Task More_bookings_left_unanswered_than_a_page_do_not_keep_a_later_one_from_being_settled()
    {
        await using var world = World.Open(this);
        var stuck = await world.AddSentAsync(105);
        world.Supplier.Lookup = reference => stuck.Contains(reference) ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null;
        world.Clock.Advance(TimeSpan.FromSeconds(1));
        var later = await world.AddAsync();
        world.Supplier.Mode = Behaviour.LoseTheAnswer;
        await world.ConfirmAsync(later);

        world.Clock.Advance(SettleBookingsJob.SettleAfter + TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<EolentUnavailableException>(world.SettleAsync);

        Assert.Equal(BookingState.Confirmed, (await world.FindAsync(later)).State);
        Assert.Equal(106, world.Supplier.Asked.Distinct().Count());
    }

    [Fact]
    public async Task The_next_run_asks_first_about_the_booking_that_was_not_asked_about_for_the_longest()
    {
        await using var world = World.Open(this);
        world.Supplier.Mode = Behaviour.LoseTheAnswer;
        world.Supplier.Lookup = static _ => new HttpResponseMessage(HttpStatusCode.Forbidden);
        var first = await world.AddAsync();
        await world.ConfirmAsync(first);
        world.Clock.Advance(SettleBookingsJob.SettleAfter);
        var second = await world.AddAsync();
        await world.ConfirmAsync(second);

        // The second is too young for this run, which asks about the first only.
        world.Clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<EolentUnavailableException>(world.SettleAsync);
        var before = await world.FindAsync(first);
        world.Clock.Advance(SettleBookingsJob.SettleAfter);
        await Assert.ThrowsAsync<EolentUnavailableException>(world.SettleAsync);

        string Of(Guid id) => "BK-" + id.ToString("N");
        Assert.Equal([Of(first), Of(second), Of(first)], world.Supplier.Asked);

        // Asking is not a change of the booking: no new version and no audit entry.
        Assert.Equal(before.Version, (await world.FindAsync(first)).Version);
        Assert.Equal(4, (await world.OutboxAsync()).Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>Not Found</html>")]
    [InlineData("""{"code":"route_not_found"}""")]
    [InlineData("""{"code":"booking_not_found","reference":"BK-another"}""")]
    public async Task A_404_that_does_not_say_that_the_booking_is_missing_leaves_it_in_flight_and_is_reported(string body)
    {
        await using var world = World.Open(this);
        var id = await world.AddAsync();
        world.Supplier.Mode = Behaviour.LoseTheAnswer;
        await world.ConfirmAsync(id);
        world.Supplier.Lookup = _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(body) };

        world.Clock.Advance(SettleBookingsJob.ReportAfter + TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<EolentUnavailableException>(world.SettleAsync);

        Assert.Equal(BookingState.InFlight, (await world.FindAsync(id)).State);
        Assert.Single(await world.OutboxAsync(), "bookings.booking.unsettled");
        Assert.Contains(world.Log.Lines, line => line.Contains(id.ToString(), StringComparison.Ordinal) && line.Contains("404", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("text/html", "<html>private words</html>")]
    [InlineData("application/json", """{"number":"private words""")]
    [InlineData("application/json", """{"name":"private words"}""")]
    [InlineData("application/json", "null")]
    [InlineData("application/json; charset=private-words", """{"number":"S-9"}""")]
    public async Task An_answer_that_cannot_be_read_leaves_that_booking_in_flight_and_the_others_are_settled(string type, string body)
    {
        await using var world = World.Open(this);
        world.Supplier.Mode = Behaviour.LoseTheAnswer;
        var broken = await world.AddAsync();
        await world.ConfirmAsync(broken);
        world.Clock.Advance(TimeSpan.FromSeconds(1));
        var fine = await world.AddAsync();
        await world.ConfirmAsync(fine);
        world.Supplier.Lookup = reference =>
        {
            if (reference != "BK-" + broken.ToString("N"))
            {
                return null;
            }

            var content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(body));
            content.Headers.TryAddWithoutValidation("Content-Type", type);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        };

        world.Clock.Advance(SettleBookingsJob.SettleAfter + TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<EolentUnavailableException>(world.SettleAsync);

        Assert.Equal(BookingState.InFlight, (await world.FindAsync(broken)).State);
        Assert.Equal(BookingState.Confirmed, (await world.FindAsync(fine)).State);
        Assert.Contains(world.Log.Lines, line => line.Contains(broken.ToString(), StringComparison.Ordinal));
        Assert.DoesNotContain(world.Log.Lines, static line => line.Contains("private words", StringComparison.Ordinal) || line.Contains("private-words", StringComparison.Ordinal));
    }

    [Fact]
    public async Task When_another_writer_changes_the_row_the_commit_is_repeated_and_the_call_is_not()
    {
        await using var world = World.Open(this);
        var id = await world.AddAsync();

        // The other writer commits after the second step has loaded the row and before it saves it.
        world.Supplier.OnBooked = () =>
        {
            world.Race.Before = () => world.ChangeAsync(id, static b => b.Note = "window seat");
            return Task.CompletedTask;
        };
        var booking = await world.ConfirmAsync(id);

        Assert.Equal(1, world.Race.Lost);
        Assert.Equal((BookingState.Confirmed, "window seat"), (booking.State, booking.Note));
        Assert.Equal("window seat", (await world.FindAsync(id)).Note);
        Assert.Equal(1, world.Supplier.Posts);
        Assert.Single(await world.OutboxAsync(), "bookings.booking.confirmed");
    }

    [Fact]
    public async Task An_answer_that_comes_after_someone_else_settled_the_booking_is_stored_once()
    {
        await using var world = World.Open(this);
        var id = await world.AddAsync();
        world.Supplier.OnBooked = async () =>
        {
            world.Clock.Advance(SettleBookingsJob.SettleAfter + TimeSpan.FromSeconds(1));
            await world.SettleAsync();
        };

        Assert.Equal(BookingState.Confirmed, (await world.ConfirmAsync(id)).State);
        Assert.Single(await world.OutboxAsync(), "bookings.booking.confirmed");
    }

    [Fact]
    public async Task A_late_answer_of_an_earlier_sending_does_not_touch_the_booking_that_was_sent_again()
    {
        await using var world = World.Open(this);
        var id = await world.AddAsync();
        world.Supplier.Mode = Behaviour.NeverArrives;
        await world.ConfirmAsync(id);
        world.Clock.Advance(SettleBookingsJob.SettleAfter + TimeSpan.FromSeconds(1));
        await world.SettleAsync();
        await world.ConfirmAsync(id);

        await world.RecordAsync(id, 1, new SupplierAnswer(SupplierOutcome.Refused));

        var booking = await world.FindAsync(id);
        Assert.Equal((BookingState.InFlight, 2), (booking.State, booking.Sending));
    }

    [Fact]
    public async Task The_same_request_sent_twice_makes_one_booking()
    {
        await using var world = World.Open(this);
        var first = await world.AddAsync();
        var second = await world.AddAsync();

        await world.ConfirmAsync(first);
        await world.ConfirmAsync(first);
        Assert.Equal((1, 1), (world.Supplier.Posts, world.Supplier.Bookings));

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => world.ConfirmAsync(second))));
        Assert.Equal((2, 2), (world.Supplier.Posts, world.Supplier.Bookings));
        Assert.Equal(BookingState.Confirmed, (await world.FindAsync(second)).State);
    }

    public enum Behaviour
    {
        Book,
        Refuse,
        TurnAway,
        LoseTheAnswer,
        FailAfterTheWork,
        AnswerUnreadably,
        NeverArrives,
    }

    private sealed class ProcessStopped : Exception;

    private sealed class BookingsContext(DbContextOptions<BookingsContext> options, ITenantContext tenant, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, null, models);

    // The supplier: it books one reference once, answers a question about a reference, and can be told to misbehave.
    private sealed class ScriptedSupplier : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _bookings = new(StringComparer.Ordinal);
        private int _posts;
        private int _gets;

        public Behaviour Mode { get; set; }

        public bool Down { get; set; }

        public Func<Task>? OnBooked { get; set; }

        /// <summary>Answers a question about a reference instead of the supplier, when it returns something.</summary>
        public Func<string, HttpResponseMessage?>? Lookup { get; set; }

        /// <summary>The references asked about, in order.</summary>
        public List<string> Asked { get; } = [];

        public int Posts => _posts;

        public int Gets => _gets;

        public int Bookings => _bookings.Count;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                if (Down)
                {
                    // The supplier's system answers and tells nothing, say with a credential that has run out: not the same as "no such booking".
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                _gets++;
                var asked = Uri.UnescapeDataString(request.RequestUri!.Segments[^1]);
                Asked.Add(asked);
                if (Lookup?.Invoke(asked) is { } scripted)
                {
                    return scripted;
                }

                return _bookings.TryGetValue(asked, out var found)
                    ? Answer(HttpStatusCode.OK, found)
                    : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = JsonContent.Create(new { code = "booking_not_found", reference = asked }) };
            }

            Interlocked.Increment(ref _posts);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            var reference = body.GetProperty("reference").GetString()!;
            switch (Mode)
            {
                case Behaviour.Refuse:
                    return new HttpResponseMessage(HttpStatusCode.Conflict);
                case Behaviour.TurnAway:
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                case Behaviour.NeverArrives:
                    throw new HttpRequestException("connection refused");
            }

            string number;
            lock (_bookings)
            {
                if (!_bookings.TryGetValue(reference, out number!))
                {
                    _bookings[reference] = number = "S-" + (_bookings.Count + 1);
                }
            }

            if (OnBooked is { } then)
            {
                OnBooked = null;
                await then();
            }

            return Mode switch
            {
                Behaviour.LoseTheAnswer => throw new HttpRequestException("connection reset"),
                Behaviour.FailAfterTheWork => new HttpResponseMessage(HttpStatusCode.BadGateway),
                Behaviour.AnswerUnreadably => new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("<html>thank you</html>", System.Text.Encoding.UTF8, "text/html") },
                _ => Answer(HttpStatusCode.Created, number),
            };
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, string number) => new(status) { Content = JsonContent.Create(new { number }) };
    }

    // Ends the next save the way a stopped process does: nothing of it reaches the database.
    private sealed class StopBeforeSave : SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed)
            {
                Armed = false;
                throw new ProcessStopped();
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    // Runs another writer between the load and the save of a unit of work, once, and counts the saves that lose to it.
    private sealed class RaceBeforeSave : SaveChangesInterceptor
    {
        public Func<Task>? Before { get; set; }

        public int Lost { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Before is { } other)
            {
                Before = null;
                await other();
            }

            return result;
        }

        public override ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(ConcurrencyExceptionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Lost++;
            return ValueTask.FromResult(result);
        }
    }

    // Every log line of the host, the exception's text included.
    private sealed class CapturedLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Enqueue(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }

    // A host with the module, one tenant and one person; the job runs as the scheduler runs it, in the tenant and as the system.
    private sealed class World : IAsyncDisposable
    {
        private readonly ServiceProvider _services;

        private World(ServiceProvider services, ScriptedSupplier supplier, ManualClock clock, StopBeforeSave stop, RaceBeforeSave race)
            => (_services, Supplier, Clock, Stop, Race) = (services, supplier, clock, stop, race);

        public ScriptedSupplier Supplier { get; }

        public ManualClock Clock { get; }

        public StopBeforeSave Stop { get; }

        public RaceBeforeSave Race { get; }

        public CapturedLog Log { get; private init; } = null!;

        public static World Open(OutsideCallContract contract)
        {
            var (supplier, clock, stop, race) = (new ScriptedSupplier(), new ManualClock(Start), new StopBeforeSave(), new RaceBeforeSave());
            var connectionString = contract.EmptyDatabase();
            var services = new ServiceCollection();
            var log = new CapturedLog();
            services.AddLogging(b => b.AddProvider(log));
            services.AddSingleton<ICallerAccessor, AmbientCaller>();
            services.AddEolent(b => b.AddModule(new AuditModule()).AddModule(new BookingsModule()));
            services.AddEolentTenancy();
            services.AddEolentData<BookingsContext>((_, options) =>
            {
                contract.UseProvider(options, connectionString);
                options.AddInterceptors(stop, race);
            });
            services.AddEolentAudit();

            // The clock of the example only: the HTTP client of the kernel would wait between its retries on a clock that is the container's.
            services.AddScoped(s => new ConfirmBooking(s.GetRequiredService<IConflictRetry>(), s.GetRequiredService<ISupplier>(), clock));
            services.AddHttpClient("Bookings.Supplier").ConfigurePrimaryHttpMessageHandler(() => supplier);
            var provider = services.BuildServiceProvider(validateScopes: true);
            using var scope = provider.CreateScope();
            using var tenant = AmbientTenantContext.Use(TenantA);
            scope.ServiceProvider.GetRequiredService<BookingsContext>().Database.EnsureCreated();
            return new World(provider, supplier, clock, stop, race) { Log = log };
        }

        public ValueTask DisposeAsync() => _services.DisposeAsync();

        public Task<Guid> AddAsync() => AsPersonAsync(async services =>
        {
            var booking = new Booking { Id = Guid.CreateVersion7(), Item = "a room" };
            services.GetRequiredService<BookingsContext>().Add(booking);
            await services.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            return booking.Id;
        });

        // Bookings sent now and left in flight, without a call; their references.
        public Task<HashSet<string>> AddSentAsync(int count) => AsPersonAsync(async services =>
        {
            var bookings = Enumerable.Range(0, count).Select(static _ => new Booking { Id = Guid.CreateVersion7(), Item = "a room" }).ToList();
            foreach (var booking in bookings)
            {
                booking.Send(Clock.GetUtcNow());
                services.GetRequiredService<BookingsContext>().Add(booking);
            }

            await services.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            return bookings.Select(static b => b.Reference!).ToHashSet(StringComparer.Ordinal);
        });

        public Task<Booking> ConfirmAsync(Guid id) => AsPersonAsync(s => s.GetRequiredService<ConfirmBooking>().RunAsync(id, CancellationToken.None));

        public Task<Booking> RecordAsync(Guid id, int sending, SupplierAnswer answer)
            => AsPersonAsync(s => BookingAnswers.RecordAsync(s.GetRequiredService<IConflictRetry>(), id, sending, answer, CancellationToken.None));

        public Task<Booking> FindAsync(Guid id) => AsPersonAsync(async s => (await s.GetRequiredService<IBookingStore>().FindAsync(id, CancellationToken.None))!);

        public Task<bool> ChangeAsync(Guid id, Action<Booking> change) => AsPersonAsync(async s =>
        {
            change((await s.GetRequiredService<IBookingStore>().FindAsync(id, CancellationToken.None))!);
            await s.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            return true;
        });

        public async Task SettleAsync()
        {
            using var tenant = AmbientTenantContext.Use(TenantA);
            using var actor = AmbientEventContext.Use(new EventContext(TenantA, ActorType.System, null));
            await using var scope = _services.CreateAsyncScope();
            var job = ActivatorUtilities.CreateInstance<SettleBookingsJob>(scope.ServiceProvider, Clock);
            await job.RunAsync(new JobContext("Bookings.Jobs.Settle", Guid.CreateVersion7(), TenantA, Clock.GetUtcNow(), JobTrigger.Schedule, 1, 3), CancellationToken.None);
        }

        // What was published: an audit entry as "audit:<kind>", a module event as its type.
        public Task<List<string>> OutboxAsync() => AsPersonAsync(async s =>
        {
            var rows = await s.GetRequiredService<BookingsContext>().Outbox.AsNoTracking().ToListAsync();
            return rows.Select(static r => r.Type.StartsWith("bookings.", StringComparison.Ordinal)
                ? r.Type
                : "audit:" + JsonDocument.Parse(r.Json).RootElement.GetProperty("data").GetProperty("kind").GetString()).ToList();
        });

        private async Task<T> AsPersonAsync<T>(Func<IServiceProvider, Task<T>> work)
        {
            var caller = new Caller(PrincipalKind.User, Jana, TenantA);
            using var tenant = AmbientTenantContext.Use(TenantA);
            using var who = AmbientCaller.Use(caller);
            using var actor = AmbientEventContext.Use(CallerEvents.ContextOf(caller, TenantA));
            await using var scope = _services.CreateAsyncScope();
            return await work(scope.ServiceProvider);
        }
    }
}
