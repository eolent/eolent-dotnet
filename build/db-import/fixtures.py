#!/usr/bin/env python3
"""Writes the fixtures of the hub's bound-tenant and imported-entities categories for the application of check-db-import.sh, from the hub's example-shop.json.

Usage: fixtures.py <hub>/conformance/fixtures/example-shop.json <tenant A id> <tenant B id> <out file>
"""
import json
import sys

source, tenant_a, tenant_b, target = sys.argv[1:]
with open(source, encoding="utf-8") as file:
    example = json.load(file)

# Only what the three categories use: the application is the import and nothing else.
keep = ("$schema", "fixturesVersion", "importedModule", "importedRecords")
fixtures = {key: value for key, value in example.items() if key in keep}
fixtures["tenants"] = {"a": {"id": tenant_a, "slug": "alpha"}, "b": {"id": tenant_b, "slug": "beta"}}
fixtures["principals"] = {"tenantA": {"tokenEnv": "EOLENT_TOKEN_TENANT_A"}, "tenantB": {"tokenEnv": "EOLENT_TOKEN_TENANT_B"}}
fixtures["resource"] = example["resource"]
fixtures["deployment"] = {"tenancy": "multi", "capabilities": ["concurrency", "audit", "importedRecords"]}

# The other application's tables have no referrer of its own here (a tenant-scoped module that refers to an imported entity is not part of the import).
fixtures["importedModule"].pop("referrer", None)
fixtures["importedModule"]["createPermission"] = "Shop.Products.Create"

# The collections of this implementation: a path is the plural in lower case, without hyphens (partycustomers), as for every entity.
text = json.dumps(fixtures, indent=2)
for hyphenated in ("party-customers", "party-suppliers"):
    assert hyphenated in text, "the hub's fixtures no longer name " + hyphenated
    text = text.replace(hyphenated, hyphenated.replace("-", ""))

with open(target, "w", encoding="utf-8") as file:
    file.write(text)
