using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Translations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Kernel.Data;

/// <summary>One text of one record in another language than the main one (spec/content-languages.md section 9): the table <c>eolent_translations</c>.</summary>
public sealed class TranslationRow : ITenantScoped
{
    /// <summary>The tenant; the data layer sets it.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The entity as the audit log names it: <c>Module.Entity</c>.</summary>
    public string Entity { get; set; } = string.Empty;

    /// <summary>The identifier of the record, as the API shows it.</summary>
    public Guid RecordId { get; set; }

    /// <summary>The language, written as the setting had it when the text was first stored; compared without case.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>The property, as in the API representation.</summary>
    public string Property { get; set; } = string.Empty;

    /// <summary>The text.</summary>
    public string Text { get; set; } = string.Empty;
}

/// <summary>An entity whose records hold translations; registered with <see cref="TranslationServiceCollectionExtensions.AddEolentTranslations{TEntity}"/>.</summary>
/// <param name="Module">The manifest name of the module.</param>
/// <param name="Entity">The name of the entity in the manifest.</param>
/// <param name="Type">The class of the entity.</param>
public sealed record TranslatedRecords(string Module, string Entity, Type Type)
{
    /// <summary>The name in <see cref="TranslationRow.Entity"/> and in the audit log.</summary>
    public string Name => ManifestNaming.PascalModule(Module) + "." + Entity;
}

/// <summary>How the <c>translations</c> of a request change what is stored (spec/content-languages.md section 4).</summary>
public enum TranslationWrite
{
    /// <summary>A create or a merge patch: an absent language or property is unchanged, null or a blank text removes.</summary>
    Merge,

    /// <summary>A replacement (<c>PUT</c>): absent or null changes nothing; an object replaces the texts of the offered languages.</summary>
    Replace,
}

internal sealed class TranslationModel : IModuleModel
{
    public void Configure(ModelBuilder modelBuilder)
        => modelBuilder.Entity<TranslationRow>(entity =>
        {
            entity.ToTable("eolent_translations");
            entity.HasKey(static r => new { r.TenantId, r.Entity, r.RecordId, r.Language, r.Property });
            entity.Property(static r => r.Entity).HasMaxLength(128);
            entity.Property(static r => r.Language).HasMaxLength(35);
            entity.Property(static r => r.Property).HasMaxLength(64);
            entity.Property(static r => r.Text).IsRequired();
        });
}

/// <summary>
/// The translations of records (spec/content-languages.md): a module calls it from its own operations, so that what a caller may see and change of a translation is what it may see and change of the record.
/// The caller of each method has already found the record the way the operation finds it (tenant, record access, soft delete).
/// </summary>
public sealed class ContentTranslations
{
    private const string Member = "translations";

    private readonly EolentDbContext _context;
    private readonly ISettings _settings;
    private readonly IModuleCatalog _modules;
    private readonly IReadOnlyList<TranslatedRecords> _registered;

