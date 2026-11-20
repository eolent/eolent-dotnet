using System;

namespace Eolent.Kernel.Events;

/// <summary>Settings of the event envelope.</summary>
public sealed class EventOptions
{
    /// <summary>
    /// Resolves a relative <c>dataSchema</c> of a manifest event into the absolute URI that the envelope carries
    /// (spec/events.md section 2). Required when any module declares a relative <c>dataSchema</c> on a published event.
    /// </summary>
    public Uri? SchemaBaseUri { get; set; }
}
