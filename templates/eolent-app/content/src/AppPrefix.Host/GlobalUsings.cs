// The host's own namespace for Program.cs (HostContext, OwnGrantStore). It is here, not among the usings of Program.cs, because `dotnet format` keeps those sorted and where the application's name sorts among
// `Eolent.*`, `Microsoft.*` and the rest depends on the name chosen: a using in Program.cs would be in the right place for some names only. This file has one line, which is sorted for every name.
global using AppPrefix.Host;
