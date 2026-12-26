# Eolent.Architecture

The architecture rules of [Eolent](https://github.com/eolent/eolent) modules, for your own solution. A module has five layers (Domain, Contracts, Application, Infrastructure, Api), layers depend inward only, and one module uses another only through its Contracts project (ADR 0004 and 0009). This package enforces that in two ways.

## 1. At compile time

Install the package in every project of your modules:

```xml
<PackageReference Include="Eolent.Architecture" Version="0.2.0-alpha.16" PrivateAssets="all" ExcludeAssets="compile;runtime" />
```

A project named `<Prefix>.<Module>.<Layer>` with at least three name parts (for example `Acme.Billing.Domain`; a project called `Acme.Api` is not a layer) gets the banned namespaces of its layer, which the banned-API analyzer reports as `RS0030` when code names one in an expression. The rule files ship with the package; set `EolentLayerRulesFolder` to use your own. Set `EolentLayer` in a project whose name does not end in a layer. The `ExcludeAssets` keeps the library and its dependencies out of the output of your layer projects: the compile-time rules need only the analyzer and the MSBuild files. Treat warnings as errors (`TreatWarningsAsErrors`) so a finding fails the build. The analyzer sees a namespace where code writes it out; the check below also catches the types that arrive indirectly.

## 2. In a test

```csharp
var options = new ArchitectureOptions { Prefix = "Acme" };
var solutionRoot = ProjectGraph.FindRoot("Acme.sln");
var rulesFolder = Path.Combine(solutionRoot, "layer-rules"); // one folder per layer with a BannedSymbols.txt: copy build/layer-rules of the package (in your NuGet cache) or write your own
var graph = ProjectGraph.Load(solutionRoot, options);
var rules = new ArchitectureChecks(options);

Assert.Empty(rules.Layout(graph));            // names and folders
Assert.Empty(rules.References(graph));        // layers point inward; other modules only through Contracts
Assert.Empty(rules.DeclaredDependencies(graph)); // module.json lists every module that is used
Assert.Empty(rules.Packages(graph, rulesFolder)); // layer projects reference no banned package
```

`TypeRules.Violations(assembly, LayerRules.Load(rulesFolder, layer))` checks the compiled types of a layer assembly against the layer's banned namespaces (it reads the assembly's metadata with `System.Reflection.Metadata`; [hub ADR 0015](https://github.com/eolent/eolent/blob/main/docs/adr/0015-own-compiled-type-check.md)). The assembly must be loaded from a file: a dynamic or in-memory assembly throws `ArgumentException`.

The rules are described in the [module template guide](https://github.com/eolent/eolent-dotnet/blob/main/AGENTS.md) of the repository. Licence: Apache-2.0.
