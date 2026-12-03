# Eolent.Kernel.Testing.Data.SqlServer

**For tests only. Never for production.**

A real SQL Server in Docker (Testcontainers) for the data tests of an Eolent module. There is one server per test run and a database of its own per test, and the schema is built from your model. Docker must be running. It works like `Eolent.Kernel.Testing.Data.PostgreSql`: use `SqlServerTestServer` with `Database(name, createSchema)` and `UseEolentSqlServer`.

**Licence terms of the image.** The container runs the Developer edition of Microsoft's `mssql/server` image, which Testcontainers starts with `ACCEPT_EULA=Y`. Running these tests accepts Microsoft's terms for that image, on the machine or CI runner that runs them.

**Licence of the driver.** The package depends on `Eolent.Kernel.Data.SqlServer`, the optional SQL Server package. Through it come the SQL Server driver and two Microsoft-licensed binaries that the driver needs. The hub's ADR 0005 accepts those binaries as a named exception, in that optional package and in this test package only. An add-on that tests only on PostgreSQL does not need this package.

The package is a NuGet development dependency (`PrivateAssets=all` for the project that references it). Licence: Apache-2.0.
