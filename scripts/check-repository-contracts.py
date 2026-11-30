#!/usr/bin/env python3
"""Check documentation links and repository script contracts without network access.

Run from any directory:
    python3 scripts/check-repository-contracts.py

The reproducibility check runs a copy of the shell script in a temporary tree with a fake
``dotnet`` on PATH. Invalid arguments must fail before that marker is ever called.
"""

from __future__ import annotations

import ast
import os
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path
from urllib.parse import unquote, urlsplit

ROOT = Path(__file__).resolve().parents[1]
DOCS = ROOT / "docs"
SCRIPTS = ROOT / "scripts"
FIXTURES = ROOT / "tests" / "LexiSharp.Onnx.Tests" / "fixtures"
GITHUB_REPOSITORY = "manuc66/LexiSharp"

# Inline Markdown links and images. Reference-style links are not used by the affected pages.
INLINE_LINK = re.compile(
    r"!?\[[^\]]*\]\(\s*(<[^>]+>|[^)\s]+)(?:\s+[\"'][^\"']*[\"'])?\s*\)"
)
FENCED_CODE = re.compile(r"(?ms)^[ \t]*(```|~~~)[^\n]*\n.*?^[ \t]*\1[ \t]*$")


def check_documentation_links() -> tuple[int, list[str]]:
    errors: list[str] = []
    checked = 0
    docs_root = DOCS.resolve()

    for page in sorted(DOCS.rglob("*.md")):
        text = FENCED_CODE.sub("", page.read_text(encoding="utf-8"))
        relative_page = page.relative_to(ROOT)

        for match in INLINE_LINK.finditer(text):
            destination = match.group(1)
            if destination.startswith("<") and destination.endswith(">"):
                destination = destination[1:-1]

            parsed = urlsplit(destination)
            checked += 1

            if parsed.scheme or parsed.netloc or destination.startswith(("#", "/")):
                prefix = f"/{GITHUB_REPOSITORY}/blob/main/"
                if parsed.scheme == "https" and parsed.netloc == "github.com" and parsed.path.startswith(prefix):
                    repository_path = unquote(parsed.path[len(prefix) :])
                    target = ROOT / repository_path
                    if not target.is_file():
                        errors.append(
                            f"{relative_page}: GitHub link target does not exist: {repository_path}"
                        )
                continue

            if not parsed.path:
                continue

            target = (page.parent / unquote(parsed.path)).resolve()
            if not target.is_relative_to(docs_root):
                errors.append(
                    f"{relative_page}: relative link escapes the published docs site: {destination}"
                )
            elif not target.exists():
                errors.append(
                    f"{relative_page}: relative link target does not exist: {destination}"
                )

    return checked, errors


def check_python_scripts() -> tuple[int, list[str]]:
    errors: list[str] = []
    paths = sorted(SCRIPTS.glob("*.py"))

    for path in paths:
        try:
            ast.parse(path.read_text(encoding="utf-8"), filename=str(path))
        except SyntaxError as error:
            errors.append(f"{path.relative_to(ROOT)}: {error}")

    generators = {
        "generate-calibration-fixture.py": ("sklearn", 1),
        "generate-classification-stats-fixtures.py": ("scipy", 2),
    }
    for filename, (module, expected_count) in generators.items():
        path = SCRIPTS / filename
        tree = ast.parse(path.read_text(encoding="utf-8"), filename=str(path))
        versions = [
            value
            for node in ast.walk(tree)
            if isinstance(node, ast.Dict)
            for key, value in zip(node.keys, node.values, strict=True)
            if isinstance(key, ast.Constant) and key.value == "version"
        ]

        if len(versions) != expected_count:
            errors.append(
                f"{path.relative_to(ROOT)}: expected {expected_count} fixture version field(s)"
            )
            continue

        for value in versions:
            is_imported_version = (
                isinstance(value, ast.Attribute)
                and value.attr == "__version__"
                and isinstance(value.value, ast.Name)
                and value.value.id == module
            )
            if not is_imported_version:
                errors.append(
                    f"{path.relative_to(ROOT)}: fixture version must use {module}.__version__"
                )

    return len(paths), errors