    /// <summary>Creates the service.</summary>
    public ContentTranslations(EolentDbContext context, ISettings settings, IModuleCatalog modules, IEnumerable<TranslatedRecords> registered)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(modules);
        ArgumentNullException.ThrowIfNull(registered);
        _context = context;
        _settings = settings;
        _modules = modules;
        _registered = [.. registered];
    }

    /// <summary>The <c>translations</c> of a record: the offered languages that have a text, each with the translated properties that have one.</summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> ReadAsync(object record, CancellationToken cancellationToken)
    {
        var shape = ShapeOf(record);
        var offered = await OfferedAsync(cancellationToken).ConfigureAwait(false);
        var id = shape.IdOf(record);
        var rows = await _context.Set<TranslationRow>().AsNoTracking().Where(r => r.Entity == shape.Name && r.RecordId == id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var result = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var language in offered)
        {
            // In the order the manifest lists the properties, whatever order the database answers in.
            var texts = shape.Properties.Keys.Select(property => rows.FirstOrDefault(r => Same(r.Language, language) && r.Property == property)).OfType<TranslationRow>()
                .ToDictionary(static r => r.Property, static r => r.Text, StringComparer.Ordinal);
            if (texts.Count > 0)
            {
                result[language] = texts;
            }
        }

        return result;
    }

    /// <summary>
    /// Stages what the member <c>translations</c> of <paramref name="body"/> says; the unit of work of the record saves it. Returns true when a text changes: the record is then changed too, so its version and
    /// audit entry follow, and the operation publishes its update event.
    /// </summary>
    /// <exception cref="EolentValidationException">A language that is not offered, a property that is not translated, a text that is too long or a value of the wrong shape; nothing is staged.</exception>
    public async Task<bool> ApplyAsync(object record, JsonElement body, TranslationWrite write, CancellationToken cancellationToken)
    {
        var shape = ShapeOf(record);
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty(Member, out var given) || (given.ValueKind == JsonValueKind.Null && write == TranslationWrite.Replace))
        {
            return false;
        }

        var offered = await OfferedAsync(cancellationToken).ConfigureAwait(false);
        var wanted = Read(given, shape, offered);
        var id = shape.IdOf(record);
        var rows = await _context.Set<TranslationRow>().Where(r => r.Entity == shape.Name && r.RecordId == id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var changed = false;
        foreach (var language in offered)
        {
            foreach (var property in shape.Properties.Keys)
            {
                var row = rows.FirstOrDefault(r => Same(r.Language, language) && r.Property == property);
                var stated = wanted.TryGetValue((language, property), out var text);
                // Null means every text of every offered language; a replacement removes what the object leaves out.
                if (!stated && given.ValueKind != JsonValueKind.Null && write == TranslationWrite.Merge)
                {
                    continue;
                }

                if (text is null)
                {
                    if (row is not null)
                    {
                        _context.Remove(row);
                        changed = true;
                    }
                }
                else if (row is null)
                {
                    _context.Add(new TranslationRow { Entity = shape.Name, RecordId = id, Language = language, Property = property, Text = text });
                    changed = true;
                }
                else if (!string.Equals(row.Text, text, StringComparison.Ordinal))
                {
                    row.Text = text;
                    changed = true;
                }
            }
        }

        if (changed && record is IVersioned && _context.Entry(record) is { State: EntityState.Unchanged } entry)
        {
            // The record changed with its texts: a new version, so that If-Match covers them.
            entry.Property(nameof(IVersioned.Version)).IsModified = true;
        }

        return changed;
    }

    /// <summary>
    /// The <c>localized</c> object of each record: the asked tag, and each translated property that has a value, in the asked language, else in its parent tags, else in the main one.
    /// <paramref name="leftOut"/> names the properties the representation does not have, such as long texts in a list.
    /// </summary>
    public async Task<IReadOnlyList<IReadOnlyDictionary<string, string>>> LocalizeAsync<T>(IReadOnlyList<T> records, string language, IReadOnlyCollection<string>? leftOut, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(language);
        if (records.Count == 0)
        {
            return [];
        }

        var shape = ShapeOf(records[0]);
        var offered = await OfferedAsync(cancellationToken).ConfigureAwait(false);
        var chain = CultureNegotiator.WithParents(language).Select(tag => offered.FirstOrDefault(o => Same(o, tag))).OfType<string>().ToList();
        var ids = records.Select(r => shape.IdOf(r)).ToList();
        var rows = chain.Count == 0
            ? []
            : await _context.Set<TranslationRow>().AsNoTracking().Where(r => r.Entity == shape.Name && ids.Contains(r.RecordId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var byRecord = rows.ToLookup(static r => r.RecordId);
        return [.. records.Select((record, index) =>
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal) { ["language"] = language };
            foreach (var property in shape.Properties.Keys.Where(p => leftOut?.Contains(p) != true))
            {
                var text = chain.Select(tag => byRecord[ids[index]].FirstOrDefault(r => Same(r.Language, tag) && r.Property == property)?.Text).FirstOrDefault(static t => t is not null)
                    ?? shape.PlainOf(record, property);
                if (text is not null)
                {
                    result[property] = text;
                }
            }

            return (IReadOnlyDictionary<string, string>)result;
        })];
    }

    /// <summary>
    /// The records that <paramref name="plain"/> matches and the records whose text in an offered language holds <paramref name="search"/>. <paramref name="searched"/> names the translated properties that
    /// <paramref name="plain"/> looks into.
    /// </summary>
    public async Task<IQueryable<T>> SearchAsync<T>(IQueryable<T> query, Expression<Func<T, bool>> plain, string search, IReadOnlyCollection<string> searched, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(plain);
        ArgumentNullException.ThrowIfNull(search);
        ArgumentNullException.ThrowIfNull(searched);
        var shape = ShapeOf(typeof(T));
        var offered = (await OfferedAsync(cancellationToken).ConfigureAwait(false)).Select(static l => l.ToUpperInvariant()).ToList();
        if (offered.Count == 0)
        {
            return query.Where(plain);
        }

        var properties = searched.ToList();
        var name = shape.Name;
        var key = shape.Key;
        var rows = _context.Set<TranslationRow>();
#pragma warning disable CA1304, CA1311, CA1862 // Translated to the database, where ToUpper is its own.
        Expression<Func<T, bool>> translated = e => rows.Any(r => r.Entity == name && r.RecordId == EF.Property<Guid>(e, key) && offered.Contains(r.Language.ToUpper())
            && properties.Contains(r.Property) && r.Text.Contains(search));
#pragma warning restore CA1304, CA1311, CA1862
        var parameter = plain.Parameters[0];
        var either = Expression.OrElse(plain.Body, new Swap(translated.Parameters[0], parameter).Visit(translated.Body));
        return query.Where(Expression.Lambda<Func<T, bool>>(either, parameter));
    }

    /// <summary>The translations of a record as one part of its version, for an imported entity: its table holds no version of its own (spec/content-languages.md section 9).</summary>
    public async Task<string> VersionPartAsync(object record, CancellationToken cancellationToken)
    {
        var shape = ShapeOf(record);
        var id = shape.IdOf(record);
        var rows = await _context.Set<TranslationRow>().AsNoTracking().Where(r => r.Entity == shape.Name && r.RecordId == id).ToListAsync(cancellationToken).ConfigureAwait(false);
        return RowVersions.Combine([.. rows.OrderBy(static r => r.Language, StringComparer.Ordinal).ThenBy(static r => r.Property, StringComparer.Ordinal).SelectMany(static r => new object[] { r.Language, r.Property, r.Text })]);
    }

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private async Task<IReadOnlyList<string>> OfferedAsync(CancellationToken cancellationToken)
        => [.. (await ContentLanguages.GetAsync(_settings, cancellationToken).ConfigureAwait(false)).Skip(1)];

    // The texts the request states, checked as a whole before anything is staged; a null text is a removal.
    private static Dictionary<(string Language, string Property), string?> Read(JsonElement given, Shape shape, IReadOnlyList<string> offered)
    {
        var wanted = new Dictionary<(string, string), string?>();
        var problems = new List<ValidationItem>();
        if (given.ValueKind == JsonValueKind.Null)
        {
            return wanted;
        }

        if (given.ValueKind != JsonValueKind.Object)
        {
            throw new EolentValidationException([ValidationItem.Invalid("/" + Member)]);
        }

        foreach (var language in given.EnumerateObject())
        {
            var pointer = "/" + Member + "/" + Escape(language.Name);
            if (offered.FirstOrDefault(o => Same(o, language.Name)) is not { } tag)
            {
                problems.Add(new ValidationItem("Eolent.Validation.UnknownValue", pointer));
                continue;
            }

            if (language.Value.ValueKind == JsonValueKind.Null)
            {
                foreach (var property in shape.Properties.Keys)
                {
                    wanted[(tag, property)] = null;
                }

                continue;
            }

            if (language.Value.ValueKind != JsonValueKind.Object)
            {
                problems.Add(ValidationItem.Invalid(pointer));
                continue;
            }

            foreach (var property in language.Value.EnumerateObject())
            {
                var propertyPointer = pointer + "/" + Escape(property.Name);
                if (!shape.Properties.TryGetValue(property.Name, out var max))
                {
                    problems.Add(new ValidationItem("Eolent.Validation.UnknownValue", propertyPointer));
                }
                else if (property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                {
                    problems.Add(ValidationItem.Invalid(propertyPointer));
                }
                else
                {
                    var text = property.Value.GetString();
                    if (text is not null && max is { } limit && text.Length > limit)
                    {
                        problems.Add(new ValidationItem("Eolent.Validation.TooLong", propertyPointer, null, new Dictionary<string, object?> { ["maxLength"] = limit }));
                    }

                    wanted[(tag, property.Name)] = string.IsNullOrWhiteSpace(text) ? null : text;
                }
            }
        }

        return problems.Count > 0 ? throw new EolentValidationException(problems) : wanted;
    }

    private static string Escape(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private Shape ShapeOf(object record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return ShapeOf(record.GetType());
    }

    private Shape ShapeOf(Type type)
    {
        var registered = _registered.FirstOrDefault(r => r.Type == type)
            ?? throw new InvalidOperationException($"{type.Name} has no translations: register it with AddEolentTranslations.");
        var declared = _modules.Find(registered.Module)?.Entities.FirstOrDefault(e => e.Name == registered.Entity)?.TranslatedProperties;
        if (declared is not { Count: > 0 })
        {
            throw new InvalidOperationException($"The entity \"{registered.Entity}\" of the module \"{registered.Module}\" lists no translatedProperties in its manifest.");
        }

        var model = _context.Model.FindEntityType(type) ?? throw new InvalidOperationException($"{type.Name} is not in the model.");
        var key = model.GetProperties().FirstOrDefault(static p => p.FindAnnotation(BoundTenantModelExtensions.Identifier) is not null)
            ?? (model.FindPrimaryKey() is { Properties.Count: 1 } primary ? primary.Properties[0] : null);
        if (key is null || key.ClrType != typeof(Guid))
        {
            throw new InvalidOperationException($"{type.Name} has no identifier of the type Guid.");
        }

        var properties = new Dictionary<string, int?>(StringComparer.Ordinal);
        var members = new Dictionary<string, IProperty>(StringComparer.Ordinal);
        foreach (var name in declared)
        {
            var property = model.GetProperties().FirstOrDefault(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name) == name);
            // spec/content-languages.md section 1: a key, a code or an enumeration is never translated.
            if (property is null || property.ClrType != typeof(string) || property.IsKey() || property.IsForeignKey() || name == "code")
            {
                throw new InvalidOperationException($"\"{name}\" of {type.Name} cannot be translated: only a text property that is no key, code or enumeration.");
            }

            properties[name] = property.GetMaxLength();
            members[name] = property;
        }

        return new Shape(registered.Name, key.Name, properties, record => (Guid)_context.Entry(record).Property(key.Name).CurrentValue!, (record, name) => (string?)_context.Entry(record).Property(members[name].Name).CurrentValue);
    }

    private sealed record Shape(string Name, string Key, IReadOnlyDictionary<string, int?> Properties, Func<object, Guid> IdOf, Func<object, string, string?> PlainOf);

    private sealed class Swap(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }
}

