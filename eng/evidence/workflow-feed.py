"""Emit a deterministic sha256sum manifest for one candidate's complete consumer feed."""
import argparse
import hashlib
from io import BytesIO
import json
from pathlib import Path
import re
import xml.etree.ElementTree as ET
import zipfile

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("revision", help="full expected Git commit")
parser.add_argument("feed", nargs="?", type=Path, default=Path("artifacts/packages"))
args = parser.parse_args()
if not re.fullmatch("[0-9a-f]{40}", args.revision):
    parser.error("expected a full 40-character commit")

graph = Path(__file__).resolve().parents[1] / "package-graph.json"
missing = set(json.loads(graph.read_text())["packages"])
manifest = []
versions = set()
for package in sorted(args.feed.glob("*.nupkg")):
    data = package.read_bytes()
    # Hash exactly the bytes whose metadata we inspect, even if a pack runs concurrently.
    with zipfile.ZipFile(BytesIO(data)) as archive:
        specs = [name for name in archive.namelist() if name.endswith(".nuspec")]
        if len(specs) != 1:
            parser.error(f"{package}: expected one nuspec")
        spec = ET.fromstring(archive.read(specs[0]))
    name = spec.findtext("{*}metadata/{*}id")
    version = spec.findtext("{*}metadata/{*}version")
    if name not in missing or not version or package.name != f"{name}.{version}.nupkg":
        parser.error(f"{package}: unexpected, duplicate or mislabeled package")
    repo = spec.find("{*}metadata/{*}repository")
    if repo is None or repo.get("commit") != args.revision:
        parser.error(f"{package}: expected repository commit {args.revision}")
    missing.remove(name)
    versions.add(version)
    manifest.append(f"{hashlib.sha256(data).hexdigest()}  {package.name}")

if missing:
    parser.error(f"missing packages: {sorted(missing)}")
if len(versions) != 1:
    parser.error(f"mixed versions: {sorted(versions)}")
print(*manifest, sep="\n")
