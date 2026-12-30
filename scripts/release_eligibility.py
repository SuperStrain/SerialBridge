#!/usr/bin/env python3
"""Check package inputs on main pushes and decide scheduled/manual releases."""
import datetime as dt
import json
import os
import re
import subprocess
import argparse
import sys
import urllib.error
import urllib.request
import xml.etree.ElementTree as ET

NOW = dt.datetime.now(dt.timezone.utc)

# Keep this list aligned with dotnet publish and the installer inputs. The
# solution, CI policy, release notes and standalone Skills are not shipped.
PACKAGE_INPUTS = {
    "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props",
    "global.json", "NuGet.Config",
    "installer/SerialBridge.iss", "installer/ChineseSimplified.isl",
    "scripts/generate_icon.ps1", "scripts/inject_icon.py",
    "src/SerialBridge.App/Assets/app.ico",
}
SOURCE_SUFFIXES = (".cs", ".csproj", ".xaml", ".resx", ".props", ".targets", ".manifest")


def git(*args):
    return subprocess.check_output(
        ["git", "-c", "core.quotePath=false", *args], text=True, encoding="utf-8"
    ).rstrip("\n")


def is_package_input(path):
    if path in PACKAGE_INPUTS:
        return True
    # generate_icon.ps1 rebuilds app-logo.png from app.ico before publishing.
    if path.startswith("src/SerialBridge.App/Assets/terminal/"):
        return not path.lower().endswith((".md", ".mdx", ".rst"))
    return path.startswith("src/") and path.lower().endswith(SOURCE_SUFFIXES)


def package_changes(base, head):
    if base == "0" * 40:  # Initial push, no previous tree.
        changed = git("ls-tree", "-r", "--name-only", head)
    else:
        # A move out of a shipped directory must count as a deletion, even
        # when the destination is outside the product (e.g. in tests/).
        changed = git("diff", "--no-renames", "--name-only", base, head, "--")
    return [path for path in changed.splitlines() if is_package_input(path)]


def write_output(**values):
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        for key, value in values.items():
            output.write(f"{key}={value}\n")


def api(url):
    token = os.environ["GITHUB_TOKEN"]
    request = urllib.request.Request(
        url,
        headers={"Authorization": f"Bearer {token}", "Accept": "application/vnd.github+json",
                 "X-GitHub-Api-Version": "2022-11-28", "User-Agent": "serialbridge-release"},
    )
    with urllib.request.urlopen(request, timeout=30) as response:
        return json.load(response)


def version_tuple(value):
    match = re.fullmatch(r"v?(\d+)\.(\d+)\.(\d+)", value)
    if not match:
        raise ValueError(f"Unsupported release version: {value}")
    return tuple(map(int, match.groups()))


def main(manual=False):
    write_output(eligible="false")
    repo = os.environ["GITHUB_REPOSITORY"]
    releases = []
    for page in range(1, 11):
        batch = api(f"https://api.github.com/repos/{repo}/releases?per_page=100&page={page}")
        releases.extend(r for r in batch if not r["draft"] and not r["prerelease"]
                        and re.fullmatch(r"v?\d+\.\d+\.\d+", r["tag_name"]))
        if len(batch) < 100:
            break
    else:
        raise RuntimeError("Too many releases to determine latest version safely")
    if not releases:
        raise RuntimeError("No stable semantic-version releases found")
    release = max(releases, key=lambda r: version_tuple(r["tag_name"]))
    tag = release["tag_name"]
    last = version_tuple(tag)
    published = dt.datetime.fromisoformat(release["published_at"].replace("Z", "+00:00"))
    age = NOW - published
    if not manual and age < dt.timedelta(days=4):
        print(f"Skip: {tag} released {age.days} days ago (<4 days).")
        return

    git("rev-parse", "--verify", f"refs/tags/{tag}^{{commit}}")
    if subprocess.run(["git", "merge-base", "--is-ancestor", tag, "HEAD"], check=False).returncode:
        raise RuntimeError(f"Release tag {tag} is not an ancestor of main; refusing release.")

    if not manual:
        # Evaluate the net change since the release, not just the last push.
        relevant = package_changes(tag, "HEAD")
        if not relevant:
            print(f"Skip: no application or installer changes since {tag}.")
            return

    current = version_tuple(ET.parse("src/SerialBridge.App/SerialBridge.App.csproj")
                            .getroot().findtext("./PropertyGroup/Version"))
    candidate = (last[0], last[1], last[2] + 1)
    next_version = max(candidate, current)
    version = ".".join(map(str, next_version))
    reason = "explicit manual release (schedule gates bypassed)" if manual else f"{len(relevant)} relevant changed files since {tag}"
    print(f"Eligible: {reason}; next version v{version}.")
    write_output(eligible="true", version=version, source_sha=git("rev-parse", "HEAD"))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--manual", action="store_true",
                      help="Explicit release: bypass the 4-day window and changed-file gate")
    mode.add_argument("--check-changes", nargs=2, metavar=("BASE", "HEAD"),
                      help="Check package inputs only, without selecting a release version")
    args = parser.parse_args()
    try:
        if args.check_changes:
            changes = package_changes(*args.check_changes)
            print(f"Changed application or installer inputs: {len(changes)}")
            write_output(package_changed="true" if changes else "false")
        else:
            main(manual=args.manual)
    except (ValueError, RuntimeError, urllib.error.HTTPError, subprocess.CalledProcessError) as exc:
        print(f"Release eligibility check failed: {exc}", file=sys.stderr)
        sys.exit(1)
