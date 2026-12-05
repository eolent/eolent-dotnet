# The claim target of the reference identity provider (local use only). Build context: the repository root (compose.override.yml sets it).
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Build.targets Directory.Packages.props .editorconfig ./
COPY src/Eolent.Architecture src/Eolent.Architecture
COPY build/layer-rules build/layer-rules
COPY README.md README.md
COPY deploy/reference-idp/claims/Eolent.ReferenceIdp.Claims deploy/reference-idp/claims/Eolent.ReferenceIdp.Claims
RUN dotnet publish deploy/reference-idp/claims/Eolent.ReferenceIdp.Claims -c Release -o /out -p:RestoreLockedMode=true

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
ENTRYPOINT ["dotnet", "Eolent.ReferenceIdp.Claims.dll"]
