using System;
using System.Collections.Generic;
using System.Linq;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Lines;
using Eolent.Kernel.Manifests;

namespace Eolent.Kernel.Tests;

public sealed class LinesTests
{
    private sealed class Line : IRecordLine
    {
        public Guid Id { get; init; } = Guid.CreateVersion7();

        public int Position { get; set; }
    }

    private sealed record Input(string? Id, string? Code = null);

    private static string Manifest(string entities) => $$"""{ "manifestVersion": "0.2", "name": "sales", "version": "0.1.0", "entities": [ {{entities}} ] }""";

    [Fact]
    public void A_manifest_names_the_parent_of_the_lines()
    {
        var manifest = ManifestLoader.Load(Manifest("""{ "name": "Order" }, { "name": "OrderLine", "linesOf": "Sales.Order" }"""), "sales");

        Assert.Equal("Sales.Order", manifest.Entities[1].LinesOf);
    }

    [Theory]
    [InlineData("""{ "name": "OrderLine", "linesOf": "Sales.Order" }""", "must name an entity of this module")]
    [InlineData("""{ "name": "Order" }, { "name": "OrderLine", "linesOf": "Order" }""", "linesOf")]
    [InlineData("""{ "name": "OrderLine", "linesOf": "Sales.OrderLine" }""", "cannot be its own lines")]
    [InlineData("""{ "name": "Order" }, { "name": "OrderLine", "linesOf": "Sales.Order" }, { "name": "Note", "linesOf": "Sales.OrderLine" }""", "lines have no lines")]
    [InlineData("""{ "name": "Order" }, { "name": "OrderLine", "linesOf": "Sales.Order" }, { "name": "OrderNote", "linesOf": "Sales.Order" }""", "has two lines entities")]
    [InlineData("""{ "name": "Order" }, { "name": "OrderLine", "linesOf": "Sales.Order", "tenancy": "none" }""", "tenancy of its parent")]
    [InlineData("""{ "name": "Order" }, { "name": "OrderLine", "linesOf": "Sales.Order", "softDelete": true }""", "it takes them from its parent")]
    public void A_manifest_that_breaks_a_rule_of_lines_is_refused(string entities, string problem)
    {
        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(Manifest(entities), "sales"));

        Assert.Contains(problem, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_sent_set_keeps_the_named_lines_adds_the_others_and_removes_the_rest()
    {
        var kept = new Line();
        var removed = new Line();
        var errors = new List<ValidationItem>();

        var set = RecordLines.Match([kept, removed], [new Input(null), new Input(kept.Id.ToString())], static i => i.Id, errors);

        Assert.Empty(errors);
        Assert.Equal([null, kept], set.Sent.Select(static s => s.Line));
        Assert.Equal([removed], set.Removed);
    }

    [Fact]
    public void An_id_of_no_line_and_an_id_sent_twice_are_named_at_their_lines()
    {
        var own = new Line();
        var errors = new List<ValidationItem>();

        RecordLines.Match([own], [new Input(Guid.NewGuid().ToString()), new Input(own.Id.ToString()), new Input(own.Id.ToString()), null], static i => i.Id, errors);

        Assert.Equal(["Eolent.Validation.UnknownValue /lines/0/id", "Eolent.Validation.Duplicate /lines/1/id", "Eolent.Validation.Duplicate /lines/2/id"], errors.Select(static e => $"{e.Code} {e.BodyPath}"));
    }

    [Fact]
    public void A_value_that_two_lines_of_the_set_would_have_is_named_at_each()
    {
        var errors = new List<ValidationItem>();

        RecordLines.Unique<Input>([new Input(null, "a"), null, new Input(null, "b"), new Input(null, "a"), new Input(null), new Input(null)], static i => i.Code, "code", errors);

        Assert.Equal(["/lines/0/code", "/lines/3/code"], errors.Select(static e => e.BodyPath));
    }

    [Fact]
    public void The_limit_is_one_to_the_highest_and_refuses_one_line_more()
    {
        new LineLimit(3).Check(3);
        Assert.Equal("/lines", Assert.Single(Assert.Throws<EolentValidationException>(() => new LineLimit(3).Check(4)).Items).BodyPath);
        Assert.Throws<ArgumentOutOfRangeException>(() => new LineLimit(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LineLimit(LineLimit.Highest + 1));
    }
}
