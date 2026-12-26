import importlib.util
import io
import json
import tempfile
import unittest
import zipfile
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock

spec = importlib.util.spec_from_file_location(
    "published_contracts", Path(__file__).with_name("verify-published-contracts.py"))
sut = importlib.util.module_from_spec(spec)
spec.loader.exec_module(sut)

VERSION = "2.0.133"
COMMIT = "a" * 40
PROJECT = """<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
<ItemGroup><PackageReference Include="Niobium.Profile" Version="5.0.142" /></ItemGroup>
</Project>"""
MANIFEST = f"""<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
<metadata><id>Niobium.Invoicing.Contracts</id><version>{VERSION}</version>
<repository type="git" commit="{COMMIT}" />
<dependencies><group targetFramework="net10.0">
<dependency id="Niobium.Profile" version="5.0.142" />
</group></dependencies></metadata></package>"""


def package(manifest=MANIFEST, signed=True, extra=None):
    target = io.BytesIO()
    with zipfile.ZipFile(target, "w", compression=zipfile.ZIP_DEFLATED) as archive:
        archive.writestr("Niobium.Invoicing.Contracts.nuspec", manifest)
        if signed:
            archive.writestr(".signature.p7s", b"synthetic-not-a-real-signature")
        if extra:
            archive.writestr(*extra)
    return target.getvalue()


class PublishedContractsTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.project = Path(self.directory.name) / "Contracts.csproj"
        self.project.write_text(PROJECT)
        self.sleep = Mock()
        self.signature = Mock()

    def check_failure(self, expected, data, **kwargs):
        with self.assertRaises(sut.VerificationFailure) as error:
            sut.verify(kwargs.get("version", VERSION), kwargs.get("commit", COMMIT),
                       self.project, Mock(return_value=data), self.sleep, self.signature)
        self.assertEqual(expected, error.exception.reason)
        self.signature.assert_not_called()

    def test_indexing_delay_is_not_publication_failure(self):
        data = package()
        fetch = Mock(side_effect=[None, None, data])
        checked = sut.verify(VERSION, COMMIT, self.project, fetch, self.sleep, self.signature)
        self.assertEqual("verified", checked["result"])
        self.assertEqual(3, checked["indexAttempts"])
        self.assertEqual(COMMIT, checked["sourceCommit"])
        self.assertEqual({"niobium.profile": "5.0.142"}, checked["dependencies"])
        self.assertTrue(checked["signatureVerified"])
        self.assertEqual(64, len(checked["sha256"]))
        self.assertEqual(2, self.sleep.call_count)
        self.signature.assert_called_once()
        self.assertEqual([f"{sut.FEED}/{sut.PACKAGE_NAME}/{VERSION}/{sut.PACKAGE_NAME}.{VERSION}.nupkg"],
                         list(fetch.call_args.args))
        self.assertFalse(self.signature.call_args.args[0].exists())

    def test_not_indexed_has_a_bounded_distinct_outcome(self):
        fetch = Mock(return_value=None)
        with self.assertRaisesRegex(sut.VerificationFailure, "accepted_pending_indexing"):
            sut.wait_for_package(VERSION, fetch, self.sleep, attempts=3)
        self.assertEqual(3, fetch.call_count)
        self.assertEqual(2, self.sleep.call_count)

    def test_non_indexing_failure_does_not_retry(self):
        fetch = Mock(side_effect=sut.VerificationFailure("download_http_failure"))
        with self.assertRaisesRegex(sut.VerificationFailure, "download_http_failure"):
            sut.wait_for_package(VERSION, fetch, self.sleep)
        fetch.assert_called_once()
        self.sleep.assert_not_called()

    def test_unexpected_download_origin_rejected(self):
        for url in ["http://api.nuget.org/package", "https://example.org/package",
                    "https://user@api.nuget.org/package", "https://api.nuget.org:444/package"]:
            with self.subTest(url=url), self.assertRaisesRegex(
                    sut.VerificationFailure, "unexpected_download_origin"):
                sut.official_url(url)

    def test_invalid_release_coordinates(self):
        self.check_failure("invalid_release_version", package(), version="2.0.invalid")
        self.check_failure("invalid_source_commit", package(), commit="a" * 39)

    def test_wrong_package_id_version_or_source(self):
        for reason, manifest in [
            ("package_identity_mismatch", MANIFEST.replace("Niobium.Invoicing.Contracts", "Other")),
            ("package_version_mismatch", MANIFEST.replace(VERSION, "2.0.134")),
            ("package_source_mismatch", MANIFEST.replace(COMMIT, "b" * 40)),
        ]:
            with self.subTest(reason=reason):
                self.check_failure(reason, package(manifest))

    def test_wrong_dependency_floor(self):
        self.check_failure("dependency_floor_mismatch",
                           package(MANIFEST.replace("5.0.142", "5.0.120")))
        self.check_failure("invalid_dependency_metadata",
                           package(MANIFEST.replace("5.0.142", "[5.0.142]")))
        self.check_failure("invalid_dependency_metadata",
                           package(MANIFEST.replace("net10.0", "net8.0")))

    def test_equivalent_minimum_range(self):
        checked = sut.verify(VERSION, COMMIT, self.project,
                             Mock(return_value=package(MANIFEST.replace("5.0.142", "[5.0.142,)"))),
                             self.sleep, self.signature)
        self.assertEqual({"niobium.profile": "5.0.142"}, checked["dependencies"])

    def test_duplicate_manifest_identity_and_dependency_rejected(self):
        self.check_failure("invalid_manifest",
                           package(MANIFEST.replace("</id>", "</id><id>Other</id>")))
        self.check_failure("invalid_dependency_metadata",
                           package(MANIFEST.replace("</group>",
                                   '<dependency id="niobium.profile" version="5.0.142" /></group>')))
        self.check_failure("invalid_manifest",
                           package(extra=("Other.nuspec", MANIFEST)))

    def test_missing_signature_and_invalid_archive(self):
        self.check_failure("missing_signature", package(signed=False))
        self.check_failure("invalid_package_archive", b"not a zip")
        self.check_failure("invalid_package_archive",
                           package(extra=("niobium.invoicing.contracts.nuspec", MANIFEST)))

    def test_signature_verifier_checks_exit_status(self):
        run = Mock(return_value=SimpleNamespace(returncode=1, stdout="not public", stderr="not public"))
        with self.assertRaisesRegex(sut.VerificationFailure, "^signature_verification_failed$"):
            sut.verify_signature(Path("synthetic.nupkg"), run)
        argv = run.call_args.args[0]
        self.assertEqual(["dotnet", "nuget", "verify", "--all", "synthetic.nupkg"], argv)
        self.assertTrue(run.call_args.kwargs["capture_output"])

    def test_source_dependency_metadata_cannot_silently_disagree(self):
        self.project.write_text(PROJECT.replace('Version="5.0.142"',
                                                'Version="5.0.142" Condition="true"'))
        self.check_failure("unsupported_source_dependency", package())


if __name__ == "__main__":
    unittest.main()
