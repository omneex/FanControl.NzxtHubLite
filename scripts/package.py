"""Build deterministic install and source archives without host assemblies."""
import hashlib
from pathlib import Path
from xml.etree import ElementTree
import zipfile

NAME = "FanControl.NzxtHubLite"
TIMESTAMP = (1980, 1, 1, 0, 0, 0)
SOURCE_FILES = (
    ".gitattributes", ".gitignore", "AGENTS.md", "Directory.Build.props",
    f"{NAME}.slnx", "global.json", "LICENSE", "README.md", "docs/protocol.md",
    ".github/workflows/ci.yml",
)
SOURCE_PATTERNS = (
    "scripts/*.py", "src/*/*.cs", "src/*/*.csproj",
    "tests/*/*.cs", "tests/*/*.csproj",
)


def write_archive(archive, entries):
    # Stored entries avoid variation between compression-library versions.
    # A fixed timestamp, Unix regular-file mode and sorted POSIX names avoid
    # filesystem time, permissions, enumeration and OS-specific metadata.
    with zipfile.ZipFile(archive, "w") as bundle:
        for path, target in sorted(entries, key=lambda entry: entry[1]):
            info = zipfile.ZipInfo(target, TIMESTAMP)
            info.create_system = 3
            info.external_attr = 0o100644 << 16
            bundle.writestr(info, path.read_bytes())
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    checksum = archive.with_name(archive.name + ".sha256")
    checksum.write_bytes(f"{digest}  {archive.name}\n".encode("ascii"))
    print(f"{archive}\nSHA-256: {digest}")


def package(root):
    plugin = root / f"src/{NAME}/bin/Release/netstandard2.0/{NAME}.dll"
    if not plugin.is_file():
        raise SystemExit("Run dotnet build -c Release first.")

    version = ElementTree.parse(root / "Directory.Build.props").findtext(".//Version")
    dest = root / "dist"
    dest.mkdir(exist_ok=True)
    install = [
        (plugin, plugin.name), (root / "README.md", "START HERE.txt"),
        (root / "LICENSE", "LICENSE.txt"),
        (root / "docs/protocol.md", "docs/protocol.md"),
    ]
    sources = [root / path for path in SOURCE_FILES]
    for pattern in SOURCE_PATTERNS:
        sources.extend(root.glob(pattern))
    source_entries = [(path, f"{NAME}/{path.relative_to(root).as_posix()}") for path in sources]

    write_archive(dest / f"{NAME}-{version}.zip", install)
    write_archive(dest / f"{NAME}-{version}-source.zip", source_entries)


if __name__ == "__main__":
    package(Path(__file__).resolve().parents[1])
