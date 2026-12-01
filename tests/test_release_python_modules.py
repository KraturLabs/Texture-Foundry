import ast
import json
from pathlib import Path


PROJECT_ROOT = Path(__file__).resolve().parents[1]
PACKAGE_ROOT = PROJECT_ROOT / "src" / "ffxi_texture_lab"
MANIFEST_PATH = PROJECT_ROOT / "config" / "release_python_modules.json"


def _local_dependencies(path: Path, available_modules: set[str]) -> set[str]:
    tree = ast.parse(path.read_text(encoding="utf-8-sig"))
    dependencies: set[str] = set()
    for node in ast.walk(tree):
        if isinstance(node, ast.ImportFrom) and node.level == 1 and node.module:
            module = node.module.split(".", 1)[0]
            if module in available_modules:
                dependencies.add(module)
        elif isinstance(node, ast.Import):
            for alias in node.names:
                prefix = "ffxi_texture_lab."
                if alias.name.startswith(prefix):
                    module = alias.name[len(prefix) :].split(".", 1)[0]
                    if module in available_modules:
                        dependencies.add(module)
    return dependencies


def test_release_python_manifest_matches_supported_import_closure() -> None:
    manifest = json.loads(MANIFEST_PATH.read_text(encoding="utf-8"))
    assert manifest["schemaVersion"] == 1

    source_paths = {path.stem: path for path in PACKAGE_ROOT.glob("*.py")}
    entry_modules = set(manifest["entryModules"])
    assert entry_modules <= source_paths.keys()

    graph = {
        name: _local_dependencies(path, set(source_paths))
        for name, path in source_paths.items()
    }
    closure: set[str] = set()
    pending = list(entry_modules)
    while pending:
        module = pending.pop()
        if module in closure:
            continue
        closure.add(module)
        pending.extend(graph[module])

    packaged_modules = {Path(name).stem for name in manifest["modules"]}
    assert packaged_modules == closure
    assert len(manifest["modules"]) == len(packaged_modules)
