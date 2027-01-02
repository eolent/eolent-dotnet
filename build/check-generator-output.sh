#!/usr/bin/env bash
# Proves that what the eolent command line writes into an application of your own builds with warnings as errors, passes `dotnet format --verify-no-changes` and its tests (hub plan
# client-of-an-outside-service, decisions 1, 2, 3 and 7): an application with its own tokens and a prefix that sorts after Microsoft (Octo), a module whose first entity is a mirror with a key and server fields,
# an entity owned by a person and one owned by a department, a child mirror whose key is unique within its parent, an entity with a server field and native create and update, two row actions, a collection action, entities without a text field (named by a number key and by a short id, one with a guid key), JSON fields, an entity with files and files for one that exists (which wires the files module into the host), a job (which wires the jobs module into the host), a client and the Kafka module.
# It is done in two applications, which CI checks side by side: every `eolent ... add` builds and tests the module, so one module with all of it takes much longer than two with half each.
# mirrors: the mirrors, server fields, actions, files, jobs, the client and Kafka; records: owned records, soft delete, entities without a text field; imports are in both.
# Usage: build/check-generator-output.sh [mirrors|records]   (run from the repository root; it builds Release first; without an argument both, one after the other)
set -euo pipefail
part="${1:-}"
if [[ -z "$part" ]]; then "$0" mirrors; "$0" records; exit; fi
[[ "$part" == mirrors || "$part" == records ]] || { echo "Unknown part: $part. Usage: build/check-generator-output.sh [mirrors|records]" >&2; exit 2; }
"$(dirname "$0")/build-release.sh"

root="$(pwd)"
work="$(mktemp -d)"
# The template engine keeps what `dotnet new install` adds under the CLI home: a home of its own leaves the templates installed on this machine alone, and goes away with $work.
export DOTNET_CLI_HOME="$work/home" DOTNET_GENERATE_ASPNET_CERTIFICATE=false
trap 'rm -rf "$work" || { sleep 2; rm -rf "$work" || true; }' EXIT
feed="$work/feed"
mkdir -p "$feed"
# A cache of its own: the packages of this run have the same version as an earlier run, and the global cache would hand out the old ones.
export NUGET_PACKAGES="$work/packages"
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -n 1)
dotnet pack Eolent.sln -c Release -o "$feed" --no-build >/dev/null
dotnet new install "$feed/Eolent.Templates.$version.nupkg" >/dev/null
dotnet tool install Eolent.Cli --tool-path "$work/tools" --add-source "$feed" --version "$version" >/dev/null
eolent="$work/tools/eolent"

cd "$work"
"$eolent" new Octo --auth own >/dev/null
cd Octo
cat > nuget.config <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="feed" value="$feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="feed"><package pattern="Eolent.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
EOF

