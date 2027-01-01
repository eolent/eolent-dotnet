using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace Eolent.Kernel.Load;

// load/accepted.json: the differences a person has accepted, each with its exact amount or its row, and why. A rejected row is named with the code of its rejection, a conflict without one (spec/load.md section 12.2). A line that matches nothing accepts nothing and is listed.
internal sealed class LoadAccepted
{
    private sealed record Line(string? Check, string? Group, decimal? Difference, string? Entity, string? LegacyId, string? Code, string Reason)
    {
        public bool Used { get; set; }
    }

    private readonly List<Line> _lines = [];

    public static LoadAccepted Parse(string? json)
    {
        var accepted = new LoadAccepted();
        if (json is null)
        {
            return accepted;
        }

        const string wrong = "The accepted differences are an array of lines, each with a \"reason\" and either \"check\", \"group\" and \"difference\", or \"entity\" and \"legacyId\", with the \"code\" of a rejected row";
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
            foreach (var item in document.RootElement.EnumerateArray())
            {
                var values = item.EnumerateObject().ToDictionary(static p => p.Name, static p => p.Value.GetString()!, StringComparer.Ordinal);
                var ofCheck = values.ContainsKey("check") && values.ContainsKey("difference") && values.Keys.All(static k => k is "reason" or "check" or "group" or "difference");
                var ofRow = values.ContainsKey("entity") && values.ContainsKey("legacyId") && values.Keys.All(static k => k is "reason" or "entity" or "legacyId" or "code")
                    && values.GetValueOrDefault("code") is not "";
                if (string.IsNullOrWhiteSpace(values.GetValueOrDefault("reason")) || !(ofCheck || ofRow))
                {
                    throw new LoadRefusedException($"{wrong}; line {accepted._lines.Count + 1} is not.");
                }

                accepted._lines.Add(new Line(
                    values.GetValueOrDefault("check"), values.GetValueOrDefault("group"),
                    ofCheck ? decimal.Parse(values["difference"], NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture) : null,
                    values.GetValueOrDefault("entity"), values.GetValueOrDefault("legacyId"), values.GetValueOrDefault("code"), values["reason"]));
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException or OverflowException or ArgumentException)
        {
            throw new LoadRefusedException($"{wrong}, all as text.");
        }

        return accepted;
    }

    public LoadReportSum Judge(string check, string? group, decimal source, decimal target, string? expected, decimal merged = 0)
    {
        var difference = target - source;
        var line = difference == 0 ? null : _lines.FirstOrDefault(l => l.Check == check && l.Group == group && l.Difference == difference);
        return new LoadReportSum(check, group, Text(source), Text(target), Text(difference), Use(line), line?.Reason, expected, Text(merged));
    }

    public LoadReportRow Judge(string entity, string legacyId, string? field, string code)
    {
        var line = Row(entity, legacyId, code);
        return new LoadReportRow(entity, legacyId, field, code, Use(line), line?.Reason);
    }

    public LoadReportConflict Judge(string entity, string legacyId)
    {
        var line = Row(entity, legacyId, null);
        return new LoadReportConflict(entity, legacyId, Use(line), line?.Reason);
    }

    public IEnumerable<LoadReportListed> Unused() => _lines.Where(static l => !l.Used)
        .Select(static l => new LoadReportListed(l.Entity ?? l.Check!, l.LegacyId ?? l.Group ?? string.Empty, "unused-acceptance"));

    // A row without a usable key has no name, so nothing can accept it.
    private Line? Row(string entity, string legacyId, string? code) => legacyId.Length == 0 ? null : _lines.FirstOrDefault(l => l.Entity == entity && l.LegacyId == legacyId && l.Code == code);

    private static bool Use(Line? line)
    {
        if (line is not null)
        {
            line.Used = true;
        }

        return line is not null;
    }

    private static string Text(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
}
