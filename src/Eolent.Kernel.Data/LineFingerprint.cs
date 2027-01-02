using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Monetary;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Eolent.Kernel.Data;

// What the load map holds of a line in place of a version, which a line has not (spec/load.md section 5.5): the SHA-256, in hexadecimal, of every value the database stores for it but the tenant id. The same stored
// row gives the same text, so a value that a database gives back in another form is written in one: a decimal without its trailing zeros, a moment to the microsecond, and the members of a JSON value by their names.
internal static class LineFingerprint
{
    public static string Of(IEntityType type, object line)
    {
        var text = new StringBuilder();
        Append(text, string.Empty, type.GetProperties(), type.GetComplexProperties(), line);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static void Append(StringBuilder text, string path, IEnumerable<IProperty> properties, IEnumerable<IComplexProperty> nested, object? instance)
    {
        foreach (var property in properties.Where(static p => !p.IsShadowProperty() && p.Name != "TenantId").OrderBy(static p => p.Name, StringComparer.Ordinal))
        {
            var value = instance is null ? null : property.GetGetter().GetClrValue(instance);
            text.Append(path).Append(property.Name).Append('=');
            if (value is not null)
            {
                // The length keeps one value from reading as two.
                var written = Written(value);
                text.Append(written.Length).Append(':').Append(written);
            }

            text.Append(';');
        }

        foreach (var complex in nested.OrderBy(static c => c.Name, StringComparer.Ordinal))
        {
            Append(text, path + complex.Name + "/", complex.ComplexType.GetProperties(), complex.ComplexType.GetComplexProperties(), instance is null ? null : complex.GetGetter().GetClrValue(instance));
        }
    }

    private static string Written(object value) => value switch
    {
        decimal number => number.ToString("0.############################", CultureInfo.InvariantCulture),
        Money money => Written(money.Amount) + " " + money.Currency.Code,
        DateTimeOffset moment => moment.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
        DateTime moment => moment.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        TimeOnly time => time.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
        byte[] bytes => Convert.ToHexStringLower(bytes),
        JsonField json => CanonicalOf(json),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    private static string CanonicalOf(JsonField json)
    {
        using var document = JsonDocument.Parse(json.Text);
        return Canonical(document.RootElement);
    }

    private static string Canonical(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(',', element.EnumerateObject().OrderBy(static p => p.Name, StringComparer.Ordinal).Select(static p => JsonSerializer.Serialize(p.Name) + ":" + Canonical(p.Value))) + "}",
        JsonValueKind.Array => "[" + string.Join(',', element.EnumerateArray().Select(Canonical)) + "]",
        JsonValueKind.Number => element.TryGetDecimal(out var number) ? Written(number) : element.GetRawText(),
        JsonValueKind.String => JsonSerializer.Serialize(element.GetString()),
        _ => element.GetRawText(),
    };
}