run() { echo "   eolent $*"; "$eolent" "$@" --json > "$work/step.json" || { cat "$work/step.json"; echo "eolent $* failed."; exit 1; }; }
if [[ "$part" == mirrors ]]; then
  echo "1. A module whose first entity is a mirror: a key, server fields, no native create or update."
  run module add Supply --entity Supplier --plural Suppliers --field code:string:required --field name:string:required \
    --field 'status:string:server:values=Pending|Confirmed:default=Pending' --field lastError:string:300:server --key code --no-create --no-update
  { dotnet restore Octo.slnx > "$work/restore.log" 2>&1 || { cat "$work/restore.log"; exit 1; }; }
  grep -q 'IsUnique()' src/Octo.Supply/Octo.Supply.Infrastructure/SupplierStore.cs || { echo "The key of Supplier has no unique index."; exit 1; }
  grep -q 'is a mirror' src/Octo.Supply/AGENTS.md || { echo "The module's guide does not say how the mirror is written."; exit 1; }
  test -f tests/Octo.Supply.Tests/MemorySupplierStore.cs || { echo "The shared store in memory of Supplier was not written."; exit 1; }

  echo "2. A child mirror whose key is unique within its parent, an entity with a server field and native create and update, two row actions, a collection action, a job and a client."
  run entity add Offer --module Supply --plural Offers --field supplierId:guid:required:ref=Supplier --field sku:string:required --field price:decimal:precision=18,2 \
    --field syncedAt:datetime --server syncedAt --key sku --key-within supplierId --no-create --no-update --delete
  run entity add Order --module Supply --plural Orders --field number:string:required --field instructions:text --field 'terms:text:required:8000' --field 'state:string:server:values=Draft|Sent:default=Draft' --field remoteId:string:server
  ! grep -q 'remoteId\|"state"' src/Octo.Supply/entities/Order.json || { echo "A server field of Order is in its web definition."; exit 1; }
  run action add Supply Supplier refresh --request note:string,force:bool
  run action add Supply Offer re-price --response RepriceResult
  run action add Supply Supplier sync --collection --request force:bool --response SyncResult
  grep -q '"Supply.Suppliers.Sync"' src/Octo.Supply/Octo.Supply.Api/module.json || { echo "The permission of the collection action is not in module.json."; exit 1; }
  grep -q '"Supply.Offers.RePrice"' src/Octo.Supply/Octo.Supply.Api/module.json || { echo "The permission of the action is not in module.json."; exit 1; }
  run entity add Contract --module Supply --plural Contracts --field name:string:required --field terms:json --field meta:json:required:500 --delete --attachments
  grep -q 'eolent migrations add AddFiles' "$work/step.json" || { echo "The first entity with files does not name the migration."; exit 1; }
  grep -q 'new FilesModule(builder.Configuration)' src/Octo.Host/Program.cs || { echo "The first entity with files did not wire the files module into the host."; exit 1; }
  grep -q 'ISoftDeletable' src/Octo.Supply/Octo.Supply.Domain/Contract.cs || { echo "Contract (--delete) is not soft-deletable."; exit 1; }
  grep -q '"Supply.Contracts.Restore"' src/Octo.Supply/Octo.Supply.Api/module.json || { echo "The manifest of Contract has no Restore permission."; exit 1; }
  run attachments add Supply Order
  for id in supplyContractFilesCreate supplyOrderFilesDownload; do grep -q "\"$id\"" src/Octo.Supply/Octo.Supply.Api/module.json || { echo "The manifest has no operation $id."; exit 1; }; done
  run job add Supply Offers.Refresh --cron '0 * * * *'
  grep -q 'AddEolentJobs' src/Octo.Host/Program.cs || { echo "The first job did not wire the jobs module into the host."; exit 1; }
  grep -q '| Eolent.Jobs |' THIRD-PARTY.md || { echo "The jobs module is not in THIRD-PARTY.md."; exit 1; }
  grep -q 'Idempotency-Key' "$work/step.json" || { echo "The answer of job add does not name the Idempotency-Key header."; exit 1; }
  run job add Supply Offers.Send --queue
  grep -q '"queue": true' src/Octo.Supply/Octo.Supply.Api/module.json || { echo "The manifest has no queued job."; exit 1; }
  run client add Supply Catalog --base-address https://catalog.example.com --auth key
  run add kafka
  grep -q 'new KafkaModule(builder.Configuration)' src/Octo.Host/Program.cs || { echo "add kafka did not wire the Kafka module into the host."; exit 1; }
  grep -q '"supply.\*"' src/Octo.Host/appsettings.Development.json || { echo "add kafka did not choose the events of the module."; exit 1; }
  test -f compose.dev.yaml || { echo "add kafka wrote no development broker."; exit 1; }
  # The import (spec/import.md), added to an entity that exists and written with a new one that names its parent; its tests run on a real database.
  run import add --entity Order --module Supply
  run entity add Shipment --module Supply --plural Shipments --field number:int:required --field details:json --field orderId:guid:required:ref=Order --field parentId:guid:ref=Shipment --key number --import
