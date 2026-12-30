#!/usr/bin/env python3
"""Edits the host of the generated application for check-db-import.sh.

Usage: host.py sqlserver <Program.cs>                       the application's own tables on SQL Server instead of PostgreSQL
       host.py conformance <Program.cs> <tenant A> <tenant B>  what the conformance categories need: the two tenants and the access endpoint
"""
import sys


def swap(text, old, new):
    # Every edit says what it expects to find: a template that changed shape fails here.
    assert old in text, "the host no longer has: " + old.strip()[:100]
    return text.replace(old, new, 1)


mode, path = sys.argv[1], sys.argv[2]
with open(path, encoding="utf-8") as file:
    text = file.read()

if mode == "sqlserver":
    text = swap(text, "using Eolent.Kernel.Data.PostgreSql;", "using Eolent.Kernel.Data.SqlServer;")
    text = swap(text, "options.UseEolentPostgreSql(connection)", "options.UseEolentSqlServer(connection)")
else:
    tenant_a, tenant_b = sys.argv[3], sys.argv[4]
    # An application with its own tokens has no identity module, so the access endpoint is mapped here and belongs to no manifest
    # (the manifests were checked before this edit). The check of the description against the manifests would refuse the
    # access operation that no manifest lists, so it is off for this run only; the script has already run --manifests=check.
    text = swap(text, "app.MapEolentSettings();", "app.MapEolentSettings();\napp.MapEolentAccess(\"tenants\");")
    text = swap(text, "=> options.Title = \"Acme\";", "{ options.Title = \"Acme\"; options.CheckManifests = false; }")
    text = swap(text, "await app.RunAsync();", f"""foreach (var (tenantId, slug) in new[] {{ (Guid.Parse("{tenant_a}"), "alpha"), (Guid.Parse("{tenant_b}"), "beta") }})
{{
    await using var seeding = app.Services.CreateAsyncScope();
    await seeding.ServiceProvider.GetRequiredService<Eolent.Tenants.Application.TenantProvisioner>().EnsureAsync(tenantId, slug, slug, null, System.Threading.CancellationToken.None);
}}

await app.RunAsync();""")

with open(path, "w", encoding="utf-8") as file:
    file.write(text)
