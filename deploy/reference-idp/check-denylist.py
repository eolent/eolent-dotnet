#!/usr/bin/env python3
"""Checks that IDP_DENYLIST in lib.sh is ZITADEL's own default deny list (cmd/defaults.yaml, HTTPClient.DenyList, at the version in ZITADEL_VERSION)
with 172.16.0.0/12 split so that only the compose subnet is left open. Run it when ZITADEL_VERSION changes; CI runs it on every change.
Usage: check-denylist.py [path-to-defaults.yaml]   (without an argument the file is fetched at the pinned tag)"""
import ipaddress, pathlib, re, sys, urllib.request

here = pathlib.Path(__file__).resolve().parent
version = (here / "ZITADEL_VERSION").read_text().strip()
if len(sys.argv) > 1:
    text = pathlib.Path(sys.argv[1]).read_text()
else:
    text = urllib.request.urlopen(f"https://raw.githubusercontent.com/zitadel/zitadel/{version}/cmd/defaults.yaml", timeout=30).read().decode()

block = text.split("HTTPClient:")[1].split("DefaultInstance:")[0].split("DenyList:")[1]
default = [re.match(r'\s*-\s*"?([^"\s#]+)', line).group(1) for line in block.split("\n") if line.strip().startswith("-")]
lib = re.search(r'^IDP_DENYLIST="([^"]+)"', (here / "lib.sh").read_text(), re.M).group(1).split(",")
subnet = ipaddress.ip_network(re.search(r'^IDP_SUBNET="([^"]+)"', (here / "lib.sh").read_text(), re.M).group(1))

names = lambda items: {i for i in items if not re.match(r"^[0-9a-f:.]+(/\d+)?$", i)}
nets = lambda items: {ipaddress.ip_network(i) for i in items if i not in names(items)}
big = next(n for n in nets(default) if n.version == 4 and subnet.subnet_of(n))
expected_nets = (nets(default) - {big}) | set(big.address_exclude(subnet))
if names(default) != names(lib) or expected_nets != nets(lib):
    print(f"IDP_DENYLIST in lib.sh does not match ZITADEL {version}'s default deny list minus {subnet}.", file=sys.stderr)
    print("  names only in default:", sorted(names(default) - names(lib)), "only in lib:", sorted(names(lib) - names(default)), file=sys.stderr)
    print("  networks only in expected:", sorted(map(str, expected_nets - nets(lib))), "only in lib:", sorted(map(str, nets(lib) - expected_nets)), file=sys.stderr)
    sys.exit(1)
print(f"ok: IDP_DENYLIST is ZITADEL {version}'s default deny list with only {subnet} opened")
