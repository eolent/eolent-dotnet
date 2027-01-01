using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Eolent.Kernel.Manifests;

#pragma warning disable CS1591 // The members mirror spec/module.schema.json, whose descriptions are their documentation.

// The model of a module manifest, format 0.2 (spec/module.schema.json in the hub). Lists are never null; absent
// optional values take the defaults the schema states. The model is read from JSON that has already passed the
// schema, so it does not repeat the schema's syntax rules.

/// <summary>Whether instances of an entity or calls of an operation belong to a tenant.</summary>
public enum Tenancy
{
    TenantScoped,
    None,

    /// <summary>Entities only (hub ADR 0017): every row belongs to the module's bound tenant, and the table has no tenant column.</summary>
    BoundTenant,
}

/// <summary>Who can hold a permission.</summary>
public enum PermissionScope
{
    Tenant,
    Host,
}

/// <summary>The level at which a setting can be overridden.</summary>
public enum SettingScope
{
    Global,
    Tenant,
    User,
}

/// <summary>The type of a feature or setting value.</summary>
public enum ManifestValueType
{
    Boolean,

    [JsonStringEnumMemberName("integer")]
    WholeNumber,

    Number,

    [JsonStringEnumMemberName("string")]
    Text,

    /// <summary>A string that is stored encrypted and never returned by the API (spec/settings.md section 2, ADR 0020). Settings only.</summary>
    Secret,
}

/// <summary>Whether a module publishes or subscribes to an event.</summary>
public enum EventDirection
{
    Publishes,
    Subscribes,
}

/// <summary>The risk class of an agent tool.</summary>
public enum AgentToolRisk
{
    Low,
    Medium,
    High,
}

/// <summary>An Eolent module manifest.</summary>
public sealed record ModuleManifest
{
    public required string ManifestVersion { get; init; }

    public required string Name { get; init; }

    public required string Version { get; init; }

    public string? DisplayName { get; init; }

    public string? Description { get; init; }

    public IReadOnlyList<ManifestDependency> Dependencies { get; init; } = [];

    public IReadOnlyList<PermissionDeclaration> Permissions { get; init; } = [];

    public IReadOnlyList<ManifestFeature> Features { get; init; } = [];

    public IReadOnlyList<ManifestSetting> Settings { get; init; } = [];

    public IReadOnlyList<ManifestEntity> Entities { get; init; } = [];

    public IReadOnlyList<ManifestEvent> Events { get; init; } = [];

    public IReadOnlyList<ManifestJob> Jobs { get; init; } = [];

    public IReadOnlyList<ManifestOperation> Operations { get; init; } = [];

    public IReadOnlyList<ManifestAgentTool> AgentTools { get; init; } = [];

    public IReadOnlyList<ManifestError> Errors { get; init; } = [];

    public ManifestUi? Ui { get; init; }

    public ManifestLocalization? Localization { get; init; }
}

/// <summary>A module this one depends on. An optional one may be missing: the application starts without it, and the module's code works without it (hub ADR 0023).</summary>
public sealed record ManifestDependency(string Name, string? VersionRange = null, bool Optional = false);

public sealed record PermissionDeclaration
{
    public required string Name { get; init; }

    public string? DisplayName { get; init; }

    public string? Description { get; init; }

    public string? Parent { get; init; }

    public PermissionScope Scope { get; init; } = PermissionScope.Tenant;

    /// <summary>Whether every active user of the tenant holds the permission through the built-in Everyone role (spec/permissions.md section 2).</summary>
    public bool HeldByEveryone { get; init; }
}

public sealed record ManifestFeature
{
    public required string Name { get; init; }

    public string? DisplayName { get; init; }

    public string? Description { get; init; }

    public required ManifestValueType ValueType { get; init; }

    /// <summary>The default as written in the manifest: a boolean, a number or a string.</summary>
    public JsonElement? Default { get; init; }
}

public sealed record ManifestSetting
{
    public required string Name { get; init; }

    public string? DisplayName { get; init; }

    public string? Description { get; init; }

    public required ManifestValueType ValueType { get; init; }

    public JsonElement? Default { get; init; }

    public SettingScope Scope { get; init; } = SettingScope.Global;
}

public sealed record ManifestEntity
{
    public required string Name { get; init; }

    public string? Description { get; init; }

    public Tenancy Tenancy { get; init; } = Tenancy.TenantScoped;

    public bool SoftDelete { get; init; }

    public bool Import { get; init; }

    /// <summary>A picture among the files of a record can be published at a public address (spec/files.md section 8, ADR 0053).</summary>
    public bool PublicImages { get; init; }

    /// <summary>A person who may read a record sees its history (spec/history.md).</summary>
    public bool History { get; init; }

    public bool Auditing { get; init; } = true;

    public bool AuditReads { get; init; }

    public IReadOnlyList<string> SensitiveProperties { get; init; } = [];

