import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ENG = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ENG))

import version as version_tool  # noqa: E402


class SemanticVersionTests(unittest.TestCase):
    def test_accepts_semver_2_versions(self) -> None:
        values = (
            "0.1.0",
            "1.2.3-alpha",
            "1.2.3-alpha.1",
            "1.2.3-0.3.7",
            "1.2.3+build.007",
            "1.2.3-rc.1+sha.abcdef",
        )
        for value in values:
            with self.subTest(value=value):
                self.assertEqual(value, str(version_tool.SemanticVersion.parse(value)))

    def test_rejects_invalid_semver(self) -> None:
        values = (
            "1",
            "1.2",
            "01.2.3",
            "1.02.3",
            "1.2.03",
            "1.2.3-alpha.01",
            "1.2.3-",
            "1.2.3+",
            "1.2.3_alpha",
        )
        for value in values:
            with self.subTest(value=value):
                with self.assertRaises(version_tool.VersionError):
                    version_tool.SemanticVersion.parse(value)

    def test_bump_resets_lower_components_and_metadata(self) -> None:
        current = version_tool.SemanticVersion.parse("1.2.3-beta.2+build.9")
        self.assertEqual("2.0.0", str(current.bump("major")))
        self.assertEqual("1.3.0-rc.1", str(current.bump("minor", "rc.1")))
        self.assertEqual("1.2.4", str(current.bump("patch")))

    def test_bump_prerelease_keeps_numeric_version(self) -> None:
        current = version_tool.SemanticVersion.parse("1.2.3-alpha.1+build.9")
        self.assertEqual("1.2.3-alpha.2", str(current.bump("prerelease")))
        self.assertEqual("1.2.3-alpha.1", str(version_tool.SemanticVersion.parse("1.2.3-alpha").bump("prerelease")))

    def test_bump_prerelease_rejects_stable_versions_and_replacement_values(self) -> None:
        with self.assertRaisesRegex(version_tool.VersionError, "stable version"):
            version_tool.SemanticVersion.parse("1.2.3").bump("prerelease")
        with self.assertRaisesRegex(version_tool.VersionError, "replacement prerelease"):
            version_tool.SemanticVersion.parse("1.2.3-alpha.1").bump("prerelease", "beta.1")

    def test_promote_removes_prerelease_and_build_metadata(self) -> None:
        current = version_tool.SemanticVersion.parse("1.2.3-rc.1+build.9")
        self.assertEqual("1.2.3", str(current.promote()))


class FileRevisionTests(unittest.TestCase):
    def revision(self, value: str) -> int:
        return version_tool.file_revision(version_tool.SemanticVersion.parse(value))

    def test_maps_each_label(self) -> None:
        self.assertEqual(1, self.revision("0.1.0-alpha.1"))
        self.assertEqual(19999, self.revision("0.1.0-alpha.19999"))
        self.assertEqual(20003, self.revision("0.1.0-beta.3"))
        self.assertEqual(40007, self.revision("0.1.0-rc.7"))

    def test_stable_and_bare_labels(self) -> None:
        self.assertEqual(60000, self.revision("1.0.0"))
        self.assertEqual(0, self.revision("0.1.0-alpha"))
        self.assertEqual(20000, self.revision("0.1.0-beta"))
        self.assertEqual(40000, self.revision("0.1.0-rc"))

    def test_ignores_build_metadata(self) -> None:
        self.assertEqual(2, self.revision("0.1.0-alpha.2+sha.abc"))
        self.assertEqual(60000, self.revision("1.0.0+sha.abc"))

    def test_rejects_unsupported_prereleases(self) -> None:
        for value in ("0.1.0-preview.1", "0.1.0-alpha.1.2", "0.1.0-alpha.20000", "0.1.0-beta.20000",
                      "0.1.0-rc.99999", "0.1.0-alpha.x", "0.1.0-1"):
            with self.subTest(value=value):
                with self.assertRaises(version_tool.VersionError):
                    self.revision(value)

    def test_expected_file_version_uses_revision(self) -> None:
        version = version_tool.SemanticVersion.parse("0.1.0-alpha.2")
        self.assertEqual("0.1.0.2", version_tool.expected_file_version(version))


