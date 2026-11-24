using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;

namespace Eolent.Invoicing.Application;

/// <summary>The use cases of the catalog (PRD C1, C2, U1, P1 to P5): units, products, customer groups and settings, price lists and prices, and the price resolution.</summary>
public sealed class CatalogService
{
    private readonly ICatalogStore _store;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;

    /// <summary>Creates the service.</summary>
    public CatalogService(ICatalogStore store, IUnitOfWork unit, IIdGenerator ids, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        _store = store;
        _unit = unit;
        _ids = ids;
        _time = time;
    }

    private DateTimeOffset Now => _time.GetUtcNow();

    // --- units -------------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Creates a unit (PRD U1).</summary>
    public async Task<Unit> CreateUnitAsync(string? name, CancellationToken cancellationToken)
    {
        var text = Name(name, 100);
        await RefuseAsync(await _store.FindUnitByNameAsync(text, cancellationToken).ConfigureAwait(false), null, "Invoicing.Unit.NameExists").ConfigureAwait(false);
        var unit = new Unit { Id = _ids.NewId(), Name = text, CreatedAt = Now, UpdatedAt = Now };
        _store.Add(unit);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return unit;
    }

    /// <summary>One unit; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<Unit> GetUnitAsync(Guid id, CancellationToken cancellationToken) => await _store.GetUnitAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>The units by name.</summary>
    public Task<IReadOnlyList<Unit>> ListUnitsAsync(bool includeDeactivated, CancellationToken cancellationToken) => _store.ListUnitsAsync(includeDeactivated, cancellationToken);

    /// <summary>Renames a unit.</summary>
    public async Task RenameUnitAsync(Unit unit, Patch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(patch);
        patch.ThrowIfInvalid();
        var text = Name(patch.Apply("name", unit.Name), 100);
        await RefuseAsync(await _store.FindUnitByNameAsync(text, cancellationToken).ConfigureAwait(false), unit.Id, "Invoicing.Unit.NameExists").ConfigureAwait(false);
        unit.Name = text;
        unit.UpdatedAt = Now;
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deactivates a unit that no active product uses.</summary>
    public async Task DeactivateUnitAsync(Unit unit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unit);
        if (!unit.IsActive)
        {
            return;
        }

        if (await _store.CountActiveProductsOfUnitAsync(unit.Id, cancellationToken).ConfigureAwait(false) > 0)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Unit.InUse", "unitId")]);
        }

