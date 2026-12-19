"""Check deterministic archives and release/source file allowlists."""
import hashlib
import os
from pathlib import Path
import tempfile
import unittest
import zipfile

from package import NAME, SOURCE_FILES, TIMESTAMP, package


class PackageTests(unittest.TestCase):
    def test_archives_ignore_mtime_and_exclude_host_and_build_files(self):
        version = "0.2.0-test"
        plugin = f"src/{NAME}/bin/Release/netstandard2.0/{NAME}.dll"
        included = [
            "scripts/package.py", "scripts/test_package.py",
            f"src/{NAME}/Plugin.cs", f"src/{NAME}/{NAME}.csproj",
            f"tests/{NAME}.Tests/PluginTests.cs",
        ]
        excluded = [
            "lib/FanControl.Plugins.dll", "lib/HidSharp.dll",
            f"src/{NAME}/bin/Release/netstandard2.0/FanControl.Plugins.dll",
            f"src/{NAME}/bin/Release/netstandard2.0/HidSharp.dll",
            f"src/{NAME}/obj/Release/Generated.cs", ".serena/local.yml",
            ".github/modernize/generated.yml", "dist/old.dll",
        ]
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for relative in (*SOURCE_FILES, *included, *excluded, plugin):
                file = root / relative
                file.parent.mkdir(parents=True, exist_ok=True)
                file.write_bytes(relative.encode("utf-8"))
            (root / "Directory.Build.props").write_text(
                f"<Project><PropertyGroup><Version>{version}</Version></PropertyGroup></Project>",
                encoding="utf-8",
            )

            package(root)
            files = sorted((root / "dist").glob("*.zip"))
            first_run = {file.name: file.read_bytes() for file in files}
            for relative in (*SOURCE_FILES, *included, plugin):
                os.utime(root / relative, (1_600_000_000, 1_600_000_000))
            package(root)
            self.assertEqual(len(files), 2)
            for file in files:
                data = file.read_bytes()
                self.assertEqual(data, first_run[file.name])
                digest = hashlib.sha256(data).hexdigest()
                self.assertEqual(
                    file.with_name(file.name + ".sha256").read_bytes(),
                    f"{digest}  {file.name}\n".encode("ascii"),
                )
                with zipfile.ZipFile(file) as archive:
                    expected = (
                        [f"{NAME}/{path}" for path in (*SOURCE_FILES, *included)]
                        if file.name.endswith("-source.zip")
                        else [f"{NAME}.dll", "START HERE.txt", "LICENSE.txt", "docs/protocol.md"]
                    )
                    self.assertEqual(archive.namelist(), sorted(expected))
                    self.assertIsNone(archive.testzip())
                    for info in archive.infolist():
                        self.assertEqual(info.date_time, TIMESTAMP)
                        self.assertEqual(info.create_system, 3)
                        self.assertEqual(info.external_attr, 0o100644 << 16)
                        self.assertEqual(info.compress_type, zipfile.ZIP_STORED)


if __name__ == "__main__":
    unittest.main()
