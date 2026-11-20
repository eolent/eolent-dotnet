# Vendored manifest schema

`module.schema.json` is a copy of `spec/module.schema.json` in the hub repository, [eolent/eolent](https://github.com/eolent/eolent). The specification is authoritative: change the schema there and copy it here, never the other way round. A copy is kept so the kernel validates manifests with no network access.

Copied from the hub at commit `94ff6cc` (manifest format 0.2). The conformance wiring (plan item D12) adds a check that the copy equals the hub's file.