class VersionFileTests(unittest.TestCase):
    def test_script_and_module_show_the_same_versions(self) -> None:
        script = subprocess.check_output([sys.executable, "eng/version.py", "show"], cwd=ENG.parent)
        module = subprocess.check_output([sys.executable, "-m", "eng.version", "show"], cwd=ENG.parent)
        self.assertEqual(script, module)

    def test_write_updates_dotnet_versions_and_preserves_layout(self) -> None:
        contents = """<Project>\n    <PropertyGroup>\n        <Version>0.1.0-alpha.1</Version>\n        <PackageVersion>$(Version)</PackageVersion>\n        <AssemblyVersion>0.0.0.0</AssemblyVersion>\n        <FileVersion>0.1.0.1</FileVersion>\n    </PropertyGroup>\n</Project>\n"""
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "Version.props"
            path.write_text(contents, encoding="utf-8")
            requested = version_tool.SemanticVersion.parse("2.4.6-rc.1+sha.123")
            version_tool.write_version(path, requested)
            updated = path.read_text(encoding="utf-8")

        self.assertIn("<Version>2.4.6-rc.1+sha.123</Version>", updated)
        self.assertIn("<PackageVersion>$(Version)</PackageVersion>", updated)
        self.assertIn("<AssemblyVersion>2.0.0.0</AssemblyVersion>", updated)
        self.assertIn("<FileVersion>2.4.6.40001</FileVersion>", updated)
        self.assertEqual(contents.count("\n"), updated.count("\n"))

    def test_main_bumps_prerelease_without_changing_numeric_version(self) -> None:
        contents = """<Project>\n    <PropertyGroup>\n        <Version>0.1.0-alpha.1</Version>\n        <AssemblyVersion>0.0.0.0</AssemblyVersion>\n        <FileVersion>0.1.0.1</FileVersion>\n    </PropertyGroup>\n</Project>\n"""
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for relative_path in version_tool.COMPONENT_FILES.values():
                path = root / relative_path
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text(contents, encoding="utf-8")

            self.assertEqual(0, version_tool.main(["--repo", str(root), "bump", "coresim", "prerelease"]))
            updated = (root / version_tool.COMPONENT_FILES["coresim"]).read_text(encoding="utf-8")

        self.assertIn("<Version>0.1.0-alpha.2</Version>", updated)
        self.assertIn("<FileVersion>0.1.0.2</FileVersion>", updated)


class GitReleaseTests(unittest.TestCase):
    VERSION_FILE = """<Project>\n    <PropertyGroup>\n        <Version>0.1.0-alpha.1</Version>\n        <PackageVersion>$(Version)</PackageVersion>\n        <AssemblyVersion>0.0.0.0</AssemblyVersion>\n        <FileVersion>0.1.0.1</FileVersion>\n    </PropertyGroup>\n</Project>\n"""

    def create_repository(self, directory: str) -> Path:
        root = Path(directory)
        for relative_path in version_tool.COMPONENT_FILES.values():
            path = root / relative_path
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(self.VERSION_FILE, encoding="utf-8")
        subprocess.run(["git", "init", "--initial-branch=master"], cwd=root, check=True, capture_output=True)
        subprocess.run(["git", "config", "user.name", "Numos Tests"], cwd=root, check=True)
        subprocess.run(["git", "config", "user.email", "tests@example.invalid"], cwd=root, check=True)
        subprocess.run(["git", "add", "."], cwd=root, check=True)
        subprocess.run(["git", "commit", "--message", "Initial versions"], cwd=root, check=True, capture_output=True)
        return root

    def test_tag_creates_annotated_component_tag(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = self.create_repository(directory)
            tag = version_tool.create_tag(root, "coresim")
            tag_type = version_tool.run_git(root, "cat-file", "-t", tag).stdout.strip()

        self.assertEqual("coresim/v0.1.0-alpha.1", tag)
        self.assertEqual("tag", tag_type)

    def test_verify_rejects_dirty_repository(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = self.create_repository(directory)
            (root / "uncommitted.txt").write_text("dirty", encoding="utf-8")
            with self.assertRaisesRegex(version_tool.VersionError, "clean Git working tree"):
                version_tool.verify(root, "viewer")


if __name__ == "__main__":
    unittest.main()