    /// <summary>Text properties, as in the API representation, that may also hold a text in other languages of the tenant (spec/content-languages.md).</summary>
    public IReadOnlyList<string> TranslatedProperties { get; init; } = [];

    /// <summary>When set, people see only the rows that belong to them (spec/record-access.md).</summary>
    public ManifestRecordAccess? RecordAccess { get; init; }

    /// <summary>The entity is the lines of this entity of the same module, written <c>Module.Entity</c> (spec/lines.md).</summary>
    public string? LinesOf { get; init; }

    /// <summary>Several records can be deleted, changed or restored in one request (spec/many-rows.md).</summary>
    public bool Bulk { get; init; }
}

/// <summary>Whose rows a person sees: its own (<c>person</c>) or its department's (<c>department</c>).</summary>
public enum RecordRule
{
    Person,
    Department,
}

/// <summary>The record access of an entity: the rule and the two permissions that lift it.</summary>
public sealed record ManifestRecordAccess
{
    public required RecordRule Rule { get; init; }

    public required string ReadAll { get; init; }

    public required string WriteAll { get; init; }
}

public sealed record ManifestEvent
{
    public required string Name { get; init; }

    public required EventDirection Direction { get; init; }

    public string? Entity { get; init; }

    public string? Description { get; init; }

    public string? DataSchema { get; init; }
}

/// <summary>How a job relates to tenants (spec/jobs.md section 2).</summary>
public enum JobTenancy
{
    /// <summary>One run for the deployment, with no tenant context.</summary>
    Host,

    /// <summary>One run per active tenant, each in that tenant's context.</summary>
    PerTenant,

    /// <summary>One run, in the bound tenant of the module.</summary>
    BoundTenant,
}

/// <summary>What happens to occurrences that fell while no instance of the application ran (spec/jobs.md section 3).</summary>
public enum MissedRuns
{
    /// <summary>The latest missed occurrence runs once.</summary>
    RunOnce,

    /// <summary>No missed occurrence runs.</summary>
    Skip,
}

/// <summary>A background job (spec/jobs.md section 2). Durations are ISO 8601 text as in the manifest; <see cref="Eolent.Kernel.Jobs.JobDefinition"/> reads them.</summary>
public sealed record ManifestJob
{
    public required string Name { get; init; }

    public string? DisplayName { get; init; }

    public string? Description { get; init; }

    public ManifestJobSchedule? Schedule { get; init; }

    public required JobTenancy Tenancy { get; init; }

    public string Timeout { get; init; } = "PT10M";

    public ManifestJobRetry Retry { get; init; } = new();

    public MissedRuns MissedRuns
    {
        get => _missedRuns ?? MissedRuns.RunOnce;
        init => _missedRuns = value;
    }

    /// <summary>Whether the manifest says <c>missedRuns</c>, which a queued job must not.</summary>
    internal bool DeclaresMissedRuns => _missedRuns is not null;

    private readonly MissedRuns? _missedRuns;

    public bool Queue { get; init; }

    public string? RunPermission { get; init; }
}

public sealed record ManifestJobSchedule
{
    public required string Cron { get; init; }

    public string TimeZone { get; init; } = "UTC";

    public string? Calendar { get; init; }
}

public sealed record ManifestJobRetry
{
    public int MaxAttempts { get; init; } = 3;

    public string Backoff { get; init; } = "PT1M";
}

public sealed record ManifestOperation
{
    public required string OperationId { get; init; }

    public required string Method { get; init; }

    public required string Path { get; init; }

    public string? Description { get; init; }

    public string? Permission { get; init; }

    public string? Feature { get; init; }

    public Tenancy Tenancy { get; init; } = Tenancy.TenantScoped;

    public string? Entity { get; init; }
}

public sealed record ManifestAgentTool
{
    public required string Operation { get; init; }

    public required string Description { get; init; }

    public required AgentToolRisk Risk { get; init; }

    public bool RequiresApproval { get; init; }
}

public sealed record ManifestError
{
    public required string Code { get; init; }

    public required int Status { get; init; }

    public string? Description { get; init; }

    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>A refusal that a person may confirm (spec/warnings.md).</summary>
    public bool Warning { get; init; }

    /// <summary>Who may confirm the warning: a tenant permission of the module; null means whoever may run the operation.</summary>
    public string? Permission { get; init; }
}

public sealed record ManifestUi
{
    public IReadOnlyList<ManifestUiRoute> Routes { get; init; } = [];

    public IReadOnlyList<ManifestUiMenuItem> Menu { get; init; } = [];
}

public sealed record ManifestUiRoute(string Path, string? TitleKey = null, string? Permission = null);

public sealed record ManifestUiMenuItem
{
    public required string Key { get; init; }

    public required string TitleKey { get; init; }

    public string? Route { get; init; }

    public string? Permission { get; init; }

    public int? Order { get; init; }

    public string? Parent { get; init; }
}

public sealed record ManifestLocalization
{
    public required string DefaultCulture { get; init; }

    public IReadOnlyList<string> Resources { get; init; } = [];
}
