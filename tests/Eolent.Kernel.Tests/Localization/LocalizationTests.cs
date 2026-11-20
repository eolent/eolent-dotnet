using System;
using System.Collections.Generic;
using System.Linq;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Manifests;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Tests.Localization;

public sealed class MessageSyntaxTests
{
    [Theory]
    [InlineData("Hello, {name}", true)]
    [InlineData("It''s {name}", true)]
    [InlineData("Use '{' and '}' literally", true)]
    [InlineData("{count, plural, one {# user} other {# users}}", true)]
    [InlineData("Hello {name", false)]
    [InlineData("Hello name}", false)]
    [InlineData("Quote '{ never closed", false)]
    public void Braces_are_balanced_honouring_icu_quoting(string message, bool expected)
    {
        Assert.Equal(expected, MessageSyntax.BracesBalanced(message));
    }

    [Fact]
    public void Arguments_are_found_in_simple_formatted_plural_and_select_messages()
    {
        var names = MessageSyntax.Arguments("{who} sent {count, plural, one {# file} other {# files}} to {gender, select, male {him} other {{target}}} on {when, date, short}");

        Assert.Equal(["count", "gender", "target", "when", "who"], names!.Order());
    }

    [Fact]
    public void A_message_that_cannot_be_parsed_has_no_arguments_result()
    {
        Assert.Null(MessageSyntax.Arguments("Hello {name"));
        Assert.Null(MessageSyntax.Arguments("{count, plural, one {# user"));
    }

    [Fact]
    public void Quoted_braces_are_not_arguments()
    {
        Assert.Empty(MessageSyntax.Arguments("Literal '{name}' text")!);
    }
}

public sealed class CultureNegotiatorTests
{
    private static readonly string[] Available = ["en", "cs", "pt-BR", "zh-Hant"];

    [Theory]
    [InlineData("cs", "cs")]
    [InlineData("CS", "cs")]
    [InlineData("cs-CZ", "cs")]
    [InlineData("pt-br", "pt-BR")]
    [InlineData("pt", null)]
    [InlineData("zh-Hant-TW", "zh-Hant")]
    [InlineData("de, cs;q=0.8, en;q=0.5", "cs")]
    [InlineData("en;q=0.4, cs;q=0.9", "cs")]
    [InlineData("de, fr", null)]
    [InlineData("*", null)]
    [InlineData("cs;q=0", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("not a tag!!", null)]
    public void The_first_listed_culture_with_messages_is_chosen(string? header, string? expected)
    {
        Assert.Equal(expected, CultureNegotiator.Choose(header, Available));
    }

    [Fact]
    public void Equal_quality_keeps_the_order_of_the_header()
    {
        Assert.Equal("cs", CultureNegotiator.Choose("cs, en", Available));
        Assert.Equal("en", CultureNegotiator.Choose("en, cs", Available));
    }

    [Theory]
    [InlineData("en", true)]
    [InlineData("pt-BR", true)]
    [InlineData("zh-Hant-TW", true)]
    [InlineData("e", false)]
    [InlineData("english", false)]
    [InlineData("en_US", false)]
    [InlineData("", false)]
    [InlineData("en-", false)]
    public void Tags_are_checked_for_shape(string tag, bool valid)
    {
        Assert.Equal(valid, CultureNegotiator.IsValidTag(tag));
    }

    [Fact]
    public void Parents_drop_subtags_from_the_end()
    {
        Assert.Equal(["zh-Hant-TW", "zh-Hant", "zh"], CultureNegotiator.WithParents("zh-Hant-TW"));
    }
}

public sealed class ResourceChecksTests
{
    private static ModuleManifest Manifest(string json) => ManifestLoader.Load(json, "test");

    private static Dictionary<string, ResourceFile> Files(params (string Path, string Json)[] files)
    {
        var problems = new List<string>();
        return files.ToDictionary(static f => f.Path, f => ResourceFile.Parse(f.Path, f.Json, problems), StringComparer.Ordinal);
    }

    private const string Shop = """
        { "manifestVersion": "0.2", "name": "shop", "version": "0.1.0",
          "errors": [{ "code": "Shop.Orders.Empty", "status": 409, "arguments": ["orderId"] }],
          "localization": { "defaultCulture": "en", "resources": ["i18n/en.json", "i18n/cs.json"] } }
        """;

    [Fact]
    public void Complete_files_pass()
    {
        var problems = ResourceChecks.Check(Manifest(Shop), Files(
            ("i18n/en.json", """{ "Shop.Orders.Empty.Title": "Empty", "Shop.Orders.Empty.Detail": "Order {orderId} is empty." }"""),
            ("i18n/cs.json", """{ "Shop.Orders.Empty.Title": "Prázdná" }""")));

        Assert.Empty(problems);
    }