// The translations of a record that is deleted for good go with it, in the same unit of work; a soft delete is a change, so they stay.
internal sealed class TranslationsOfDeletedRecords(EolentDbContext context, IEnumerable<TranslatedRecords> registered) : IDeletionHandler
{
    public async Task DeletingAsync(IReadOnlyList<object> deleted, CancellationToken cancellationToken)
    {
        foreach (var records in registered)
        {
            var model = context.Model.FindEntityType(records.Type);
            var key = model?.GetProperties().FirstOrDefault(static p => p.FindAnnotation(BoundTenantModelExtensions.Identifier) is not null) ?? model?.FindPrimaryKey()?.Properties[0];
            var ids = key is null ? [] : deleted.Where(r => r.GetType() == records.Type).Select(r => (Guid)context.Entry(r).Property(key.Name).CurrentValue!).ToList();
            if (ids.Count == 0)
            {
                continue;
            }

            var name = records.Name;
            context.RemoveRange(await context.Set<TranslationRow>().Where(r => r.Entity == name && ids.Contains(r.RecordId)).ToListAsync(cancellationToken).ConfigureAwait(false));
        }
    }
}

/// <summary>Registers the translations of an entity.</summary>
public static class TranslationServiceCollectionExtensions
{
    /// <summary>
    /// Records of <typeparamref name="TEntity"/> hold translations of the properties its manifest entity lists in <c>translatedProperties</c>. Adds the table <c>eolent_translations</c> to the application's model,
    /// which needs a migration, and <see cref="ContentTranslations"/>.
    /// </summary>
    public static IServiceCollection AddEolentTranslations<TEntity>(this IServiceCollection services, string module, string entity)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(module);
        ArgumentException.ThrowIfNullOrEmpty(entity);
        services.AddSingleton(new TranslatedRecords(module, entity, typeof(TEntity)));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, TranslationModel>());
        services.TryAddScoped<ContentTranslations>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDeletionHandler, TranslationsOfDeletedRecords>());
        return services;
    }
}
