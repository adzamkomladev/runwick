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
parser.add_argument("--with-symbols", action="store_true",
                    help="require an isolated feed with exactly one .snupkg per .nupkg and hash both")
args = parser.parse_args()
if not re.fullmatch("[0-9a-f]{40}", args.revision):
    parser.error("expected a full 40-character commit")

graph = Path(__file__).resolve().parents[1] / "package-graph.json"
names = json.loads(graph.read_text())["packages"]
suffixes = (".nupkg", ".snupkg") if args.with_symbols else (".nupkg",)
missing = {(name, suffix) for name in names for suffix in suffixes}
manifest = []
versions = set()
packages = args.feed.iterdir() if args.with_symbols else args.feed.glob("*.nupkg")
for package in sorted(packages):
    if package.suffix not in suffixes or not package.is_file():
        parser.error(f"{package}: unexpected feed entry")
    data = package.read_bytes()
    # Hash exactly the bytes whose metadata we inspect, even if a pack runs concurrently.
    with zipfile.ZipFile(BytesIO(data)) as archive:
        specs = [name for name in archive.namelist() if name.endswith(".nuspec")]
        if len(specs) != 1:
            parser.error(f"{package}: expected one nuspec")
        spec = ET.fromstring(archive.read(specs[0]))
        if args.with_symbols:
            extension = ".pdb" if package.suffix == ".snupkg" else ".dll"
            payload = spec.findtext("{*}metadata/{*}id", "") + extension
            if not any(Path(item.filename).name == payload and item.file_size for item in archive.infolist()):
                parser.error(f"{package}: missing {payload}")
    name = spec.findtext("{*}metadata/{*}id")
    version = spec.findtext("{*}metadata/{*}version")
    identity = (name, package.suffix)
    if identity not in missing or not version or package.name != f"{name}.{version}{package.suffix}":
        parser.error(f"{package}: unexpected, duplicate or mislabeled package")
    repo = spec.find("{*}metadata/{*}repository")
    if repo is None or repo.get("commit") != args.revision:
        parser.error(f"{package}: expected repository commit {args.revision}")
    missing.remove(identity)
    versions.add(version)
    manifest.append(f"{hashlib.sha256(data).hexdigest()}  {package.name}")

if missing:
    parser.error(f"missing packages: {sorted(name + suffix for name, suffix in missing)}")
if len(versions) != 1:
    parser.error(f"mixed versions: {sorted(versions)}")
print(*manifest, sep="\n")