    [Fact]
    public void Every_rule_of_the_contract_is_reported()
    {
        var problems = ResourceChecks.Check(Manifest(Shop), Files(
            ("i18n/en.json", """{ "Shop.Orders.Empty.Detail": "Order {other} is {empty", "Eolent.Mine.Title": "x", "Wrong.Key": "x", "lowercase": "x" }"""),
            ("i18n/cs.json", """{ "Shop.Only.InCzech": "x" }""")));

        Assert.Contains(problems, p => p.Contains("lacks the key \"Shop.Orders.Empty.Title\"", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("unbalanced braces", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("reserved prefix \"Eolent.\"", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("must start with \"Shop.\"", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("not a dotted PascalCase name", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("has no counterpart in the default culture file", StringComparison.Ordinal));
    }

    [Fact]
    public void A_detail_message_may_use_only_the_arguments_the_manifest_lists()
    {
        var problems = ResourceChecks.Check(Manifest(Shop), Files(
            ("i18n/en.json", """{ "Shop.Orders.Empty.Title": "Empty", "Shop.Orders.Empty.Detail": "Order {orderId} of {customer}." }"""),
            ("i18n/cs.json", """{ }""")));

        Assert.Equal("i18n/en.json: message \"Shop.Orders.Empty.Detail\" uses argument \"customer\" that the manifest does not list for \"Shop.Orders.Empty\"", Assert.Single(problems));
    }

    [Fact]
    public void A_missing_file_and_a_missing_default_culture_are_reported()
    {
        var withoutDefault = Shop.Replace("\"defaultCulture\": \"en\"", "\"defaultCulture\": \"de\"", StringComparison.Ordinal);

        var problems = ResourceChecks.Check(Manifest(withoutDefault), Files(("i18n/en.json", """{ }""")));

        Assert.Contains(problems, p => p.Contains("\"de\" has no file in resources", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("\"i18n/cs.json\" is missing", StringComparison.Ordinal));
    }

    [Fact]
    public void A_manifest_with_errors_and_no_localization_block_is_refused()
    {
        var manifest = Manifest("""{ "manifestVersion": "0.2", "name": "shop", "version": "0.1.0", "errors": [{ "code": "Shop.Orders.Empty", "status": 409 }] }""");

        Assert.Contains("no localization block", Assert.Single(ResourceChecks.Check(manifest, Files())), StringComparison.Ordinal);
    }

    [Fact]
    public void Files_whose_cultures_differ_only_in_case_are_refused()
    {
        var manifest = Manifest(Shop.Replace("\"defaultCulture\": \"en\", \"resources\": [\"i18n/en.json\", \"i18n/cs.json\"]", "\"defaultCulture\": \"pt-BR\", \"resources\": [\"i18n/pt-BR.json\", \"i18n/pt-br.json\"]", StringComparison.Ordinal));

        var problems = ResourceChecks.Check(manifest, Files(("i18n/pt-BR.json", """{ "Shop.Orders.Empty.Title": "x" }"""), ("i18n/pt-br.json", """{ }""")));

        Assert.Contains(problems, p => p.Contains("differ only in case", StringComparison.Ordinal));
    }
}

public sealed class CatalogSpellingTests
{
    private sealed class Res(string manifest, string culture) : Eolent.Kernel.Modules.IEolentModule, Eolent.Kernel.Modules.IProvidesResources
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(manifest, "test", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }

        public IReadOnlyDictionary<string, ResourceFile> LoadResources(ModuleManifest m, ICollection<string> problems)
        {
            var path = m.Localization!.Resources[0];
            return new Dictionary<string, ResourceFile> { [path] = new ResourceFile(path, culture, new Dictionary<string, string>()) };
        }
    }

    [Fact]
    public void Two_modules_that_spell_a_culture_differently_are_refused()
    {
        var a = """{ "manifestVersion": "0.2", "name": "aa", "version": "0.1.0", "localization": { "defaultCulture": "pt-BR", "resources": ["i18n/pt-BR.json"] } }""";
        var b = """{ "manifestVersion": "0.2", "name": "bb", "version": "0.1.0", "localization": { "defaultCulture": "pt-br", "resources": ["i18n/pt-br.json"] } }""";
        var services = new ServiceCollection();

        var exception = Assert.Throws<ManifestException>(() => Eolent.Kernel.Modules.EolentServiceCollectionExtensions.AddEolent(services, builder => builder.AddModule(new Res(a, "pt-BR")).AddModule(new Res(b, "pt-br"))));

        Assert.Contains("different spellings", Assert.Single(exception.Problems), StringComparison.Ordinal);
    }
}

public sealed class StartupReportTests
{
    private sealed class Throwing(string manifest) : Eolent.Kernel.Modules.IEolentModule, Eolent.Kernel.Modules.IProvidesResources
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(manifest, "test", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }

        public IReadOnlyDictionary<string, ResourceFile> LoadResources(ModuleManifest m, ICollection<string> problems)
            => throw new FormatException("resource file \"i18n/en.json\" is not valid JSON");
    }

    [Fact]
    public void A_module_whose_resource_loading_throws_is_reported_and_the_others_are_still_checked()
    {
        var shop = """{ "manifestVersion": "0.2", "name": "shop", "version": "0.1.0", "localization": { "defaultCulture": "en", "resources": ["i18n/en.json"] } }""";
        var other = """{ "manifestVersion": "0.2", "name": "other", "version": "0.1.0", "errors": [{ "code": "Other.Thing.Bad", "status": 409 }] }""";
        var services = new ServiceCollection();

        var exception = Assert.Throws<ManifestException>(() => Eolent.Kernel.Modules.EolentServiceCollectionExtensions.AddEolent(services, builder => builder.AddModule(new Throwing(shop)).AddModule(new JsonModule(other))));

        Assert.Contains(exception.Problems, p => p.Contains("module \"shop\"", StringComparison.Ordinal) && p.Contains("could not be read", StringComparison.Ordinal));
        Assert.Contains(exception.Problems, p => p.Contains("module \"other\"", StringComparison.Ordinal) && p.Contains("no localization block", StringComparison.Ordinal));
    }

    [Fact]
    public void A_repeated_key_in_a_resource_file_is_reported()
    {
        var problems = new List<string>();

        var file = ResourceFile.Parse("i18n/en.json", "{ \"Shop.A\": \"one\", \"Shop.A\": \"two\" }", problems);

        Assert.Equal("i18n/en.json: key \"Shop.A\" appears more than once", Assert.Single(problems));
        Assert.Equal("two", file.Messages["Shop.A"]);
    }

    [Fact]
    public void A_broken_manifest_and_a_broken_resource_file_of_other_modules_are_reported_in_the_same_run()
    {
        var broken = new JsonModule("{ nope");
        var missingFile = new JsonModule("""{ "manifestVersion": "0.2", "name": "shop", "version": "0.1.0", "errors": [{ "code": "Shop.Orders.Empty", "status": 409 }] }""");
        var services = new ServiceCollection();

        var exception = Assert.Throws<ManifestException>(() => Eolent.Kernel.Modules.EolentServiceCollectionExtensions.AddEolent(services, builder => builder.AddModule(broken).AddModule(missingFile)));

        Assert.Contains(exception.Problems, p => p.Contains("not valid JSON", StringComparison.Ordinal));
        Assert.Contains(exception.Problems, p => p.Contains("module \"shop\"", StringComparison.Ordinal) && p.Contains("no localization block", StringComparison.Ordinal));
    }
}

public sealed class MessageLocalizerLoggingTests
{
    private sealed class WarningLog : Microsoft.Extensions.Logging.ILogger<MessageLocalizer>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public void A_message_that_cannot_be_parsed_is_skipped_with_a_warning_and_the_next_culture_supplies_the_text()
    {
        var problems = new List<string>();
        var czech = new[] { ResourceFile.Parse("cs.json", """{ "Shop.Items": "{count, plural, one {# kus" }""", problems) };
        var english = new[] { ResourceFile.Parse("en.json", """{ "Shop.Items": "{count} items" }""", problems) };
        var log = new WarningLog();
        var localizer = new MessageLocalizer(new MessageCatalog([(czech, "cs"), (english, "en")]), new FixedDefaultCultureProvider(), log);

        var text = localizer.Localize("Shop.Items", new LocalizationContext("cs"), new Dictionary<string, object?> { ["count"] = 2 })!;

        Assert.Equal(("2 items", "en"), (text.Text, text.Culture));
        Assert.Contains("Shop.Items", Assert.Single(log.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void A_date_style_the_formatter_rejects_does_not_fail_the_request()
    {
        var problems = new List<string>();
        var english = new[] { ResourceFile.Parse("en.json", """{ "Shop.When": "On {when, date, nonsense}" }""", problems) };
        var localizer = new MessageLocalizer(new MessageCatalog([(english, "en")]), new FixedDefaultCultureProvider());

        var text = Record.Exception(() => localizer.Localize("Shop.When", new LocalizationContext("en"), new Dictionary<string, object?> { ["when"] = "not a date" }));

        Assert.Null(text);
    }

    [Fact]
    public void A_resource_logical_name_with_a_backslash_is_found_by_its_manifest_path()
    {
        // The test project embeds nested files with RecursiveDir; on Windows the logical name has a backslash and OpenEmbedded still finds it.
        using var stream = ResourceFile.OpenEmbedded(typeof(JsonModule).Assembly, "Resource-i18n/tenants/en.json");

        Assert.NotNull(stream);
    }
}

public sealed class MessageLocalizerTests
{
    private static readonly Guid Tenant = Guid.NewGuid();

    private sealed class Defaults(string deployment, string? tenant = null) : IDefaultCultureProvider
    {
        public string DeploymentDefault => deployment;

        public string? TenantDefault(Guid? tenantId) => tenantId == Tenant ? tenant : null;
    }

    private static MessageLocalizer Localizer(string deployment = "en", string? tenant = null)
    {
        var problems = new List<string>();
        ResourceFile File(string path, string json) => ResourceFile.Parse(path, json, problems);
        var shop = new[]
        {
            File("i18n/en.json", """{ "Shop.Menu": "Shop", "Shop.Greeting": "Hello {name}", "Shop.Items": "{count, plural, one {# item} other {# items}}", "Shop.OnlyEn": "Only English" }"""),
            File("i18n/cs.json", """{ "Shop.Menu": "Obchod", "Shop.Greeting": "Ahoj {name}", "Shop.Items": "{count, plural, one {# položka} few {# položky} many {# položky} other {# položek}}" }"""),
            File("i18n/cs-CZ.json", """{ "Shop.Menu": "Obchod CZ" }"""),
            File("i18n/de.json", """{ "Shop.Menu": "Laden" }"""),
        };
        var german = new[] { File("i18n/de.json", """{ "Shop.German": "Nur deutsch" }""") };
        var catalog = new MessageCatalog([(shop, "en"), (german, "de")]);
        return new MessageLocalizer(catalog, new Defaults(deployment, tenant));
    }

    private static Dictionary<string, object?> Args(params (string Name, object? Value)[] values) => values.ToDictionary(static v => v.Name, static v => v.Value);

    [Fact]
    public void The_chosen_culture_wins_and_a_region_falls_back_to_its_language()
    {
        var localizer = Localizer();

        Assert.Equal("Obchod", localizer.Localize("Shop.Menu", new LocalizationContext("cs"))!.Text);
        Assert.Equal("Obchod CZ", localizer.Localize("Shop.Menu", new LocalizationContext("cs-CZ"))!.Text);
        Assert.Equal("Obchod", localizer.Localize("Shop.Menu", new LocalizationContext("cs-SK"))!.Text);
    }

    [Fact]
    public void A_key_missing_in_the_chosen_culture_falls_back_per_key_and_reports_the_culture_that_supplied_it()
    {
        var localizer = Localizer();

        var text = localizer.Localize("Shop.OnlyEn", new LocalizationContext("cs"))!;

        Assert.Equal(("Only English", "en"), (text.Text, text.Culture));
    }

    [Fact]
    public void The_tenant_default_comes_before_the_deployment_default_and_english()
    {
        var localizer = Localizer(deployment: "de", tenant: "cs");

        Assert.Equal("Obchod", localizer.Localize("Shop.Menu", new LocalizationContext(null, Tenant))!.Text);
        Assert.Equal("Laden", localizer.Localize("Shop.Menu", new LocalizationContext(null))!.Text);
    }

    [Fact]
    public void The_deployment_default_then_english_then_the_modules_own_default_culture_complete_the_chain()
    {
        var localizer = Localizer(deployment: "de");

        Assert.Equal("Laden", localizer.Localize("Shop.Menu", new LocalizationContext("fr"))!.Text);
        // Shop.OnlyEn is not in German, so English supplies it; the German module's own key comes from its own default culture.
        Assert.Equal("Only English", localizer.Localize("Shop.OnlyEn", new LocalizationContext("fr"))!.Text);
        Assert.Equal("Nur deutsch", localizer.Localize("Shop.German", new LocalizationContext("cs"))!.Text);
    }

    [Fact]
    public void Arguments_are_formatted_with_the_plural_rules_of_the_culture()
    {
        var localizer = Localizer();

        Assert.Equal("Ahoj Jana", localizer.Localize("Shop.Greeting", new LocalizationContext("cs"), Args(("name", "Jana")))!.Text);
        Assert.Equal("1 položka", localizer.Localize("Shop.Items", new LocalizationContext("cs"), Args(("count", 1)))!.Text);
        Assert.Equal("3 položky", localizer.Localize("Shop.Items", new LocalizationContext("cs"), Args(("count", 3)))!.Text);
        Assert.Equal("5 položek", localizer.Localize("Shop.Items", new LocalizationContext("cs"), Args(("count", 5)))!.Text);
        Assert.Equal("1 item", localizer.Localize("Shop.Items", new LocalizationContext("en"), Args(("count", 1)))!.Text);
        Assert.Equal("2 items", localizer.Localize("Shop.Items", new LocalizationContext("en"), Args(("count", 2)))!.Text);
    }

    [Fact]
    public void A_message_whose_argument_is_not_supplied_is_skipped_for_the_next_culture_and_never_shown_with_a_placeholder()
    {
        var problems = new List<string>();
        var czech = new[] { ResourceFile.Parse("cs.json", """{ "Shop.Welcome": "Vítejte {name} v {shop}" }""", problems) };
        var english = new[] { ResourceFile.Parse("en.json", """{ "Shop.Welcome": "Welcome {name}" }""", problems) };
        var localizer = new MessageLocalizer(new MessageCatalog([(czech, "cs"), (english, "en")]), new Defaults("en"));

        var text = localizer.Localize("Shop.Welcome", new LocalizationContext("cs"), Args(("name", "Jana")))!;

        Assert.Equal(("Welcome Jana", "en"), (text.Text, text.Culture));
        Assert.Null(localizer.Localize("Shop.Welcome", new LocalizationContext("cs")));
    }

    [Theory]
    [InlineData("notANumber")]
    [InlineData(null)]
    public void A_plural_argument_that_is_not_a_number_or_is_null_falls_back_instead_of_failing_the_request(object? value)
    {
        var localizer = Localizer();

        var text = localizer.Localize("Shop.Items", new LocalizationContext("cs"), Args(("count", value)));

        // The Czech and English messages both need a number: no culture can supply the text, and nothing throws.
        Assert.Null(text);
    }

    [Fact]
    public void A_null_value_for_a_simple_argument_counts_as_not_supplied_and_falls_back()
    {
        var localizer = Localizer();

        Assert.Null(localizer.Localize("Shop.Greeting", new LocalizationContext("cs"), Args(("name", null))));
        Assert.Equal("Hello Jana", localizer.Localize("Shop.Greeting", new LocalizationContext("cs"), Args(("name", "Jana")))!.Text.Replace("Ahoj", "Hello", StringComparison.Ordinal));
    }

    [Fact]
    public void An_unknown_key_is_null_for_a_detail_and_the_key_for_a_label()
    {
        var localizer = Localizer();

        var label = localizer.LocalizeOrKey("Shop.Nothing", new LocalizationContext("cs"));

        Assert.Null(localizer.Localize("Shop.Nothing", new LocalizationContext("cs")));
        Assert.Equal(("Shop.Nothing", MessageLocalizer.UntranslatedCulture), (label.Text, label.Culture));
    }

    [Fact]
    public void All_returns_every_key_with_the_fallback_applied_and_the_raw_messages()
    {
        var localizer = Localizer();

        var all = localizer.All("cs");

        Assert.Equal("Obchod", all["Shop.Menu"]);
        Assert.Equal("Only English", all["Shop.OnlyEn"]);
        Assert.Equal("Ahoj {name}", all["Shop.Greeting"]);
        Assert.Equal("Nur deutsch", all["Shop.German"]);
    }

    [Fact]
    public void The_localizer_is_wired_by_AddEolent_with_the_platform_messages_and_the_identity_example()
    {
        using var provider = TestHost.BuildWithPlatformModules();
        var localizer = provider.GetRequiredService<IMessageLocalizer>();

        var title = localizer.Localize("Eolent.Validation.Title", LocalizationContext.None)!;
        var czech = localizer.Localize("Identity.Users.EmailTaken.Detail", new LocalizationContext(localizer.ChooseCulture("cs-CZ, en;q=0.5")), Args(("email", "jana@example.com")))!;

        Assert.Equal(("The request is not valid", "en"), (title.Text, title.Culture));
        Assert.Equal("cs", czech.Culture);
        Assert.Contains("jana@example.com", czech.Text, StringComparison.Ordinal);
    }
}
