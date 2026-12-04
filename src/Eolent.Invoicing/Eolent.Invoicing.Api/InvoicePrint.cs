using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;

namespace Eolent.Invoicing.Api;

/// <summary>
/// The printable invoice (PRD I11): one HTML page that the browser prints to PDF. It is built from the invoice and the snapshot of the parties taken at confirmation, never from the live Parties records, in the language of the
/// invoice, with the currency of the invoice, the bank account of the invoice and the document number as the variable symbol. Every text that comes from data is HTML-encoded.
/// </summary>
public static class InvoicePrint
{
    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);

    private static readonly Dictionary<string, Dictionary<string, string>> Labels = new(StringComparer.Ordinal)
    {
        ["en"] = new(StringComparer.Ordinal)
        {
            ["title"] = "Invoice",
            ["seller"] = "Seller",
            ["customer"] = "Customer",
            ["regno"] = "Registration no.",
            ["taxno"] = "Tax no.",
            ["issued"] = "Issued",
            ["taxpoint"] = "Tax point",
            ["due"] = "Due",
            ["number"] = "Number",
            ["vs"] = "Variable symbol",
            ["bank"] = "Bank account",
            ["narration"] = "Description",
            ["qty"] = "Quantity",
            ["price"] = "Unit price",
            ["rate"] = "VAT %",
            ["total"] = "Total",
            ["base"] = "Base",
            ["vat"] = "VAT",
            ["grand"] = "Total to pay",
            ["reverse"] = "Reverse charge: the customer accounts for the VAT.",
            ["note"] = "Note",
            ["accounting"] = "In the accounting currency",
        },
        ["cs"] = new(StringComparer.Ordinal)
        {
            ["title"] = "Faktura",
            ["seller"] = "Dodavatel",
            ["customer"] = "Odběratel",
            ["regno"] = "IČO",
            ["taxno"] = "DIČ",
            ["issued"] = "Datum vystavení",
            ["taxpoint"] = "Datum zdanitelného plnění",
            ["due"] = "Splatnost",
            ["number"] = "Číslo",
            ["vs"] = "Variabilní symbol",
            ["bank"] = "Bankovní účet",
            ["narration"] = "Popis",
            ["qty"] = "Množství",
            ["price"] = "Cena za jednotku",
            ["rate"] = "DPH %",
            ["total"] = "Celkem",
            ["base"] = "Základ",
            ["vat"] = "DPH",
            ["grand"] = "Celkem k úhradě",
            ["reverse"] = "Daň odvede zákazník (přenesená daňová povinnost).",
            ["note"] = "Poznámka",
            ["accounting"] = "V účetní měně",
        },
    };

    /// <summary>The page for a confirmed invoice. The language is the print language of the invoice (the part before a dash, in lower case) when it is supported, English otherwise.</summary>
    public static string Render(Invoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        var snapshot = JsonSerializer.Deserialize<InvoiceSnapshot>(invoice.Snapshot ?? throw new InvalidOperationException("Only a confirmed invoice is printed."), SnapshotJson)!;
        var code = (invoice.PrintLanguage ?? "en").Split('-')[0].ToLowerInvariant();
        var t = Labels.GetValueOrDefault(code) ?? Labels["en"];
        var culture = CultureInfo.InvariantCulture;
        string E(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);
        string M(decimal amount) => amount.ToString("N2", culture).Replace(',', ' ');
        string D(DateOnly date) => date.ToString("yyyy-MM-dd", culture);

        var page = new StringBuilder();
        page.Append("<!doctype html><html lang=\"").Append(E(code)).Append("\"><head><meta charset=\"utf-8\"><title>").Append(E(t["title"])).Append(' ').Append(E(invoice.DocumentNumber)).Append("</title>")
            .Append("<style>body{font-family:sans-serif;margin:2rem;color:#111}table{border-collapse:collapse;width:100%;margin:1rem 0}th,td{border-bottom:1px solid #ccc;padding:.3rem;text-align:left}td.n,th.n{text-align:right}.parties{display:flex;gap:2rem}.parties div{flex:1}@media print{body{margin:0}}</style></head><body>");
        page.Append("<h1>").Append(E(t["title"])).Append(' ').Append(E(invoice.DocumentNumber)).Append("</h1>");
        page.Append("<div class=\"parties\">").Append(Party(t["seller"], snapshot.Seller, t, E)).Append(Party(t["customer"], snapshot.Customer, t, E)).Append("</div>");
        page.Append("<p>").Append(E(t["issued"])).Append(": ").Append(D(invoice.IssueDate)).Append(" &middot; ").Append(E(t["taxpoint"])).Append(": ").Append(D(invoice.TaxPointDate)).Append(" &middot; ").Append(E(t["due"])).Append(": ").Append(D(invoice.DueDate)).Append("</p>");
        page.Append("<p>").Append(E(t["vs"])).Append(": <strong>").Append(E(invoice.DocumentNumber)).Append("</strong>");
        if (snapshot.Bank is { } bank)
        {
            page.Append(" &middot; ").Append(E(t["bank"])).Append(": ").Append(E(string.Join(' ', new[] { bank.Name, bank.Iban, bank.AccountNumber, bank.Swift }.Where(static p => !string.IsNullOrWhiteSpace(p)))));
        }

        page.Append("</p><table><thead><tr><th>").Append(E(t["narration"])).Append("</th><th class=\"n\">").Append(E(t["qty"])).Append("</th><th class=\"n\">").Append(E(t["price"])).Append("</th><th class=\"n\">").Append(E(t["rate"])).Append("</th><th class=\"n\">").Append(E(t["total"])).Append("</th></tr></thead><tbody>");
        foreach (var line in invoice.Lines.OrderBy(static l => l.Position))
        {
            page.Append("<tr><td>").Append(E(line.Narration)).Append("</td><td class=\"n\">").Append(line.Quantity.ToString("0.####", culture)).Append("</td><td class=\"n\">").Append(line.UnitPrice is { } price ? M(price) : string.Empty)
                .Append("</td><td class=\"n\">").Append(line.TaxRatePercent.ToString("0.##", culture)).Append("</td><td class=\"n\">").Append(M(line.LineTotal)).Append("</td></tr>");
        }

        page.Append("</tbody></table><table><thead><tr><th>").Append(E(t["rate"])).Append("</th><th class=\"n\">").Append(E(t["base"])).Append("</th><th class=\"n\">").Append(E(t["vat"])).Append("</th><th class=\"n\">").Append(E(t["total"])).Append("</th></tr></thead><tbody>");
        foreach (var row in invoice.VatRows.OrderBy(static r => r.RatePercent))
        {
            page.Append("<tr><td>").Append(row.RatePercent.ToString("0.##", culture)).Append("</td><td class=\"n\">").Append(M(row.Base)).Append("</td><td class=\"n\">").Append(M(row.Vat)).Append("</td><td class=\"n\">").Append(M(row.Total)).Append("</td></tr>");
        }

        page.Append("</tbody></table><h2>").Append(E(t["grand"])).Append(": ").Append(M(invoice.GrandTotal ?? 0m)).Append(' ').Append(E(invoice.Currency)).Append("</h2>");
        if (invoice.ConversionRate != 1m)
        {
            page.Append("<p>").Append(E(t["accounting"])).Append(": ").Append(M(invoice.GrandTotalAccounting ?? 0m)).Append(" (&times; ").Append(invoice.ConversionRate.ToString("0.######", culture)).Append(")</p>");
        }

        if (invoice.IsReverseCharge)
        {
            page.Append("<p><strong>").Append(E(t["reverse"])).Append("</strong></p>");
        }

        if (!string.IsNullOrWhiteSpace(invoice.Note))
        {
            page.Append("<p>").Append(E(t["note"])).Append(": ").Append(E(invoice.Note)).Append("</p>");
        }

        return page.Append("</body></html>").ToString();
    }

    private static string Party(string title, PartySnapshot party, Dictionary<string, string> t, Func<string?, string> e)
    {
        var text = new StringBuilder("<div><h3>").Append(e(title)).Append("</h3><p><strong>").Append(e(party.Name)).Append("</strong>");
        if (party.Address is { } address)
        {
            text.Append("<br>").Append(e(address.Line1)).Append(", ").Append(e(address.City)).Append(' ').Append(e(address.PostalCode)).Append(' ').Append(e(address.Country));
        }

        if (!string.IsNullOrEmpty(party.RegistrationNumber))
        {
            text.Append("<br>").Append(e(t["regno"])).Append(": ").Append(e(party.RegistrationNumber));
        }

        if (!string.IsNullOrEmpty(party.TaxNumber))
        {
            text.Append("<br>").Append(e(t["taxno"])).Append(": ").Append(e(party.TaxNumber));
        }

        return text.Append("</p></div>").ToString();
    }
}