def check_shell_scripts(bash: str) -> tuple[int, list[str]]:
    errors: list[str] = []
    paths = sorted(SCRIPTS.glob("*.sh")) + sorted(FIXTURES.glob("fetch-*.sh"))

    for path in paths:
        result = subprocess.run(
            [bash, "-n", str(path)],
            capture_output=True,
            text=True,
            check=False,
        )
        if result.returncode != 0:
            errors.append(
                f"{path.relative_to(ROOT)}: bash -n failed: {result.stderr.strip()}"
            )

    return len(paths), errors


def check_reproducibility_arguments(bash: str) -> tuple[int, list[str]]:
    errors: list[str] = []
    checked = 0
    invalid_values = ["0", "1", "-1", "abc", "1.5", "", "+2", "2x", "00", "01"]

    with tempfile.TemporaryDirectory(prefix="lexisharp-contracts-") as temporary:
        temporary_root = Path(temporary)
        script_directory = temporary_root / "scripts"
        script_directory.mkdir()
        script = script_directory / "reproducibility.sh"
        shutil.copy2(SCRIPTS / "reproducibility.sh", script)

        fake_bin = temporary_root / "bin"
        fake_bin.mkdir()
        marker = temporary_root / "dotnet-called"
        dotnet = fake_bin / "dotnet"
        dotnet.write_text(
            "#!/usr/bin/env bash\n"
            "printf '%s\\n' \"$*\" >> \"$DOTNET_MARKER\"\n"
            "exit 1\n",
            encoding="utf-8",
        )
        dotnet.chmod(0o755)

        environment = os.environ.copy()
        environment["PATH"] = f"{fake_bin}{os.pathsep}{environment.get('PATH', '')}"
        environment["DOTNET_MARKER"] = str(marker)

        cases = [("missing", ["--repeats"])] + [
            (repr(value), ["--repeats", value]) for value in invalid_values
        ]
        for label, arguments in cases:
            checked += 1
            marker.unlink(missing_ok=True)
            result = subprocess.run(
                [bash, str(script), *arguments],
                cwd=temporary_root,
                env=environment,
                capture_output=True,
                text=True,
                timeout=15,
                check=False,
            )
            if result.returncode != 2 or "integer >= 2" not in result.stderr:
                errors.append(
                    f"--repeats {label}: expected exit 2 and a clear error, "
                    f"got exit {result.returncode}: {result.stderr.strip()}"
                )
            if marker.exists():
                errors.append(f"--repeats {label}: invalid input reached dotnet")

        for value in ["2", "02", "10"]:
            checked += 1
            marker.unlink(missing_ok=True)
            result = subprocess.run(
                [bash, str(script), "--repeats", value, "--help"],
                cwd=temporary_root,
                env=environment,
                capture_output=True,
                text=True,
                timeout=15,
                check=False,
            )
            if result.returncode != 0:
                errors.append(
                    f"--repeats {value}: valid integer was rejected: {result.stderr.strip()}"
                )
            if marker.exists():
                errors.append(f"--repeats {value}: --help reached dotnet")

    return checked, errors


def main() -> int:
    errors: list[str] = []
    links, link_errors = check_documentation_links()
    errors.extend(link_errors)
    python_scripts, python_errors = check_python_scripts()
    errors.extend(python_errors)

    bash = shutil.which("bash")
    if bash is None:
        errors.append("bash is required for the shell script checks")
        shell_scripts = 0
        repeat_cases = 0
    else:
        shell_scripts, shell_errors = check_shell_scripts(bash)
        errors.extend(shell_errors)
        repeat_cases, repeat_errors = check_reproducibility_arguments(bash)
        errors.extend(repeat_errors)

    if errors:
        print("Repository contract checks failed:", file=sys.stderr)
        for error in errors:
            print(f"  - {error}", file=sys.stderr)
        return 1

    print(
        "OK: "
        f"{links} documentation links, "
        f"{python_scripts} Python scripts, "
        f"{shell_scripts} shell scripts, "
        f"{repeat_cases} --repeats cases"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
