"""Build the install and source archives without Fan Control's own DLLs."""
import hashlib
from pathlib import Path
from xml.etree import ElementTree
import zipfile

root = Path(__file__).resolve().parents[1]
name = "FanControl.NzxtHubLite"
plugin = root / f"src/{name}/bin/Release/netstandard2.0/{name}.dll"
if not plugin.is_file():
    raise SystemExit("Run dotnet build -c Release first.")

version = ElementTree.parse(root / "Directory.Build.props").findtext(".//Version")
dest = root / "dist"
dest.mkdir(exist_ok=True)


def package(suffix, entries):
    archive = dest / f"{name}-{version}{suffix}.zip"
    with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED) as bundle:
        for path, target in entries:
            bundle.write(path, target)
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    (dest / (archive.name + ".sha256")).write_text(f"{digest}  {archive.name}\n")
    print(f"{archive}\nSHA-256: {digest}")


package("", [(plugin, plugin.name), (root / "README.md", "START HERE.txt"),
             (root / "LICENSE", "LICENSE.txt"), (root / "docs/protocol.md", "docs/protocol.md")])

sources = [root / path for path in (".gitignore", "AGENTS.md", "Directory.Build.props",
           f"{name}.slnx", "global.json", "LICENSE", "README.md", "docs/protocol.md")]
for pattern in ("scripts/*.py", "src/*/*.cs", "src/*/*.csproj", "tests/*/*.cs", "tests/*/*.csproj"):
    sources.extend(sorted(root.glob(pattern)))
package("-source", [(p, Path(name) / p.relative_to(root)) for p in sources])
