using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

namespace Eolent.Kernel.Load;

// The report as a page that prints: the verdict first, then tables in the words of the people who own the data. It runs nothing and loads nothing.
internal static class LoadReportHtml
{
    private static readonly Dictionary<string, string> Words = new(StringComparer.Ordinal)
    {
        ["Eolent.Validation.Required"] = "a value that is needed is missing",
        ["Eolent.Validation.Invalid"] = "a value is not of the right kind",
        ["Eolent.Validation.TooLong"] = "a text is too long",
        ["Eolent.Validation.TooShort"] = "a text is too short",
        ["Eolent.Validation.OutOfRange"] = "a number is out of range",
        ["Eolent.Validation.Duplicate"] = "the same value or row exists already",
        ["Eolent.Validation.UnknownValue"] = "it refers to something that is not there",
        ["Eolent.Load.ReferenceErased"] = "it refers to a record that was erased here",
        ["defaulted"] = "a value was missing and a default was put in",
        ["no-owner"] = "nobody owns the record",
        ["unresolved"] = "it refers to something that is not there, so the field is empty",
        ["kept"] = "it was changed in the new application, which keeps its version",
        ["gone"] = "the old row is no longer there, or the entry now leaves it out; the record was kept",
        ["deleted"] = "the record was deleted in the new application and stays so",
        ["erased"] = "the record was erased and is not loaded again",
        ["not-updatable"] = "the old row changed, but this record cannot be changed by a load",
        ["merge-difference"] = "rows that were merged had different values; the survivor's were kept",
        ["merge-refused"] = "the rows were loaded apart earlier, so they were not merged",
        ["unmatched-user"] = "an old user has no user here",
        ["inexact-time"] = "a time did not exist or existed twice in the time zone",
        ["outside-series"] = "a number does not have the shape of its series",
        ["expired-history"] = "an old change is older than the audit log keeps entries, and was not carried",
        ["missing-file"] = "an old file is not in the folder",
        ["refused-file"] = "an old file was not taken: its type, size, name, content or path",
        ["value-differs"] = "a value of the record is not the one of the old row",
        ["unused-acceptance"] = "an accepted difference that no longer matches anything",
        ["trimmed"] = "spaces at the ends removed",
        ["blank"] = "a text of spaces became empty",
        ["rounded"] = "rounded",
    };

