#!/usr/bin/env python3
"""Define Numos package families, dependencies, projects, and version sources."""

from __future__ import annotations

import argparse
import re
from pathlib import Path

PACKAGE_DEPENDENCIES = {
    "Numos.Maths": (),
    "Numos.Collections": ("Numos.Maths",),
    "Numos.CoreSim": ("Numos.Maths", "Numos.Collections"),
    "Numos.API": ("Numos.CoreSim",),
    "Numos.API.Dangerous": ("Numos.API",),
    "Numos.Solvers": ("Numos.API",),
    "Numos.Serialization": ("Numos.API",),
    "Numos.Serialization.FileSystem": ("Numos.Serialization",),
    "Numos.Testing": ("Numos.API", "Numos.Serialization"),
    "Numos.SimDrawer": ("Numos.CoreSim",),
    "Numos.Workbench": (
        "Numos.API",
        "Numos.Solvers",
        "Numos.SimDrawer",
        "Numos.Serialization",
        "Numos.Serialization.FileSystem",
    ),
    "Numos.Viewer": ("Numos.API", "Numos.SimDrawer", "Numos.Serialization", "Numos.Serialization.FileSystem",
                     "Numos.Workbench"),
}
# Analyzer projects packed into a package under analyzers/dotnet/cs instead of being published on their own.
PACKAGE_ANALYZERS = {
    "Numos.API": ("Numos.API.Generators",),
}
PACKAGE_VERSION_FILES = {
    "Numos.Maths": Path("src/Numos.CoreSim/Version.props"),
    "Numos.Collections": Path("src/Numos.CoreSim/Version.props"),
    "Numos.CoreSim": Path("src/Numos.CoreSim/Version.props"),
    "Numos.API": Path("src/Numos.CoreSim/Version.props"),
    "Numos.API.Dangerous": Path("src/Numos.CoreSim/Version.props"),
    "Numos.Solvers": Path("src/Numos.CoreSim/Version.props"),
    "Numos.Serialization": Path("src/Numos.CoreSim/Version.props"),
    "Numos.Serialization.FileSystem": Path("src/Numos.CoreSim/Version.props"),
    "Numos.Testing": Path("src/Numos.CoreSim/Version.props"),
    "Numos.SimDrawer": Path("src/Numos.Viewer/Version.props"),
    "Numos.Workbench": Path("src/Numos.Viewer/Version.props"),
    "Numos.Viewer": Path("src/Numos.Viewer/Version.props"),
}
PACKAGE_FAMILIES = {
    "coresim": (
        "Numos.Maths",
        "Numos.Collections",
        "Numos.CoreSim",
        "Numos.API",
        "Numos.API.Dangerous",
        "Numos.Solvers",
        "Numos.Serialization",
        "Numos.Serialization.FileSystem",
        "Numos.Testing",
    ),
    "viewer": (
        "Numos.SimDrawer",
        "Numos.Workbench",
        "Numos.Viewer",
    ),
}


def package_ids(family: str) -> tuple[str, ...]:
    if family == "all":
        return tuple(PACKAGE_DEPENDENCIES)
    return PACKAGE_FAMILIES[family]


def project_file(package_id: str) -> Path:
    return Path("src") / package_id / f"{package_id}.csproj"


def carries_analyzers(package_id: str) -> bool:
    """Return whether the package or anything it depends on ships analyzers to consumers."""
    return package_id in PACKAGE_ANALYZERS or any(
        carries_analyzers(dependency) for dependency in PACKAGE_DEPENDENCIES.get(package_id, ())
    )


def package_version(root: Path, package_id: str) -> str:
    relative_path = PACKAGE_VERSION_FILES[package_id]
    text = (root / relative_path).read_text(encoding="utf-8-sig")
    match = re.search(r"<Version>([^<]+)</Version>", text)
    if match is None:
        raise ValueError(f"missing Version in {relative_path}")
    return match.group(1)


def package_file_name(root: Path, package_id: str, suffix: str = "nupkg") -> str:
    normalized_version = package_version(root, package_id).partition("+")[0]
    return f"{package_id}.{normalized_version}.{suffix}"


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("family", choices=("all", *PACKAGE_FAMILIES))
    args = parser.parse_args()
    for package_id in package_ids(args.family):
        print(package_id)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
