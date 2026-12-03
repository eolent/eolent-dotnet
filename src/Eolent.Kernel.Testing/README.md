# Eolent.Kernel.Testing

**For tests, samples and conformance runs. Never for production.**

A test token issuer for Eolent hosts:
- `TestTokenIssuer` creates an RSA key and issues signed JWTs for `TestPrincipal`s.
- `services.AddEolentTestAuthentication(issuer)` configures bearer authentication that accepts only that issuer's tokens.
- `ConformanceFixture` holds the principals of the hub's conformance fixtures.

```xml
<PackageReference Include="Eolent.Kernel.Testing" />
```

Reference it from a **test project** only. It is a NuGet development dependency: the reference gets `PrivateAssets=all`, so neither this package nor its `Microsoft.AspNetCore.Authentication.JwtBearer` dependency flows to anything built on that project. A real deployment validates the tokens of its identity provider with `AddJwtBearer` and its own authority.

It is published so that add-on modules, which live in repositories of their own (hub ADR 0013), can test against the same principals as the kernel. Licence: Apache-2.0.
