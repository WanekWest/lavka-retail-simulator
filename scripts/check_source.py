"""Structural/package checks only. This does not compile or execute any C# code."""
from __future__ import annotations

import hashlib
import json
from pathlib import Path
import re
import shutil
import sqlite3
import subprocess
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parent.parent
REPORT = ROOT / "docs/verification/ROOT_CHECKS.json"


def digest(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main() -> None:
    REPORT.write_text('{"status":"running"}\n', encoding="utf-8")
    solution = ET.parse(ROOT / "Lavka.slnx").getroot()
    projects = [ROOT / node.attrib["Path"] for node in solution.iter("Project")]
    assert len(projects) == 5 and len(set(projects)) == 5
    graph: dict[Path, list[Path]] = {}
    package_refs = []
    for project in projects:
        tree = ET.parse(project).getroot()
        targets = [(project.parent / node.attrib["Include"]).resolve()
                   for node in tree.iter("ProjectReference")]
        assert all(target in projects for target in targets), project
        graph[project] = targets
        for node in tree.iter("PackageReference"):
            package_refs.append({"project": project.name, **node.attrib})

    def walk(node: Path, stack: set[Path]) -> None:
        assert node not in stack, "Project reference cycle"
        for dependency in graph[node]:
            walk(dependency, stack | {node})

    for project in projects:
        walk(project, set())
    for name in ["Directory.Build.props", "NuGet.Config"]:
        ET.parse(ROOT / name)
    global_json = json.loads((ROOT / "global.json").read_text(encoding="utf-8"))
    assert global_json["sdk"]["version"].startswith("10.")
    assert global_json["test"]["runner"] == "Microsoft.Testing.Platform"

    config_hash = digest(ROOT / "src/Lavka.Server/Data/economy.json")
    assert config_hash == digest(ROOT / "docs/config/economy.json")
    art = json.loads((ROOT / "docs/art/runtime-manifest.json").read_text(encoding="utf-8"))
    for asset in art:
        assert digest(ROOT / "src/Lavka.Client/wwwroot/art" / asset["file"]) == asset["sha256"]

    broken = []
    checked_links = 0
    for doc in ROOT.rglob("*.md"):
        if any(part in {"artifacts", "bin", "obj", ".git"} for part in doc.relative_to(ROOT).parts):
            continue
        for href in re.findall(r'!?\[[^\]]*\]\(([^\s)]+)(?:\s+"[^"]*")?\)', doc.read_text(encoding="utf-8")):
            if href.startswith(("http:", "https:", "mailto:", "#", "sandbox:")):
                continue
            target = href.split("#", 1)[0]
            if not target:
                continue
            checked_links += 1
            if not (doc.parent / target).resolve().exists():
                broken.append({"document": str(doc.relative_to(ROOT)), "target": href})

    migration_files = ["src/Lavka.Server/Persistence/GameDatabase.cs", "src/Lavka.Server/Persistence/FullSchema.cs"]
    migrations = []
    for migration_file in migration_files:
        migration = (ROOT / migration_file).read_text(encoding="utf-8")
        sql = re.search(r'\b(?:migration|m)\.Sql\("""\s*(.*?)\s*"""\);', migration, re.S)
        assert sql is not None, f"Migration SQL not found: {migration_file}"
        migrations.append(sql.group(1))
    with sqlite3.connect(":memory:") as connection:
        for migration_sql in migrations:
            connection.executescript(migration_sql)
        tables = [row[0] for row in connection.execute("SELECT name FROM sqlite_master WHERE type='table' ORDER BY name")]
        indexes = [row[0] for row in connection.execute("SELECT name FROM sqlite_master WHERE type='index' AND name LIKE 'IX_%' ORDER BY name")]
        integrity = connection.execute("PRAGMA integrity_check").fetchone()[0]
        fk_violations = connection.execute("PRAGMA foreign_key_check").fetchall()
    assert tables == ["AdminReceipts", "BackupCatalog", "GameSettings", "History", "Ledger", "Receipts", "Saves", "ScenarioRuns"]
    assert len(indexes) == 5 and integrity == "ok" and not fk_violations

    inventory = {}
    for test in sorted((ROOT / "tests").rglob("*.cs")):
        if any(part in {"bin", "obj"} for part in test.relative_to(ROOT).parts):
            continue
        source = test.read_text(encoding="utf-8")
        facts = len(re.findall(r"\[Fact\]", source))
        theories = len(re.findall(r"\[Theory\]", source))
        inline_rows = len(re.findall(r"\[InlineData\(", source))
        inventory[str(test.relative_to(ROOT))] = {
            "facts": facts, "theory_methods": theories, "inline_rows": inline_rows,
            "declared_cases": facts + inline_rows, "executed_by_this_script": False,
        }

    syntax_checks = {}
    if shutil.which("bash"):
        syntax_checks["bash"] = {}
        for script in ("scripts/start.sh", "scripts/verify.sh", "packaging/run-game.sh"):
            result = subprocess.run(["bash", "-n", script],
                                    cwd=ROOT, capture_output=True, text=True)
            syntax_checks["bash"][script] = {"exit_code": result.returncode, "stderr": result.stderr}
            assert result.returncode == 0, script
    if shutil.which("node"):
        js = (ROOT / "src/Lavka.Client/wwwroot/presence.js").read_text(encoding="utf-8")
        result = subprocess.run(["node", "--input-type=module", "--check"], input=js,
                                cwd=ROOT, capture_output=True, text=True)
        syntax_checks["presence_js"] = {"exit_code": result.returncode, "stderr": result.stderr}
        assert result.returncode == 0

    secret_patterns = [r"sk-(?:proj-)?[A-Za-z0-9_-]{20,}", r"gh[pousr]_[A-Za-z0-9]{20,}",
                       r"-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----"]
    possible_secrets = []
    for file in ROOT.rglob("*"):
        if not file.is_file() or file.suffix.lower() not in {".cs", ".razor", ".js", ".json", ".md", ".ps1", ".sh", ".cmd", ".xml", ".config", ".csproj", ".props"}:
            continue
        if any(part in {"artifacts", "bin", "obj", ".git"} for part in file.relative_to(ROOT).parts):
            continue
        source = file.read_text(encoding="utf-8")
        if any(re.search(pattern, source) for pattern in secret_patterns):
            possible_secrets.append(str(file.relative_to(ROOT)))

    report = {
        "scope": "Structural/package checks performed by this script only; executable results are separate in RUNTIME_RESULTS.json",
        "runtime_evidence": "docs/verification/RUNTIME_RESULTS.json",
        "solution_projects": len(projects), "project_graph_acyclic": True,
        "economy_sha256": config_hash, "runtime_art_hashes_match": True,
        "local_markdown_links_checked": checked_links, "broken_local_links": broken,
        "sqlite_raw_migration": {"engine_version": sqlite3.sqlite_version, "migration_files": migration_files,
                                 "tables": tables, "indexes": indexes, "integrity_check": integrity,
                                 "foreign_key_violations": fk_violations,
                                 "executed_through_ef": False},
        "syntax_checks": syntax_checks, "test_inventory": inventory,
        "possible_secret_files": possible_secrets,
        "direct_package_references": package_refs,
        "dotnet_in_path": shutil.which("dotnet") is not None,
        "csharp_compilation_executed_by_this_script": False, "xunit_executed_by_this_script": False,
        "browser_acceptance_executed_by_this_script": False,
        "status": "pass_with_explicit_scope" if not broken and not possible_secrets else "needs_correction",
    }
    REPORT.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(report, ensure_ascii=False, indent=2))
    assert not broken, "Broken local documentation links"
    assert not possible_secrets, "Review possible secret matches"


if __name__ == "__main__":
    main()
