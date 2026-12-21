"""Run protocol checks with isolated, revision-pinned public implementations."""
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
ALTERNATE = "demo/interop/alternate"
PEERS = (
    ("sdk-node", "5bcaa8429226ae1cef1fa771681aff0fcab6a15e", "sdks/node", "."),
    ("sdk-dotnet", "2115861bd86d94016bd2fbf3e883b17d6aa8f282", "sdks/dotnet", "src", "tests",
     "Directory.Build.props", "global.json"),
    ("world", "083d2eb6f7dee960c07e5d52a2a4cf5ec93de5de", ".", ALTERNATE),
)


def checkout(work, name, revision, prefix, *paths):
    mirror = os.environ.get("OHPP_REPOS")
    source = Path(mirror).resolve() / name if mirror else f"https://github.com/ohpp-org/{name}.git"
    repo = work / name
    subprocess.run(["git", "init", "-q", "--bare", repo], check=True)
    git = ["git", "--no-replace-objects", "-C", repo]
    subprocess.run([*git, "fetch", "-q", "--no-tags", "--depth=1", source, revision], check=True)
    actual = subprocess.check_output([*git, "rev-parse", "--verify", "FETCH_HEAD^{commit}"], text=True)
    if actual.strip() != revision:
        raise ValueError(f"Expected {name} at {revision}, got {actual.strip()}")
    target = work / prefix
    target.mkdir(parents=True, exist_ok=True)
    subprocess.run(["git", "--no-replace-objects", "-C", target, f"--git-dir={repo}", "--work-tree=.", "checkout", revision, "--", *paths], check=True)


def check(work):
    for peer in PEERS:
        checkout(work, *peer)
    # Keep both readers on the protocol checkout's examples, including the .NET ancestor lookup.
    (work / "docs").symlink_to(ROOT / "docs", target_is_directory=True)
    suite = work / "conformance"
    suite.mkdir()
    for pattern in ("*.mjs", "package*.json"):
        for file in (ROOT / "conformance").glob(pattern):
            shutil.copyfile(file, suite / file.name)

    def run(*args, cwd=work, **options):
        return subprocess.run(args, cwd=cwd, check=True, **options)

    node = work / "sdks/node"
    for package in (node, suite):
        run("npm", "ci", "--ignore-scripts", "--no-fund", "--no-audit", cwd=package)
    run("npm", "run", "build", cwd=node)
    tests = sorted(suite.glob("*.test.mjs"))
    if not tests:
        raise ValueError("Missing conformance tests")
    tap = work / "tests.tap"
    try:
        with tap.open("w") as output:
            run("node", "--test", "--test-reporter=tap", *tests, stdout=output)
    finally:
        report = tap.read_text()
        print(report, flush=True)
    for key, count in (("pass", "[1-9][0-9]*"), ("skipped", "0"), ("todo", "0")):
        if not re.search(f"^# {key} {count}$", report, re.MULTILINE):
            raise ValueError("Expected passing Node tests without skips or TODOs")

    run("node", "conformance/check.mjs", "docs/04-specification/examples/conformance.json")
    capture = work / "replies.json"
    if os.environ.get("BUNDLE"):
        shutil.copyfile(os.environ["BUNDLE"], capture)
    else:
        with capture.open("wb") as output:
            run("node", f"{ALTERNATE}/conformance.mjs", stdout=output)
    run("node", "conformance/check.mjs", capture)
    run("dotnet", "test", "tests/OHPP.Sdk.Tests.Unit/OHPP.Sdk.Tests.Unit.csproj",
        "--filter", "FullyQualifiedName~ConformanceBundleTests",
        "--logger", "trx;LogFileName=results.trx", "--results-directory", work,
        "--", "RunConfiguration.TreatNoTestsAsError=true", cwd=work / "sdks/dotnet",
        env={**os.environ, "OHPP_CONFORMANCE_BUNDLE": str(capture)})
    counters = ET.parse(work / "results.trx").find(".//{*}Counters")
    if counters is None or int(counters.attrib["executed"]) < 1 or counters.get("notExecuted") != "0":
        raise ValueError("Expected a nonempty .NET test run without skips")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(dir=ROOT / "tools") as directory:
        check(Path(directory))
