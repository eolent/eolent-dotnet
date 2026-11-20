using System;

namespace Eolent.Kernel.Identifiers;

/// <summary>Creates identifiers for new entities and events. Ids are UUIDv7: they sort by creation time, which keeps database indexes compact.</summary>
public interface IIdGenerator
{
    /// <summary>A new UUIDv7 (RFC 9562).</summary>
    Guid NewId();
}

/// <summary>The default <see cref="IIdGenerator"/>: UUIDv7 stamped with the time of the injected <see cref="TimeProvider"/>.</summary>
public sealed class GuidV7IdGenerator : IIdGenerator
{
    private readonly TimeProvider _time;

    /// <summary>Creates the generator.</summary>
    public GuidV7IdGenerator(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    /// <inheritdoc />
    public Guid NewId() => Guid.CreateVersion7(_time.GetUtcNow());
}
