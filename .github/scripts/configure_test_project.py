#!/usr/bin/env python3
"""Puts a Unity test project into one cell of the CI test matrix.

    configure_test_project.py <project> [--defines "A;B"] [--unitask <version>] [--group <name>]

--defines  Scripting define symbols for the build target group, replacing whatever the project has
           for it. Empty (the default) removes them all.
--group    Build target group whose symbols are set, as ProjectSettings.asset names it. Standalone
           (the default) is what the Editor and desktop players on CI compile with; a run on a
           phone needs Android.
--unitask  Adds com.cysharp.unitask at that version to Packages/manifest.json, which switches the
           package to its UniTask backend. Omitted or empty: the manifest's dependencies are left
           as they are, so the package runs on its System.Threading.Tasks backend.

Only ProjectSettings/ProjectSettings.asset and Packages/manifest.json are written. Both are tracked,
so `git checkout -- <the two files>` undoes everything this script does.
"""
import argparse
import io
import json
import os
import re
import sys

UNITASK = "com.cysharp.unitask"
DEFINES_BLOCK = re.compile(r"^  scriptingDefineSymbols:(?: \{\})?[ \t]*\r?\n((?:    [^\r\n]*\r?\n)*)", re.MULTILINE)


def read(path):
    with io.open(path, encoding="utf-8", newline="") as file:
        return file.read()


def write(path, text):
    with io.open(path, "w", encoding="utf-8", newline="") as file:
        file.write(text)


def set_defines(project, defines, group):
    path = os.path.join(project, "ProjectSettings", "ProjectSettings.asset")
    text = read(path)
    newline = "\r\n" if "\r\n" in text else "\n"

    match = DEFINES_BLOCK.search(text)
    if match is None:
        sys.exit(f"error: no scriptingDefineSymbols entry in {path}")

    # Keep every other build target group's symbols; only the requested group is this run's business.
    kept = [line for line in match.group(1).splitlines() if not line.startswith(f"    {group}:")]
    if defines:
        kept.insert(0, f"    {group}: {defines}")

    if kept:
        block = "  scriptingDefineSymbols:" + newline + "".join(line + newline for line in kept)
    else:
        block = "  scriptingDefineSymbols: {}" + newline

    write(path, text[:match.start()] + block + text[match.end():])


def set_unitask(project, version):
    path = os.path.join(project, "Packages", "manifest.json")
    text = read(path)

    # Unity's own manifests carry trailing commas, which the json module rejects; they are valid
    # for Unity, so they are tolerated here rather than "fixed" in the tracked file.
    manifest = json.loads(re.sub(r",(\s*[}\]])", r"\1", text))

    if UNITASK in manifest.get("dependencies", {}):
        sys.exit(f"error: {path} already depends on {UNITASK}; the matrix expects to add it itself")

    scoped = any(UNITASK.startswith(scope)
                 for registry in manifest.get("scopedRegistries", [])
                 for scope in registry.get("scopes", []))
    if not scoped:
        sys.exit(f"error: {path} has no scoped registry covering {UNITASK}")

    # A textual insert, so the rest of the file keeps its formatting.
    updated, count = re.subn(r'("dependencies"\s*:\s*\{)', rf'\1\n    "{UNITASK}": "{version}",', text, count=1)
    if count != 1:
        sys.exit(f"error: no dependencies block in {path}")

    write(path, updated)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("project")
    parser.add_argument("--defines", default="")
    parser.add_argument("--unitask", default="")
    parser.add_argument("--group", default="Standalone")
    arguments = parser.parse_args()

    defines = ";".join(part.strip() for part in arguments.defines.split(";") if part.strip())
    unitask = arguments.unitask.strip()

    set_defines(arguments.project, defines, arguments.group)
    if unitask:
        set_unitask(arguments.project, unitask)

    print(f"{arguments.project}: {arguments.group} defines [{defines or 'none'}], "
          f"backend {'UniTask ' + unitask if unitask else 'System.Threading.Tasks'}")


if __name__ == "__main__":
    main()
