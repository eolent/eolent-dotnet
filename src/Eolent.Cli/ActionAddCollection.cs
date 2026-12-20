using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Eolent.Cli;

public sealed partial class CliApp
{
    // The action on the whole collection (hub plan collection-actions-and-failure-kinds, decision 2): POST /api/v1/<plural>/actions/<verb>.
    // No row is loaded, so the use case takes the request only and answers the record that the action declares (never the entity).
    private static string CollectionActionCode(ActionRequest action)
    {
        var hasRequest = action.Request.Count > 0;
        var parameters = string.Join(", ", action.Request.Select(static f => $"{f.CreateType} {f.Name}"));
        var docs = string.Concat(action.Request.Select(static f => $"/// <param name=\"{f.Name}\">The {f.Wire}.</param>\n"));
        var rules = new StringBuilder();
        foreach (var f in action.Request)
        {
            if (f.Type == FieldType.String)
            {
                rules.Append(CultureInfo.InvariantCulture, $"        RuleFor(static r => r.{f.Name}){(f.Required ? ".NotEmpty()" : string.Empty)}.MaximumLength({f.Length.ToString(CultureInfo.InvariantCulture)});\n");
            }
            else if (f.Required)
            {
                rules.Append(CultureInfo.InvariantCulture, $"        RuleFor(static r => r.{f.Name}).NotNull();\n");
            }
        }

        var requestTypes = hasRequest
            ? $$"""

                /// <summary>What a client sends to {{action.Route}} the {{action.Plural}}.</summary>
                {{docs}}public sealed record {{action.RequestName}}({{parameters}});

                /// <summary>The rules of the request.</summary>
                public sealed class {{action.RequestName}}Validator : AbstractValidator<{{action.RequestName}}>
                {
                    /// <summary>Creates the validator.</summary>
                    public {{action.RequestName}}Validator()
                    {
                {{(rules.Length == 0 ? "        // No rule yet: add the rules of the request here.\n" : rules.ToString())}}    }
                }

                """
            : string.Empty;
        var validate = hasRequest ? $"        ArgumentNullException.ThrowIfNull(request);\n        new {action.RequestName}Validator().Validate(request).ThrowIfInvalid();\n" : string.Empty;
        return $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            {{(hasRequest ? "using Eolent.Kernel.Validation;\nusing FluentValidation;\n" : string.Empty)}}using Eolent.Kernel.Persistence;

            namespace {{action.Ns}}.Application;
            {{requestTypes}}
            /// <summary>What the action {{action.Route}} answers. Add the properties it answers with (its counts).</summary>
            /// <param name="Processed">How many rows the action went through.</param>
            public sealed record {{action.Record}}(int Processed);

            /// <summary>
            /// The action {{action.Route}} on the whole collection of {{action.Plural}} (<c>POST /api/v1/{{action.Plural.ToLowerInvariant()}}/actions/{{action.Route}}</c>, permission <c>{{action.Permission}}</c>). Write what it does in
            /// <see cref="RunAsync"/>: go through the {{action.Plural}} (and call another module or an outside service through its interface), change them, then commit once through the unit of work, so validation, events and the
            /// audit apply. A refusal is an <c>EolentException</c> with a code of the module's manifest (<c>errors</c>). The generator writes a synchronous action that answers <c>200</c>.
            /// </summary>
            public sealed class {{action.ClassName}}
            {
                private readonly IUnitOfWork _unit;

                /// <summary>Creates the action; ask here for what it needs.</summary>
                public {{action.ClassName}}(IUnitOfWork unit)
                {
                    ArgumentNullException.ThrowIfNull(unit);
                    _unit = unit;
                }

                /// <summary>Runs the action in the current tenant.</summary>
                public async Task<{{action.Record}}> RunAsync({{(hasRequest ? action.RequestName + " request, " : string.Empty)}}CancellationToken cancellationToken)
                {
            {{validate}}
                    // The work of the action goes here. It changes nothing yet, so the commit saves nothing.
                    await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return new {{action.Record}}(0);
                }
            }

            """.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n\n\n", "\n\n", StringComparison.Ordinal);
    }

    private static string CollectionActionEndpointsCode(ActionRequest action)
    {
        var hasRequest = action.Request.Count > 0;
        var path = $"/api/v1/{action.Plural.ToLowerInvariant()}/actions/{action.Route}";
        var operationId = action.Module.ToLowerInvariant() + action.Plural + action.Verb;
        var read = hasRequest
            ? $"\n        // An empty body, null or a body that is not JSON is a Malformed validation error (JsonBody); one that is JSON but not valid is the validator's.\n        var request = await context.Request.ReadJsonBodyAsync<{action.RequestName}>(context.RequestAborted).ConfigureAwait(false);\n"
            : string.Empty;
        return $$"""
            using System;
            using System.Threading.Tasks;
            using Eolent.Kernel.AspNetCore;
            using Eolent.Kernel.Manifests;
            using {{action.Ns}}.Application;
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Http;
            using Microsoft.AspNetCore.Routing;

            namespace {{action.Ns}}.Api;

            /// <summary>The action {{action.Route}} on the whole collection of {{action.Plural}}, declared once with <c>EolentOperation</c> (the OpenAPI description and the manifest <c>operations</c> are generated from it).</summary>
            public static class {{action.Entity}}{{action.Verb}}Endpoints
            {
                private const string Module = {{action.Module}}Endpoints.Module;

                /// <summary>Maps <c>POST {{path}}</c>.</summary>
                public static IEndpointRouteBuilder Map{{action.ClassName}}(this IEndpointRouteBuilder endpoints)
                {
                    ArgumentNullException.ThrowIfNull(endpoints);
                    endpoints.MapPost("{{path}}", (Func<HttpContext, {{action.ClassName}}, Task<IResult>>)RunAsync)
                        .RequirePermission("{{action.Permission}}")
                        .EolentOperation(Module, "{{operationId}}", Tenancy.TenantScoped, "{{action.Entity}}", "{{EntityDefinition.Words(action.Verb)}} the {{action.Plural}}.")
            {{(hasRequest ? $"            .Accepts<{action.RequestName}>(\"application/json\")\n" : string.Empty)}}            .Produces<{{action.Record}}>(StatusCodes.Status200OK);
                    return endpoints;
                }

                private static async Task<IResult> RunAsync(HttpContext context, {{action.ClassName}} action)
                {
            {{read}}        var answer = await action.RunAsync({{(hasRequest ? "request, " : string.Empty)}}context.RequestAborted).ConfigureAwait(false);
                    return Results.Ok(answer);
                }
            }

            """.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n\n\n", "\n\n", StringComparison.Ordinal);
    }

    private static string CollectionActionTestCode(ActionRequest action)
    {
        var hasRequest = action.Request.Count > 0;
        var host = action.Module + "ApiHost";
        var body = hasRequest
            ? $"{host}.Json(new Dictionary<string, object?> {{ {string.Join(", ", action.Request.Select(static f => $"[\"{f.Wire}\"] = {f.Sample}"))} }})"
            : $"{host}.Json(new Dictionary<string, object?>())";
        var path = $"\"/api/v1/{action.Plural.ToLowerInvariant()}/actions/{action.Route}\"";
        return $$"""
            using System;
            using System.Collections.Generic;
            using System.Net;
            using System.Threading.Tasks;

            namespace {{action.Ns}}.Tests;

            /// <summary>The action {{action.Route}} on the whole collection of {{action.Plural}} over HTTP: a person who holds {{action.Permission}} runs it and gets its record, a person without it is refused.</summary>
            public sealed class {{action.ClassName}}Tests
            {
                [Fact]
                public async Task A_person_with_the_permission_runs_the_action_on_the_collection()
                {
                    await using var host = new {{host}}();
                    using var client = host.Client({{host}}.AdminA, {{host}}.TenantA);
                    using var response = await client.PostAsync(new Uri({{path}}, UriKind.Relative), {{body}});
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    Assert.Equal(0, (await {{host}}.ReadAsync(response)).GetProperty("processed").GetInt32());
                }

                [Fact]
                public async Task A_person_without_the_permission_is_refused()
                {
                    await using var host = new {{host}}();
                    using var client = host.Client({{host}}.NoRoleA, {{host}}.TenantA);
                    using var response = await client.PostAsync(new Uri({{path}}, UriKind.Relative), {{body}});
                    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                }
            }

            """.Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}
