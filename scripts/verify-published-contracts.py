"""Verify a published public Contracts package without publisher credentials.

This is a read-only companion to publication. A not-yet-indexed accepted
upload is distinct from an invalid package. Rerun verification, not publish.
"""
import argparse
import hashlib
import json
import re
import subprocess
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

PACKAGE_ID = "Niobium.Invoicing.Contracts"
FEED = "https://api.nuget.org/v3-flatcontainer"
PACKAGE_NAME = PACKAGE_ID.lower()
OFFICIAL_HOSTS = {"api.nuget.org", "globalcdn.nuget.org"}
VERSION = re.compile(r"(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)", re.ASCII)
SHA = re.compile(r"[0-9a-f]{40}", re.ASCII)
MAX_PACKAGE = 32 * 1024 * 1024
MAX_EXPANDED = 64 * 1024 * 1024
MAX_MANIFEST = 256 * 1024
MAX_ENTRIES = 1024


class VerificationFailure(Exception):
    """A fixed, public-report-safe failure category."""

    def __init__(self, reason):
        super().__init__(reason)
        self.reason = reason


def check(condition, reason):
    if not condition:
        raise VerificationFailure(reason)


def parse_xml(content):
    check(len(content) <= MAX_MANIFEST and b"<!DOCTYPE" not in content.upper()
          and b"<!ENTITY" not in content.upper(), "invalid_manifest")
    try:
        root = ET.fromstring(content)
    except ET.ParseError:
        raise VerificationFailure("invalid_manifest") from None
    for element in root.iter():
        element.tag = element.tag.split("}")[-1]
    return root


def only_child(parent, tag):
    matches = parent.findall(tag)
    check(len(matches) == 1, "invalid_manifest")
    return matches[0]


def dependency_versions(entries, id_attr, version_attr):
    result = {}
    for entry in entries:
        key = entry.get(id_attr)
        value = entry.get(version_attr)
        check(key and value and key.casefold() not in result, "invalid_dependency_metadata")
        if value.startswith("[") and value.endswith(",)"):
            value = value[1:-2]
        check(VERSION.fullmatch(value), "invalid_dependency_metadata")
        result[key.casefold()] = value
    return result


def source_dependencies(project):
    root = parse_xml(project.read_bytes())
    framework = root.findall("./PropertyGroup/TargetFramework")
    check(len(framework) == 1 and framework[0].text == "net10.0"
          and not root.findall("./PropertyGroup/TargetFrameworks"),
          "unsupported_source_framework")
    groups = root.findall("ItemGroup")
    entries = []
    for group in groups:
        for entry in group.findall("PackageReference"):
            check(not group.get("Condition") and not entry.get("Condition")
                  and not list(entry), "unsupported_source_dependency")
            entries.append(entry)
    check(entries, "invalid_dependency_metadata")
    return dependency_versions(entries, "Include", "Version")


def official_url(url):
    parsed = urllib.parse.urlsplit(url)
    check(parsed.scheme == "https" and parsed.hostname in OFFICIAL_HOSTS
          and parsed.username is None and parsed.password is None
          and parsed.port in (None, 443), "unexpected_download_origin")


class OfficialRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        official_url(newurl)
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def fetch_package(url):
    official_url(url)
    try:
        opener = urllib.request.build_opener(OfficialRedirect())
        with opener.open(url, timeout=20) as response:
            official_url(response.geturl())
            check(response.status == 200, "download_http_failure")
            data = response.read(MAX_PACKAGE + 1)
            check(0 < len(data) <= MAX_PACKAGE, "invalid_package_size")
            return data
    except urllib.error.HTTPError as error:
        if error.code == 404:
            return None
        raise VerificationFailure("download_http_failure") from None
    except (OSError, urllib.error.URLError):
        raise VerificationFailure("download_transport_failure") from None