    public static string Write(LoadReport report)
    {
        var page = new StringBuilder();
        page.Append("<!DOCTYPE html>\n<html lang=\"en\"><head><meta charset=\"utf-8\">")
            .Append("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'\">")
            .Append("<title>Load report</title><style>body{font-family:sans-serif;margin:2em}table{border-collapse:collapse;margin:0 0 1.5em}th,td{border:1px solid #999;padding:.2em .5em;text-align:left;vertical-align:top}")
            .Append(".failed{color:#a00}.passed{color:#060}tr{page-break-inside:avoid}.sign{margin-top:4em}</style></head><body>\n");
        var passed = report.Verdict == "passed";
        var heading = !passed ? "NOT PASSED: the old and the new data do not agree yet" : report.NotCompared.Count == 0 ? "PASSED: the old and the new data agree" : "PASSED: what was compared agrees";
        page.Append(CultureInfo.InvariantCulture, $"<h1 class=\"{report.Verdict}\">{heading}</h1>\n");
        foreach (var entity in report.NotCompared)
        {
            page.Append("<p><strong>").Append(WebUtility.HtmlEncode(entity.Said)).Append("</strong></p>\n");
        }

        page.Append(CultureInfo.InvariantCulture, $"<p><strong>{report.HoldsIf}</strong></p>\n");
        page.Append("<p><strong>This report holds personal data.</strong> Keep it where only those who need it can read it.</p>\n");
        Table(page, "What was compared", ["", ""],
        [
            ["Old system", report.Source.Name], ["Read at", report.Source.ReadAt.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)], ["Tenant", report.TenantId.ToString("D")],
            ["Application version", report.ApplicationVersion], ["Mapping", report.MappingFingerprint],
            ["The reader of the old database can also change it", report.SourceUserCanWrite ? "yes: give the load a user that only reads" : "no"],
        ]);
        Table(page, "Rows", ["Records", "Old table", "Read", "New", "Updated", "Unchanged", "Kept", "Merged", "Not loaded", "Left out", "Deleted here", "Erased", "Old row not there", "Old row left out"],
            report.Counts.Select(static c => new[] { c.Entity, c.Table, N(c.Read), N(c.Created), N(c.Updated), N(c.Unchanged), N(c.Kept), N(c.Merged), N(c.Rejected), N(c.LeftOut), N(c.Deleted), N(c.Erased), N(c.GoneAbsent), N(c.GoneLeftOut) }));
        Table(page, "Totals, old against new", ["Check", "Group", "Old", "New", "Difference", "Of it from merged rows", "Judged"],
            report.Sums.Select(static s => new[] { s.Check, s.Group ?? string.Empty, s.Source, s.Target, s.Difference, s.Merged, s.Difference == "0" ? "agrees" : s.Accepted ? "accepted: " + s.Reason : "DOES NOT AGREE" }));
        Table(page, "Rows that were not loaded", ["Records", "Old row", "Field", "Why", "Judged"],
            report.Rejected.Select(static r => new[] { r.Entity, r.LegacyId, r.Field ?? string.Empty, Say(r.Code), r.Accepted ? "accepted: " + r.Reason : "NOT ACCEPTED" }));
        Table(page, "Changed both here and in the old system", ["Records", "Old row", "Judged"],
            report.Conflicts.Select(static c => new[] { c.Entity, c.LegacyId, c.Accepted ? "accepted: " + c.Reason : "NOT ACCEPTED" }));
        Table(page, "Loaded, to be looked at", ["Records", "Old row", "Field", "Why"], report.Marked.Select(static m => new[] { m.Entity, m.LegacyId, m.Field, Say(m.Code) }));
        Table(page, "Merged", ["Records", "Old row", "Now part of"], report.Merged.Select(static m => new[] { m.Entity, m.LegacyId, m.Into }));
        Table(page, "Also noted", ["Records", "Old row", "What"], report.Listed.Select(static l => new[] { l.Entity, l.LegacyId, l.Field is null ? Say(l.Code) : l.Field + ": " + Say(l.Code) }));
        Table(page, "Values that were changed on the way", ["Records", "Field", "How", "How many", "Difference"],
            report.ChangedValues.Select(static v => new[] { v.Entity, v.Field, Say(v.Rule), N(v.Count), v.Rule == "rounded" ? v.Difference.ToString(CultureInfo.InvariantCulture) : string.Empty }));
        Table(page, "Records that no load made (not counted above)", ["Records", "How many"], report.Unloaded.Select(static u => new[] { u.Entity, N(u.Count) }));
        Table(page, "Records side by side", ["Records", "Old row", "Old", "New"],
            report.Samples.Select(static s => new[] { s.Entity, s.LegacyId, Values(s.Old), Values(s.New) }));
        page.Append("<p class=\"sign\">Name: ______________________________ &nbsp; Date: ______________</p>\n</body></html>\n");
        return page.ToString();
    }

    private static string N(int number) => number.ToString(CultureInfo.InvariantCulture);

    private static string Say(string code) => Words.TryGetValue(code, out var words) ? words : "the application's rule " + code;

    private static string Values(IReadOnlyDictionary<string, string?> values) => string.Join("; ", values.Select(static v => v.Key + ": " + v.Value));

    private static void Table(StringBuilder page, string title, string[] headers, IEnumerable<string[]> rows)
    {
        page.Append("<h2>").Append(WebUtility.HtmlEncode(title)).Append("</h2>\n");
        var any = false;
        foreach (var row in rows)
        {
            if (!any)
            {
                page.Append("<table><tr>").AppendJoin(string.Empty, headers.Select(static h => "<th>" + WebUtility.HtmlEncode(h) + "</th>")).Append("</tr>\n");
                any = true;
            }

            page.Append("<tr>").AppendJoin(string.Empty, row.Select(static c => "<td>" + WebUtility.HtmlEncode(c) + "</td>")).Append("</tr>\n");
        }

        page.Append(any ? "</table>\n" : "<p>None.</p>\n");
    }
}
