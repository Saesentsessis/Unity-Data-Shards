#!/usr/bin/env python3
"""Puts a Unity test project into one cell of the CI test matrix.

    configure_test_project.py <project> [--defines "A;B"] [--unitask <version>] [--newtonsoft <version>]
                              [--group <name>] [--samples "A;B"]

--defines  Scripting define symbols for the build target group, replacing whatever the project has
           for it. Empty (the default) removes them all.
--group    Build target group whose symbols are set, as ProjectSettings.asset names it. Standalone
           (the default) is what the Editor and desktop players on CI compile with; a run on a
           phone needs Android.
--unitask  Adds com.cysharp.unitask at that version to Packages/manifest.json, which switches the
           package to its UniTask backend. Omitted or empty: the manifest's dependencies are left
           as they are, so the package runs on its System.Threading.Tasks backend.
--newtonsoft
           Adds com.unity.nuget.newtonsoft-json at that version to Packages/manifest.json, which
           compiles the Newtonsoft integration and its tests. Omitted or empty: it stays out, so
           the run also proves the package builds and passes without it.

--samples  Copies each named sample from the package's Samples~ folder (the package is found through
           its file: path in Packages/manifest.json) into Assets/Samples/<name>, as importing it in the
           Package Manager would, so the sample and its tests compile and run. A sample that needs a
           package listed in SAMPLE_PACKAGES gets it added too (with its OpenUPM scope); samples needing
           anything else (loose DLLs) don't belong here.

ProjectSettings/ProjectSettings.asset and Packages/manifest.json are written; both are tracked, so
`git checkout -- <the two files>` undoes that. Imported samples land in Assets/Samples, which is not
tracked: delete it to undo them.
"""
import argparse
import io
import json
import os
import re
import shutil
import sys

UNITASK = "com.cysharp.unitask"
NEWTONSOFT = "com.unity.nuget.newtonsoft-json"

# Packages a sample needs before it compiles: (package, version, OpenUPM scope).
SAMPLE_PACKAGES = {
    "Autosave": [("com.saesentsessis.unity-collections-specialized", "0.4.0", "com.saesentsessis")],
}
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


def add_dependency(project, package, version, needs_scope):
    """needs_scope: the package comes from a scoped registry (OpenUPM), not from Unity's own."""
    path = os.path.join(project, "Packages", "manifest.json")
    text = read(path)

    # Unity's own manifests carry trailing commas, which the json module rejects; they are valid
    # for Unity, so they are tolerated here rather than "fixed" in the tracked file.
    manifest = json.loads(re.sub(r",(\s*[}\]])", r"\1", text))

    if package in manifest.get("dependencies", {}):
        sys.exit(f"error: {path} already depends on {package}; the matrix expects to add it itself")

    if needs_scope:
        scoped = any(package.startswith(scope)
                     for registry in manifest.get("scopedRegistries", [])
                     for scope in registry.get("scopes", []))
        if not scoped:
            sys.exit(f"error: {path} has no scoped registry covering {package}")

    # A textual insert, so the rest of the file keeps its formatting.
    updated, count = re.subn(r'("dependencies"\s*:\s*\{)', rf'\1\n    "{package}": "{version}",', text, count=1)
    if count != 1:
        sys.exit(f"error: no dependencies block in {path}")

    write(path, updated)


def add_openupm_scope(project, scope):
    """Adds scope to the OpenUPM registry's scopes, unless a scope there already covers it."""
    path = os.path.join(project, "Packages", "manifest.json")
    text = read(path)
    manifest = json.loads(re.sub(r",(\s*[}\]])", r"\1", text))

    registries = [registry for registry in manifest.get("scopedRegistries", [])
                  if "package.openupm.com" in registry.get("url", "")]
    if not registries:
        sys.exit(f"error: {path} has no OpenUPM scoped registry to add {scope} to")

    if any(scope.startswith(existing) for existing in registries[0].get("scopes", [])):
        return

    # A textual insert after the OpenUPM registry's "scopes": [ , so the rest of the file keeps its formatting.
    registry_at = text.index("package.openupm.com")
    bracket = text.index("[", text.index('"scopes"', registry_at)) + 1
    write(path, text[:bracket] + f'\n        "{scope}",' + text[bracket:])


def import_samples(project, names):
    manifest = read(os.path.join(project, "Packages", "manifest.json"))
    match = re.search(r'"com\.saesentsessis\.unity-data-shards"\s*:\s*"file:([^"]+)"', manifest)
    if match is None:
        sys.exit("error: the manifest doesn't reference the package by a file: path, so its samples can't be found")

    package = os.path.normpath(os.path.join(project, "Packages", match.group(1)))
    target = os.path.join(project, "Assets", "Samples")

    for name in names:
        source = os.path.join(package, "Samples~", name)
        if not os.path.isdir(source):
            sys.exit(f"error: no sample '{name}' in {os.path.join(package, 'Samples~')}")

        destination = os.path.join(target, name)
        shutil.rmtree(destination, ignore_errors=True)
        shutil.copytree(source, destination)

        if os.path.isfile(source + ".meta"):
            shutil.copyfile(source + ".meta", destination + ".meta")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("project")
    parser.add_argument("--defines", default="")
    parser.add_argument("--unitask", default="")
    parser.add_argument("--newtonsoft", default="")
    parser.add_argument("--group", default="Standalone")
    parser.add_argument("--samples", default="")
    arguments = parser.parse_args()

    defines = ";".join(part.strip() for part in arguments.defines.split(";") if part.strip())
    unitask = arguments.unitask.strip()
    newtonsoft = arguments.newtonsoft.strip()

    set_defines(arguments.project, defines, arguments.group)
    if unitask:
        add_dependency(arguments.project, UNITASK, unitask, needs_scope=True)
    if newtonsoft:
        add_dependency(arguments.project, NEWTONSOFT, newtonsoft, needs_scope=False)

    samples = [part.strip() for part in arguments.samples.split(";") if part.strip()]
    for sample in samples:
        for package, version, scope in SAMPLE_PACKAGES.get(sample, []):
            add_openupm_scope(arguments.project, scope)
            add_dependency(arguments.project, package, version, needs_scope=True)

    if samples:
        import_samples(arguments.project, samples)

    print(f"{arguments.project}: {arguments.group} defines [{defines or 'none'}], "
          f"backend {'UniTask ' + unitask if unitask else 'System.Threading.Tasks'}, "
          f"Newtonsoft {newtonsoft or 'none'}, samples [{', '.join(samples) or 'none'}]")


if __name__ == "__main__":
    main()
