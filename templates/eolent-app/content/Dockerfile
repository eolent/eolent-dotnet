# The image of the AppPrefix host (docs/plans/deployment-kit.md of eolent-dotnet). Build it from the folder of the solution:  docker build -t eolent-app-slug-host .
# The Eolent packages come from the sources of nuget.config (nuget.org; a local feed inside this folder only when you build the packages yourself from code that is not released).

# The files that decide a restore (projects, lock files, Directory.*.props, nuget.config, the local feed folder, if there is one) are picked out first, so that an edit of code does not restore the packages again.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS inputs
WORKDIR /ctx
COPY . .
RUN mkdir /inputs && find . -type f \( -name '*.csproj' -o -name 'packages.lock.json' -o -name 'Directory.*.props' -o -name 'Directory.*.targets' -o -name 'global.json' -o -name 'nuget.config' -o -path './.nuget-feed/*' \) -exec cp --parents {} /inputs \;

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Lock files are committed (`dotnet restore` writes them) and the restore holds to them. A feed folder inside this folder (.nuget-feed) is for packages you built yourself.
COPY --from=inputs /inputs ./
RUN dotnet restore src/AppPrefix.Host -p:RestoreLockedMode=true
COPY . .
RUN dotnet publish src/AppPrefix.Host -c Release -o /out --no-restore

# Alpine: its busybox has the wget that the health check below uses. The host runs as the image's own unprivileged user.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine
WORKDIR /app
# Npgsql loads the Kerberos library when it connects (an Alpine image does not have it, and the host would fail at its first database call).
RUN apk add --no-cache krb5-libs
COPY --from=build /out .
# PGGSSENCMODE=disable: by default Npgsql first asks for Kerberos (GSSAPI) encryption of the connection, and on this image that call crashes the process now and then (exit code 139, at the first database call).
# TLS is not affected: that is the connection string's SSL Mode. deploy/compose.yaml sets none, so Npgsql's default applies (TLS only if the database offers it).
# Set the variable to prefer only where the database asks for Kerberos encryption, on an image whose GSSAPI works.
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://+:8080 \
    DOTNET_gcServer=0 \
    PGGSSENCMODE=disable
# The Data Protection key ring (Eolent:DataProtection:KeysPath): a named volume mounted here takes the folder's owner when it is first created, so the unprivileged user can write its keys.
# The same for the files of records (Eolent:Files:Folder).
RUN mkdir /keys /files && chown "$APP_UID" /keys /files
USER $APP_UID
EXPOSE 8080
# Liveness only: a database outage must not make the container restart in a loop (readiness is /health/ready, for the proxy and the operator).
HEALTHCHECK --interval=15s --timeout=3s --start-period=20s --retries=3 CMD wget -q -O /dev/null http://localhost:8080/health/live || exit 1
ENTRYPOINT ["dotnet", "AppPrefix.Host.dll"]
