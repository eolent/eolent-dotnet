using System;
using System.Linq;
using Eolent.Kernel.Data;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Loading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Load;

/// <summary>Makes an application a load program.</summary>
public static class LoadServiceCollectionExtensions
{
    /// <summary>
    /// Adds the load to a load program: the tables of the load map, ids that a create takes from the load, and no log line from inside a create. Call it after <c>AddEolent</c> and <c>AddLogging</c>, and then
    /// register a writer per entity (<see cref="LoadWriterServiceCollectionExtensions.AddEolentLoadWriter"/>). A web host does not call it: it then refuses to start.
    /// </summary>
    public static IServiceCollection AddEolentLoad(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(static d => d.ServiceType == typeof(LoadProgramMarker)))
        {
            return services;
        }

        services.AddEolentLoadMap();
        services.AddSingleton<LoadProgramMarker>();
        services.AddLogging();
        Decorate<IIdGenerator>(services, static inner => new LoadIdGenerator(inner));
        Decorate<ILoggerFactory>(services, static inner => new SilentInLoadLoggerFactory(inner));
        return services;
    }

    private static void Decorate<TService>(IServiceCollection services, Func<TService, TService> wrap)
        where TService : class
    {
        var original = services.LastOrDefault(static d => d.ServiceType == typeof(TService) && !d.IsKeyedService)
            ?? throw new InvalidOperationException($"AddEolentLoad needs {typeof(TService).Name}; call AddEolent first.");
        services.Replace(new ServiceDescriptor(typeof(TService), provider => wrap(
            (TService)(original.ImplementationInstance
                ?? original.ImplementationFactory?.Invoke(provider)
                ?? ActivatorUtilities.CreateInstance(provider, original.ImplementationType!))), original.Lifetime));
    }

    private sealed class LoadIdGenerator(IIdGenerator inner) : IIdGenerator
    {
        public Guid NewId() => LoadScope.Current?.NextId() ?? inner.NewId();
    }

    // A create may log what it creates, and a database error that EF logs can repeat a value (spec/load.md section 13): nothing is logged while a load scope is open. The run logs outside it.
    private sealed class SilentInLoadLoggerFactory(ILoggerFactory inner) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => new SilentInLoadLogger(inner.CreateLogger(categoryName));

        public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

        public void Dispose() => inner.Dispose();
    }

    private sealed class SilentInLoadLogger(ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => LoadScope.IsActive ? null : inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => !LoadScope.IsActive && inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!LoadScope.IsActive)
            {
                inner.Log(logLevel, eventId, state, exception, formatter);
            }
        }
    }
}
