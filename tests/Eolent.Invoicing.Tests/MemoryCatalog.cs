using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;

namespace Eolent.Invoicing.Tests;

/// <summary>The catalog store as lists in memory.</summary>
internal sealed class MemoryCatalog : ICatalogStore
{
    public List<Unit> Units { get; } = [];

    public List<Product> Products { get; } = [];

    public List<CustomerGroup> Groups { get; } = [];

    public List<CustomerSettings> Settings { get; } = [];

    public List<PriceList> Lists { get; } = [];

    public List<ProductPrice> Prices { get; } = [];

    public Task<Unit?> GetUnitAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Units.SingleOrDefault(r => r.Id == id));

    public Task<IReadOnlyList<Unit>> ListUnitsAsync(bool includeDeactivated, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Unit>>([.. Units.Where(r => includeDeactivated || r.IsActive)]);

    public Task<Guid?> FindUnitByNameAsync(string name, CancellationToken cancellationToken) => Task.FromResult(Units.FirstOrDefault(r => r.Name == name)?.Id);

    public Task<int> CountActiveProductsOfUnitAsync(Guid unitId, CancellationToken cancellationToken) => Task.FromResult(Products.Count(p => p.UnitId == unitId && p.IsActive));

    public Task<Product?> GetProductAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Products.SingleOrDefault(r => r.Id == id));

    public Task<IReadOnlyList<Product>> ListProductsAsync(bool includeDeactivated, string? text, int limit, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<Product>>([.. Products.Where(p => (includeDeactivated || p.IsActive) && (text is null || p.Name.Contains(text, StringComparison.OrdinalIgnoreCase))).Take(limit)]);

    public Task<Guid?> FindProductBySkuAsync(string sku, CancellationToken cancellationToken) => Task.FromResult(Products.FirstOrDefault(r => r.Sku == sku)?.Id);

    public Task<CustomerGroup?> GetGroupAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Groups.SingleOrDefault(r => r.Id == id));

    public Task<IReadOnlyList<CustomerGroup>> ListGroupsAsync(bool includeDeactivated, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CustomerGroup>>([.. Groups.Where(r => includeDeactivated || r.IsActive)]);

    public Task<Guid?> FindGroupByNameAsync(string name, CancellationToken cancellationToken) => Task.FromResult(Groups.FirstOrDefault(r => r.Name == name)?.Id);

    public Task<bool> GroupIsUsedAsync(Guid groupId, CancellationToken cancellationToken) => Task.FromResult(Settings.Any(s => s.CustomerGroupId == groupId) || Lists.Any(l => l.CustomerGroupId == groupId));

    public Task<CustomerSettings?> GetSettingsAsync(Guid customerCompanyId, CancellationToken cancellationToken) => Task.FromResult(Settings.SingleOrDefault(s => s.CustomerCompanyId == customerCompanyId));

    public Task<PriceList?> GetPriceListAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Lists.SingleOrDefault(r => r.Id == id));

    public Task<IReadOnlyList<PriceList>> ListPriceListsAsync(bool includeDeactivated, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<PriceList>>([.. Lists.Where(r => includeDeactivated || r.IsActive)]);

    public Task<bool> PriceListHasPricesAsync(Guid priceListId, CancellationToken cancellationToken) => Task.FromResult(Prices.Any(p => p.PriceListId == priceListId));

    public Task<ProductPrice?> GetPriceAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Prices.SingleOrDefault(r => r.Id == id));

    public Task<IReadOnlyList<ProductPrice>> ListPricesAsync(Guid priceListId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ProductPrice>>([.. Prices.Where(p => p.PriceListId == priceListId)]);

    public Task<Guid?> FindPriceAsync(Guid priceListId, Guid productId, string currencyKey, CancellationToken cancellationToken)
        => Task.FromResult(Prices.FirstOrDefault(p => p.PriceListId == priceListId && p.ProductId == productId && p.CurrencyKey == currencyKey)?.Id);

    public Task<IReadOnlyList<(ProductPrice Price, PriceList List)>> ListPricesOfProductAsync(Guid productId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<(ProductPrice, PriceList)>>([.. Prices.Where(p => p.ProductId == productId).Select(p => (p, Lists.Single(l => l.Id == p.PriceListId)))]);

    public void Add(Unit unit) => Units.Add(unit);

    public void Add(Product product) => Products.Add(product);

    public void Add(CustomerGroup group) => Groups.Add(group);

    public void Add(CustomerSettings settings) => Settings.Add(settings);

    public void Add(PriceList list) => Lists.Add(list);

    public void Add(ProductPrice price) => Prices.Add(price);

    public void Remove(PriceList list) => Lists.Remove(list);

    public void Remove(ProductPrice price) => Prices.Remove(price);
}