        unit.Status = MasterStatuses.Deactivated;
        unit.UpdatedAt = Now;
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reactivates a unit.</summary>
    public async Task ReactivateUnitAsync(Unit unit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unit);
        if (!unit.IsActive)
        {
            unit.Status = MasterStatuses.Active;
            unit.UpdatedAt = Now;
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // --- products ----------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Creates a product (PRD P1): a name, an optional SKU, an active unit.</summary>
    public async Task<Product> CreateProductAsync(string? name, string? sku, Guid? unitId, CancellationToken cancellationToken)
    {
        var text = Name(name, 255);
        var skuText = Sku(sku);
        await RequireUnitAsync(unitId, cancellationToken).ConfigureAwait(false);
        if (skuText is not null)
        {
            await RefuseAsync(await _store.FindProductBySkuAsync(skuText, cancellationToken).ConfigureAwait(false), null, "Invoicing.Product.SkuExists").ConfigureAwait(false);
        }

        var product = new Product { Id = _ids.NewId(), Name = text, Sku = skuText, UnitId = unitId!.Value, CreatedAt = Now, UpdatedAt = Now };
        _store.Add(product);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return product;
    }

    /// <summary>One product; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<Product> GetProductAsync(Guid id, CancellationToken cancellationToken) => await _store.GetProductAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>One product, or null.</summary>
    public Task<Product?> FindProductAsync(Guid id, CancellationToken cancellationToken) => _store.GetProductAsync(id, cancellationToken);

    /// <summary>The products by name, narrowed by a text in the name or the SKU.</summary>
    public Task<IReadOnlyList<Product>> ListProductsAsync(bool includeDeactivated, string? text, int limit, CancellationToken cancellationToken) => _store.ListProductsAsync(includeDeactivated, text, limit, cancellationToken);

    /// <summary>Changes a product with a JSON Merge Patch: the name, the SKU, the unit.</summary>
    public async Task UpdateProductAsync(Product product, Patch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(product);
        ArgumentNullException.ThrowIfNull(patch);
        patch.ThrowIfInvalid();
        var name = Name(patch.Apply("name", product.Name), 255);
        var sku = Sku(patch.Apply("sku", product.Sku));
        var unitId = patch.Has("unitId") ? patch.Id("unitId") : product.UnitId;
        if (unitId != product.UnitId)
        {
            await RequireUnitAsync(unitId, cancellationToken).ConfigureAwait(false);
        }

        if (sku is not null && sku != product.Sku)
        {
            await RefuseAsync(await _store.FindProductBySkuAsync(sku, cancellationToken).ConfigureAwait(false), product.Id, "Invoicing.Product.SkuExists").ConfigureAwait(false);
        }

        (product.Name, product.Sku, product.UnitId, product.UpdatedAt) = (name, sku, unitId!.Value, Now);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deactivates a product: no new line uses it.</summary>
    public async Task SetProductActiveAsync(Product product, bool active, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(product);
        if (product.IsActive != active)
        {
            product.Status = active ? MasterStatuses.Active : MasterStatuses.Deactivated;
            product.UpdatedAt = Now;
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // --- customer groups and customer settings -----------------------------------------------------------------------------------------------------------

    /// <summary>Creates a customer group (PRD C2).</summary>
    public async Task<CustomerGroup> CreateGroupAsync(string? name, CancellationToken cancellationToken)
    {
        var text = Name(name, 255);
        await RefuseAsync(await _store.FindGroupByNameAsync(text, cancellationToken).ConfigureAwait(false), null, "Invoicing.CustomerGroup.NameExists").ConfigureAwait(false);
        var group = new CustomerGroup { Id = _ids.NewId(), Name = text, CreatedAt = Now, UpdatedAt = Now };
        _store.Add(group);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return group;
    }

    /// <summary>One group; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<CustomerGroup> GetGroupAsync(Guid id, CancellationToken cancellationToken) => await _store.GetGroupAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>The groups by name.</summary>
    public Task<IReadOnlyList<CustomerGroup>> ListGroupsAsync(bool includeDeactivated, CancellationToken cancellationToken) => _store.ListGroupsAsync(includeDeactivated, cancellationToken);

    /// <summary>Renames a group.</summary>
    public async Task RenameGroupAsync(CustomerGroup group, Patch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(patch);
        patch.ThrowIfInvalid();
        var text = Name(patch.Apply("name", group.Name), 255);
        await RefuseAsync(await _store.FindGroupByNameAsync(text, cancellationToken).ConfigureAwait(false), group.Id, "Invoicing.CustomerGroup.NameExists").ConfigureAwait(false);
        group.Name = text;
        group.UpdatedAt = Now;
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deactivates a group that no customer and no price list uses.</summary>
    public async Task DeactivateGroupAsync(CustomerGroup group, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (!group.IsActive)
        {
            return;
        }

        if (await _store.GroupIsUsedAsync(group.Id, cancellationToken).ConfigureAwait(false))
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.CustomerGroup.InUse", "groupId")]);
        }

        group.Status = MasterStatuses.Deactivated;
        group.UpdatedAt = Now;
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reactivates a group.</summary>
    public async Task ReactivateGroupAsync(CustomerGroup group, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (!group.IsActive)
        {
            group.Status = MasterStatuses.Active;
            group.UpdatedAt = Now;
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The invoicing settings of a customer, or null when it has none yet.</summary>
    public Task<CustomerSettings?> GetSettingsAsync(Guid customerCompanyId, CancellationToken cancellationToken) => _store.GetSettingsAsync(customerCompanyId, cancellationToken);

    /// <summary>Sets the group and the invoicing e-mail of a customer (PRD C1); a customer that has none gets them, one that has them is changed. The group must be active.</summary>
    public async Task<CustomerSettings> SetSettingsAsync(Guid customerCompanyId, Guid? groupId, string? email, CancellationToken cancellationToken)
    {
        var address = string.IsNullOrWhiteSpace(email) ? null : email.Trim();
        if (address is not null && (address.Length > 320 || !address.Contains('@', StringComparison.Ordinal)))
        {
            throw new EolentValidationException([ValidationItem.Invalid("invoicingEmail")]);
        }

        if (groupId is { } id && (await _store.GetGroupAsync(id, cancellationToken).ConfigureAwait(false) is not { IsActive: true }))
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.CustomerGroup.NotFound", "customerGroupId")]);
        }

        var settings = await _store.GetSettingsAsync(customerCompanyId, cancellationToken).ConfigureAwait(false);
        if (settings is null)
        {
            settings = new CustomerSettings { Id = _ids.NewId(), CustomerCompanyId = customerCompanyId, CreatedAt = Now };
            _store.Add(settings);
        }

        (settings.CustomerGroupId, settings.InvoicingEmail, settings.UpdatedAt) = (groupId, address, Now);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return settings;
    }

    // --- price lists and prices --------------------------------------------------------------------------------------------------------------------------

    /// <summary>Creates a price list (PRD P2) for an active customer group.</summary>
    public async Task<PriceList> CreatePriceListAsync(string? name, Guid? groupId, DateOnly? validFrom, DateOnly? validTo, CancellationToken cancellationToken)
    {
        var text = Name(name, 255);
        await RequireGroupAsync(groupId, cancellationToken).ConfigureAwait(false);
        CheckPeriod(validFrom, validTo);
        var list = new PriceList { Id = _ids.NewId(), Name = text, CustomerGroupId = groupId!.Value, ValidFrom = validFrom, ValidTo = validTo, CreatedAt = Now, UpdatedAt = Now };
        _store.Add(list);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return list;
    }

    /// <summary>One price list; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<PriceList> GetPriceListAsync(Guid id, CancellationToken cancellationToken) => await _store.GetPriceListAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>The price lists by name.</summary>
    public Task<IReadOnlyList<PriceList>> ListPriceListsAsync(bool includeDeactivated, CancellationToken cancellationToken) => _store.ListPriceListsAsync(includeDeactivated, cancellationToken);

    /// <summary>Changes a price list with a JSON Merge Patch: the name, the group, the period.</summary>
    public async Task UpdatePriceListAsync(PriceList list, Patch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(patch);
        patch.ThrowIfInvalid();
        var name = Name(patch.Apply("name", list.Name), 255);
        var group = patch.Has("customerGroupId") ? patch.Id("customerGroupId") : list.CustomerGroupId;
        var from = patch.Has("validFrom") ? patch.Date("validFrom") : list.ValidFrom;
        var to = patch.Has("validTo") ? patch.Date("validTo") : list.ValidTo;
        if (group != list.CustomerGroupId)
        {
            await RequireGroupAsync(group, cancellationToken).ConfigureAwait(false);
        }

        CheckPeriod(from, to);
        (list.Name, list.CustomerGroupId, list.ValidFrom, list.ValidTo, list.UpdatedAt) = (name, group!.Value, from, to, Now);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deactivates or reactivates a price list.</summary>
    public async Task SetPriceListActiveAsync(PriceList list, bool active, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(list);
        if (list.IsActive != active)
        {
            list.Status = active ? MasterStatuses.Active : MasterStatuses.Deactivated;
            list.UpdatedAt = Now;
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Deletes a price list that has no prices (PRD P2).</summary>
    public async Task DeletePriceListAsync(PriceList list, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(list);
        if (await _store.PriceListHasPricesAsync(list.Id, cancellationToken).ConfigureAwait(false))
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.PriceList.HasPrices", "priceListId")]);
        }

        _store.Remove(list);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The prices of a price list.</summary>
    public Task<IReadOnlyList<ProductPrice>> ListPricesAsync(Guid priceListId, CancellationToken cancellationToken) => _store.ListPricesAsync(priceListId, cancellationToken);

    /// <summary>Adds the price of one unit of a product to a list (PRD P3): not negative, in a currency or in any, one per product, list and currency.</summary>
    public async Task<ProductPrice> CreatePriceAsync(Guid priceListId, Guid? productId, string? currency, decimal? unitPrice, CancellationToken cancellationToken)
    {
        _ = await GetPriceListAsync(priceListId, cancellationToken).ConfigureAwait(false);
        var code = CheckPrice(unitPrice, currency);
        if (productId is null || await _store.GetProductAsync(productId.Value, cancellationToken).ConfigureAwait(false) is null)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Price.ProductNotFound", "productId")]);
        }

        await RefuseAsync(await _store.FindPriceAsync(priceListId, productId.Value, code ?? ProductPrice.AnyCurrency, cancellationToken).ConfigureAwait(false), null, "Invoicing.Price.Exists").ConfigureAwait(false);
        var price = new ProductPrice { Id = _ids.NewId(), PriceListId = priceListId, ProductId = productId.Value, UnitPrice = unitPrice!.Value, CreatedAt = Now, UpdatedAt = Now };
        price.SetCurrency(code);
        _store.Add(price);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return price;
    }

    /// <summary>One price; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<ProductPrice> GetPriceAsync(Guid id, CancellationToken cancellationToken) => await _store.GetPriceAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>Changes the price of a price: the amount and the currency.</summary>
    public async Task UpdatePriceAsync(ProductPrice price, Patch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(price);
        ArgumentNullException.ThrowIfNull(patch);
        patch.ThrowIfInvalid();
        var amount = patch.Has("unitPrice") ? patch.Number("unitPrice") : price.UnitPrice;
        var currency = CheckPrice(amount, patch.Has("currency") ? patch.Get("currency") : price.Currency);
        if ((currency ?? ProductPrice.AnyCurrency) != price.CurrencyKey)
        {
            await RefuseAsync(await _store.FindPriceAsync(price.PriceListId, price.ProductId, currency ?? ProductPrice.AnyCurrency, cancellationToken).ConfigureAwait(false), price.Id, "Invoicing.Price.Exists").ConfigureAwait(false);
        }

        price.UnitPrice = amount!.Value;
        price.SetCurrency(currency);
        price.UpdatedAt = Now;
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a price.</summary>
    public async Task DeletePriceAsync(ProductPrice price, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(price);
        _store.Remove(price);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The price that applies to a product for a customer on a day in a currency (PRD P4, P5): none when the customer has no group, or no list of the group is valid on the day with a price for the product in that currency or in any.
    /// </summary>
    public async Task<ResolvedPrice?> ResolveAsync(Guid customerCompanyId, Guid productId, DateOnly day, string currency, CancellationToken cancellationToken)
    {
        var settings = await _store.GetSettingsAsync(customerCompanyId, cancellationToken).ConfigureAwait(false);
        if (settings?.CustomerGroupId is not { } group)
        {
            return null;
        }

        return PriceResolver.Resolve(await _store.ListPricesOfProductAsync(productId, cancellationToken).ConfigureAwait(false), group, day, currency);
    }

    // --- helpers -----------------------------------------------------------------------------------------------------------------------------------------

    private static string Name(string? name, int max)
    {
        var text = name?.Trim();
        return string.IsNullOrEmpty(text) || text.Length > max ? throw new EolentValidationException([ValidationItem.Invalid("name")]) : text;
    }

    private static string? Sku(string? sku)
    {
        var text = sku?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > 100 ? throw new EolentValidationException([ValidationItem.Invalid("sku")]) : text;
    }

    private static string? CheckPrice(decimal? amount, string? currency)
    {
        if (amount is null or < 0m || decimal.Round(amount.Value, 2) != amount)
        {
            throw new EolentValidationException([ValidationItem.Invalid("unitPrice")]);
        }

        if (string.IsNullOrWhiteSpace(currency))
        {
            return null;
        }

        return InvoicingRules.IsCurrency(currency) ? currency : throw new EolentValidationException([ValidationItem.Invalid("currency")]);
    }

    private static void CheckPeriod(DateOnly? from, DateOnly? to)
    {
        if (from is not null && to is not null && from > to)
        {
            throw new EolentValidationException([ValidationItem.Invalid("validTo")]);
        }
    }

    private static Task RefuseAsync(Guid? existing, Guid? self, string code)
        => existing is { } other && other != self
            ? throw new EolentValidationException([new ValidationItem(code, "name", null, new Dictionary<string, object?> { ["existingId"] = other })])
            : Task.CompletedTask;

    private async Task RequireUnitAsync(Guid? unitId, CancellationToken cancellationToken)
    {
        if (unitId is null || await _store.GetUnitAsync(unitId.Value, cancellationToken).ConfigureAwait(false) is not { IsActive: true })
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Product.UnitNotActive", "unitId")]);
        }
    }

    private async Task RequireGroupAsync(Guid? groupId, CancellationToken cancellationToken)
    {
        if (groupId is null || await _store.GetGroupAsync(groupId.Value, cancellationToken).ConfigureAwait(false) is not { IsActive: true })
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.CustomerGroup.NotFound", "customerGroupId")]);
        }
    }
}