def wait_for_package(version, fetch=fetch_package, sleep=time.sleep, attempts=12):
    check(VERSION.fullmatch(version), "invalid_release_version")
    url = f"{FEED}/{PACKAGE_NAME}/{version}/{PACKAGE_NAME}.{version}.nupkg"
    for attempt in range(1, attempts + 1):
        result = fetch(url)
        if result is not None:
            check(0 < len(result) <= MAX_PACKAGE, "invalid_package_size")
            return result, attempt
        if attempt < attempts:
            print(f"Awaiting official NuGet indexing ({attempt}/{attempts})", flush=True)
            sleep(30)
    raise VerificationFailure("accepted_pending_indexing")


def inspect_archive(path, version, commit, expected):
    try:
        with zipfile.ZipFile(path) as archive:
            entries = archive.infolist()
            names = [entry.filename.casefold() for entry in entries]
            check(0 < len(entries) <= MAX_ENTRIES and len(set(names)) == len(names)
                  and sum(entry.file_size for entry in entries) <= MAX_EXPANDED,
                  "invalid_package_archive")
            check(archive.testzip() is None, "invalid_package_archive")
            manifests = [entry for entry in entries if entry.filename.lower().endswith(".nuspec")]
            check(len(manifests) == 1 and "/" not in manifests[0].filename
                  and manifests[0].file_size <= MAX_MANIFEST, "invalid_manifest")
            check(".signature.p7s" in names
                  and archive.getinfo(".signature.p7s").file_size > 0, "missing_signature")
            root = parse_xml(archive.read(manifests[0]))
    except (zipfile.BadZipFile, RuntimeError, OSError, KeyError, NotImplementedError):
        raise VerificationFailure("invalid_package_archive") from None
    check(root.tag == "package", "invalid_manifest")
    metadata = only_child(root, "metadata")
    check(only_child(metadata, "id").text == PACKAGE_ID, "package_identity_mismatch")
    check(only_child(metadata, "version").text == version, "package_version_mismatch")
    repository = only_child(metadata, "repository")
    check(repository.get("commit") == commit, "package_source_mismatch")
    dependencies = only_child(metadata, "dependencies")
    group = only_child(dependencies, "group")
    check(group.get("targetFramework") == "net10.0"
          and len(dependencies) == 1 and len(group) == len(group.findall("dependency")),
          "invalid_dependency_metadata")
    actual = dependency_versions(group.findall("dependency"), "id", "version")
    check(actual == expected, "dependency_floor_mismatch")
    return dict(sorted(actual.items()))


def verify_signature(path, run=subprocess.run):
    try:
        result = run(["dotnet", "nuget", "verify", "--all", str(path)],
                     capture_output=True, text=True, timeout=90, check=False)
    except (OSError, subprocess.TimeoutExpired):
        raise VerificationFailure("signature_verifier_unavailable") from None
    check(result.returncode == 0, "signature_verification_failed")


def verify(version, commit, project, fetch=fetch_package,
           sleep=time.sleep, signature=verify_signature):
    check(VERSION.fullmatch(version), "invalid_release_version")
    check(SHA.fullmatch(commit), "invalid_source_commit")
    expected = source_dependencies(project)
    data, attempt = wait_for_package(version, fetch, sleep)
    with tempfile.TemporaryDirectory(prefix="published-contracts-") as directory:
        path = Path(directory) / f"{PACKAGE_NAME}.{version}.nupkg"
        path.write_bytes(data)
        actual = inspect_archive(path, version, commit, expected)
        signature(path)
    return {
        "result": "verified", "package": PACKAGE_ID, "version": version,
        "sourceCommit": commit, "sha256": hashlib.sha256(data).hexdigest(),
        "dependencies": actual, "indexAttempts": attempt,
        "signatureVerified": True,
    }


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version", required=True)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--project", type=Path, required=True)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args(argv)
    try:
        report = verify(args.version, args.commit, args.project)
    except VerificationFailure as error:
        report = {"result": error.reason, "package": PACKAGE_ID}
    except OSError:
        report = {"result": "verification_io_failure", "package": PACKAGE_ID}
    args.report.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(report), flush=True)
    return 0 if report["result"] == "verified" else 1


if __name__ == "__main__":
    raise SystemExit(main())
