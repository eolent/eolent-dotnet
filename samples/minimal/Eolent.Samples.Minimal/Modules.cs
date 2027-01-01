using System;
using System.IO;
using System.Reflection;
using Eolent.Files.Api;
using Eolent.Kernel.Data;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Widgets.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Samples.Minimal;

/// <summary>Reads the manifests of the sample's two modules, which live in one assembly and so are embedded under their own names.</summary>
internal static class SampleManifests
{
    public static ModuleManifest Load(string resource, ManifestOptions options)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource) ?? throw new InvalidOperationException($"The embedded manifest {resource} is missing.");
        using var reader = new StreamReader(stream);
        return ManifestLoader.Load(reader.ReadToEnd(), resource, options);
    }
}

/// <summary>The sample's one module: a tenant-scoped entity, its permissions, its messages in two languages, and its jobs.</summary>
internal sealed class WidgetsModule : EolentModule
{
    public override ModuleManifest LoadManifest(ManifestOptions options) => SampleManifests.Load("modules/widgets.module.json", options);

    public override void ConfigureServices(IServiceCollection services)
    {
        // The files of a widget go with its row.
        services.AddRecordFiles<Widget>(WidgetEndpoints.Module, static w => w.Id);
        // The name of a widget may also have a text in other languages of the tenant (translatedProperties in the manifest).
        services.AddEolentTranslations<Widget>(WidgetEndpoints.Module, "Widget");
        services.AddEolentJob<TouchJob>("Widgets.Jobs.Touch");
        services.AddEolentJob<SlowJob>("Widgets.Jobs.Slow");
        services.AddEolentJob<FailJob>("Widgets.Jobs.Fail");
        services.AddEolentJob<QueueJob>(QueueConformance.Job);
        services.AddEolentJob<NothingJob>("Widgets.Jobs.Restricted");
        services.AddEolentJob<NothingJob>("Widgets.Jobs.HostTouch");
        services.AddEolentJob<DailyJob>("Widgets.Jobs.Daily");
    }
}
