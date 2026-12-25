#!/usr/bin/env python3
"""Checks that idp_denylist (lib.sh) gives ZITADEL's own default deny list (cmd/defaults.yaml, HTTPClient.DenyList, at the version in ZITADEL_VERSION)
with 172.16.0.0/12 split so that only the compose subnet is left open, for the default subnet and for others. Run it when ZITADEL_VERSION changes; CI runs it on every change.
Usage: check-denylist.py [path-to-defaults.yaml [path-to-docker-compose.yml]]   (without an argument the file is fetched at the pinned tag)"""
import ipaddress, pathlib, re, subprocess, sys, time, urllib.error, urllib.request

here = pathlib.Path(__file__).resolve().parent

def fetch(url):
    """GitHub's raw host answers 503 now and then (\"Backend.max_conn reached\"): try a few times, with a growing wait, before failing the check."""
    for attempt in range(5):
        try:
            return urllib.request.urlopen(url, timeout=30).read().decode()
        except (urllib.error.URLError, TimeoutError) as error:
            if attempt == 4 or (isinstance(error, urllib.error.HTTPError) and error.code < 500 and error.code != 429):
                raise
            print(f"fetching {url} failed ({error}); trying again", file=sys.stderr)
            time.sleep(2 ** attempt * 3)

version = (here / "ZITADEL_VERSION").read_text().strip()
if len(sys.argv) > 1:
    text = pathlib.Path(sys.argv[1]).read_text()
else:
    text = fetch(f"https://raw.githubusercontent.com/zitadel/zitadel/{version}/cmd/defaults.yaml")

block = text.split("HTTPClient:")[1].split("DefaultInstance:")[0].split("DenyList:")[1]
default = [re.match(r'\s*-\s*"?([^"\s#]+)', line).group(1) for line in block.split("\n") if line.strip().startswith("-")]
default_subnet = re.search(r'^IDP_SUBNET_DEFAULT="([^"]+)"', (here / "lib.sh").read_text(), re.M).group(1)
# lib.sh builds the list for any subnet of 172.16.0.0/12 (idp_denylist), so the same proof is made for the default and for other subnets (a second stack uses one)
def lib_list(sub):
    out = subprocess.run(["bash", "-c", 'source "$1"; idp_denylist "$2"', "_", str(here / "lib.sh"), sub], capture_output=True, text=True, check=True).stdout.strip()
    return out.split(",")

names = lambda items: {i for i in items if not re.match(r"^[0-9a-f:.]+(/\d+)?$", i)}
nets = lambda items: {ipaddress.ip_network(i) for i in items if i not in names(items)}
big = next(n for n in nets(default) if n.version == 4 and ipaddress.ip_network(default_subnet).subnet_of(n))
for sub in [default_subnet, "172.16.0.0/16", "172.17.5.0/24", "172.20.8.0/22", "172.31.255.240/28", "172.28.0.0/17"]:
    subnet = ipaddress.ip_network(sub)
    lib = lib_list(sub)
    expected_nets = (nets(default) - {big}) | set(big.address_exclude(subnet))
    if names(default) != names(lib) or expected_nets != nets(lib):
        print(f"idp_denylist {sub} in lib.sh does not match ZITADEL {version}'s default deny list minus {subnet}.", file=sys.stderr)
        print("  names only in default:", sorted(names(default) - names(lib)), "only in lib:", sorted(names(lib) - names(default)), file=sys.stderr)
        print("  networks only in expected:", sorted(map(str, expected_nets - nets(lib))), "only in lib:", sorted(map(str, nets(lib) - expected_nets)), file=sys.stderr)
        sys.exit(1)
# compose.override.yml replaces the proxy's `command` (a command cannot be merged): it must stay ZITADEL's own list at the pinned tag, with only the network and the constraint changed
def proxy_command(text):
    block = text.split("  proxy:")[1].split("    command:")[1]
    items = []
    for line in block.split("\n")[1:]:
        m = re.match(r'\s+-\s+"?(.*?)"?\s*$', line)
        if not m: break
        items.append(m.group(1))
    return items
compose_text = pathlib.Path(sys.argv[2]).read_text() if len(sys.argv) > 2 else fetch(f"https://raw.githubusercontent.com/zitadel/zitadel/{version}/deploy/compose/docker-compose.yml")
keep = lambda items: [i for i in items if not i.startswith(("--providers.docker.network=", "--providers.docker.constraints="))]
if keep(proxy_command(compose_text)) != keep(proxy_command((here / "compose.override.yml").read_text())):
    print(f"the proxy command in compose.override.yml differs from ZITADEL {version}'s docker-compose.yml (apart from the network and the constraint): update it.", file=sys.stderr)
    sys.exit(1)
print(f"ok: idp_denylist is ZITADEL {version}'s default deny list with only the subnet opened (checked for {default_subnet} and five others)")