else
  echo "1. A module with a plain first entity."
  run module add Supply --entity Warehouse --plural Warehouses --field name:string:required
  { dotnet restore Octo.slnx > "$work/restore.log" 2>&1 || { cat "$work/restore.log"; exit 1; }; }

  echo "2. Entities owned by a person and by a department, soft delete, entities without a text field, and imports."
  run entity add Memo --module Supply --plural Memos --field title:string:required --owned person
  grep -q 'IOwnedByPerson' src/Octo.Supply/Octo.Supply.Domain/Memo.cs || { echo "Memo is not owned by a person."; exit 1; }
  grep -q '"recordAccess"' src/Octo.Supply/Octo.Supply.Api/module.json || { echo "The manifest of Memo has no recordAccess."; exit 1; }
  run entity add Folder --module Supply --plural Folders --field title:string:required --owned department
  grep -q 'ChooseDepartmentAsync' src/Octo.Supply/Octo.Supply.Application/FolderService.cs || { echo "The service of Folder does not choose the department."; exit 1; }
  run entity add Receipt --module Supply --plural Receipts --field number:string:required --delete --hard-delete
  ! grep -q 'ISoftDeletable' src/Octo.Supply/Octo.Supply.Domain/Receipt.cs || { echo "Receipt (--hard-delete) is soft-deletable."; exit 1; }
  run entity soft-delete Supply Receipt
  grep -q 'ISoftDeletable' src/Octo.Supply/Octo.Supply.Domain/Receipt.cs || { echo "Receipt is not soft-deletable after entity soft-delete."; exit 1; }
  grep -q '"Supply.Receipts.Purge"' src/Octo.Supply/Octo.Supply.Api/module.json || { echo "The manifest of Receipt has no Purge permission after entity soft-delete."; exit 1; }
  run entity add Dossier --module Supply --plural Dossiers --field title:string:required --owned department --delete --attachments
  grep -q 'IOwnedByDepartment' src/Octo.Supply/Octo.Supply.Domain/Dossier.cs || { echo "Dossier is not owned by a department."; exit 1; }
  run entity add Movement --module Supply --plural Movements --field number:int:required --field moved:decimal --key number --delete
  run entity add Ledger --module Supply --plural Ledgers --field serial:long:required --field total:decimal --key serial
  run entity add Allocation --module Supply --plural Allocations --field quantity:int:required --field movementId:guid:required:ref=Movement --delete --hard-delete
  run entity add Stock --module Supply --plural Stocks --field movementId:guid:required:ref=Movement --field level:int:required --key movementId
  grep -q '"display": "number"' src/Octo.Supply/entities/Movement.json || { echo "The number key of Movement does not name its rows."; exit 1; }
  for name in Allocation Stock; do grep -q '"display": "id"' "src/Octo.Supply/entities/$name.json" || { echo "The rows of $name are not named by a short id."; exit 1; }; done
  # The import of an entity owned by a department.
  run import add --entity Dossier --module Supply
  grep -q 'ImportReferences.Department("supply.Dossier")' src/Octo.Supply/Octo.Supply.Api/DossierImport.cs || { echo "A row of Dossier cannot name its department."; exit 1; }
  # An entity without a text field, with an import that names a linked record by its number key.
  run entity add Transfer --module Supply --plural Transfers --field quantity:int:required --field movementId:guid:required:ref=Movement --import
  test -f tests/Octo.Supply.Tests/TransferImportTests.cs || { echo "The import tests of Transfer were not written."; exit 1; }
fi

echo "3. Restore, build with warnings as errors, format, test."
{ dotnet restore Octo.slnx > "$work/restore.log" 2>&1 || { cat "$work/restore.log"; exit 1; }; }
dotnet build Octo.slnx --no-restore -c Release -warnaserror >/dev/null || { dotnet build Octo.slnx --no-restore -c Release -warnaserror | grep -E 'error' | sort -u | head -40; exit 1; }
dotnet format Octo.slnx --verify-no-changes --no-restore || { echo "What the generator wrote does not pass dotnet format."; exit 1; }
dotnet test tests/Octo.Supply.Tests --no-build -c Release
dotnet test tests/Octo.Architecture.Tests --no-build -c Release
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/Octo.Host --no-build -c Release -- --manifests=check

echo "What the generator writes builds, is formatted and passes its tests."
