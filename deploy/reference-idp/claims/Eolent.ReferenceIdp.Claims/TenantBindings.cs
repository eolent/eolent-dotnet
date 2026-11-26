using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Eolent.ReferenceIdp.Claims;

/// <summary>The outcome of asking for a tenant of an organisation.</summary>
internal enum BindingOutcome
{
    /// <summary>The organisation owns the tenant (new or already bound): the claim may be given.</summary>
    Bound,

    /// <summary>Another organisation owns the tenant, or this organisation is bound to another tenant: no claim.</summary>
    Conflict,
}

/// <summary>
/// The first-binding guard. The tenant id of an organisation is read from its metadata, so whoever can write the metadata chooses the tenant of every token of that organisation. The guard keeps the
/// first binding it sees (organisation to tenant) in a small file and refuses (a) a tenant already bound to another organisation and (b) a changed tenant id of a bound organisation. The map of an
/// organisation is written <b>only</b> for the first organisation of a tenant, so correcting the metadata of the first one can never silently bind a second one. Changing a binding is an operator step:
/// delete the entry (or <c>up.sh reset</c>).
/// </summary>
internal sealed class TenantBindings
{
    private readonly object gate = new();
    private readonly string path;
    private readonly Dictionary<string, Guid> organisations = [];
    private readonly Dictionary<Guid, string> tenants = [];
    private DateTime loadedAt;

    public TenantBindings(string path)
    {
        this.path = path;
        Load();
    }

    /// <summary>(Re)reads the file. An operator changes a binding by editing or deleting it, which must take effect without a restart.</summary>
    private void Load()
    {
        organisations.Clear();
        tenants.Clear();
        if (File.Exists(path))
        {
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(path)) ?? new Stored();
            foreach (var (organisation, tenant) in stored.Organisations)
            {
                organisations[organisation] = tenant;
                tenants[tenant] = organisation;
            }

            loadedAt = File.GetLastWriteTimeUtc(path);
        }
        else
        {
            loadedAt = DateTime.MinValue;
        }
    }

    /// <summary>Decides whether the organisation may carry the tenant, recording the binding when it is the first one.</summary>
    public BindingOutcome Bind(string organisation, Guid tenant)
    {
        lock (gate)
        {
            var onDisk = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
            if (onDisk != loadedAt)
            {
                Load();
            }

            if (organisations.TryGetValue(organisation, out var bound))
            {
                return bound == tenant ? BindingOutcome.Bound : BindingOutcome.Conflict;
            }

            if (tenants.TryGetValue(tenant, out var owner) && owner != organisation)
            {
                return BindingOutcome.Conflict;
            }

            organisations[organisation] = tenant;
            tenants[tenant] = organisation;
            Save();
            return BindingOutcome.Bound;
        }
    }

    private void Save()
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new Stored { Organisations = new Dictionary<string, Guid>(organisations) }));
        File.Move(temporary, path, overwrite: true);
        loadedAt = File.GetLastWriteTimeUtc(path);
    }

    private sealed class Stored
    {
        public Dictionary<string, Guid> Organisations { get; init; } = [];
    }
}
