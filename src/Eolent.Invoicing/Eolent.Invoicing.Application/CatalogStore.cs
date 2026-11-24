using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Domain;

namespace Eolent.Invoicing.Application;

/// <summary>The persistence of the catalog: units, products, customer groups, customer settings, price lists and prices (PRD C1, C2, U1, P1 to P3).</summary>
public interface ICatalogStore
{
    /// <summary>One tracked unit, or null.</summary>
    Task<Unit?> GetUnitAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The units by name; the deactivated ones only with <paramref name="includeDeactivated"/>.</summary>
    Task<IReadOnlyList<Unit>> ListUnitsAsync(bool includeDeactivated, CancellationToken cancellationToken);

    /// <summary>The id of the unit with this name, or null.</summary>
    Task<Guid?> FindUnitByNameAsync(string name, CancellationToken cancellationToken);

    /// <summary>How many active products use the unit.</summary>
    Task<int> CountActiveProductsOfUnitAsync(Guid unitId, CancellationToken cancellationToken);

    /// <summary>One tracked product, or null.</summary>
    Task<Product?> GetProductAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The products by name; the deactivated ones only with <paramref name="includeDeactivated"/>; the text is part of the name or the SKU when given.</summary>
    Task<IReadOnlyList<Product>> ListProductsAsync(bool includeDeactivated, string? text, int limit, CancellationToken cancellationToken);

    /// <summary>The id of the product with this SKU, or null.</summary>
    Task<Guid?> FindProductBySkuAsync(string sku, CancellationToken cancellationToken);

    /// <summary>One tracked customer group, or null.</summary>
    Task<CustomerGroup?> GetGroupAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The customer groups by name; the deactivated ones only with <paramref name="includeDeactivated"/>.</summary>
    Task<IReadOnlyList<CustomerGroup>> ListGroupsAsync(bool includeDeactivated, CancellationToken cancellationToken);

    /// <summary>The id of the group with this name, or null.</summary>
    Task<Guid?> FindGroupByNameAsync(string name, CancellationToken cancellationToken);

    /// <summary>Whether customers or price lists use the group.</summary>
    Task<bool> GroupIsUsedAsync(Guid groupId, CancellationToken cancellationToken);

    /// <summary>The tracked settings of a customer, or null.</summary>
    Task<CustomerSettings?> GetSettingsAsync(Guid customerCompanyId, CancellationToken cancellationToken);

    /// <summary>One tracked price list, or null.</summary>
    Task<PriceList?> GetPriceListAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The price lists by name; the deactivated ones only with <paramref name="includeDeactivated"/>.</summary>
    Task<IReadOnlyList<PriceList>> ListPriceListsAsync(bool includeDeactivated, CancellationToken cancellationToken);

    /// <summary>Whether the price list has prices.</summary>
    Task<bool> PriceListHasPricesAsync(Guid priceListId, CancellationToken cancellationToken);

    /// <summary>One tracked price, or null.</summary>
    Task<ProductPrice?> GetPriceAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The prices of a price list, by product.</summary>
    Task<IReadOnlyList<ProductPrice>> ListPricesAsync(Guid priceListId, CancellationToken cancellationToken);

    /// <summary>The id of the price of this product in this list in this currency (<see cref="ProductPrice.CurrencyKey"/>), or null.</summary>
    Task<Guid?> FindPriceAsync(Guid priceListId, Guid productId, string currencyKey, CancellationToken cancellationToken);

    /// <summary>Every price of a product with the list it is in: what the price resolution chooses from.</summary>
    Task<IReadOnlyList<(ProductPrice Price, PriceList List)>> ListPricesOfProductAsync(Guid productId, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new unit.</summary>
    void Add(Unit unit);

    /// <summary>Starts tracking a new product.</summary>
    void Add(Product product);

    /// <summary>Starts tracking a new customer group.</summary>
    void Add(CustomerGroup group);

    /// <summary>Starts tracking new customer settings.</summary>
    void Add(CustomerSettings settings);

    /// <summary>Starts tracking a new price list.</summary>
    void Add(PriceList list);

    /// <summary>Starts tracking a new price.</summary>
    void Add(ProductPrice price);

    /// <summary>Stops a price list from existing.</summary>
    void Remove(PriceList list);

    /// <summary>Stops a price from existing.</summary>
    void Remove(ProductPrice price);
}
