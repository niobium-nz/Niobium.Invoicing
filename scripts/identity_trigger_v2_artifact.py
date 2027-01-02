"""Pure bounded supplied-byte v2 result artifact validation.

Not a GitHub client, provenance issuer, readiness publisher or release gate.
The future independent controller must authenticate the expected coordinates,
native artifact metadata and exact source manifest before invoking this check.
"""
from dataclasses import dataclass
from hashlib import sha256
import importlib.util
from io import BytesIO
from pathlib import Path
import re
import stat
import struct
import zlib
from zipfile import BadZipFile, ZIP_DEFLATED, ZIP_STORED, ZipFile
from xml.etree.ElementTree import ParseError

_SPEC = importlib.util.spec_from_file_location(
    "_identity_trigger_v2_shape", Path(__file__).with_name("verify-identity-trigger-v2.py"))
_SHAPE = importlib.util.module_from_spec(_SPEC)
_SPEC.loader.exec_module(_SHAPE)

REPOSITORY = "niobium-nz/Niobium.Invoicing"
CONTRACT = "identity-trigger-only-v2"
MAX_ZIP = 2 * _SHAPE.MAX_TRX + 65536
REFUSAL = "Identity trigger-only v2 artifact refused."
MEMBERS = {
    "local": (
        ("unit/Niobium.Invoicing.Core.Tests_net10.0_x64.trx", "core"),
        ("local-integration/Niobium.Invoicing.Integration.Tests_net10.0_x64.trx", "integration")),
    "candidate": (("Niobium.Invoicing.Deployment.Tests_net10.0_x64.trx", "deployment"),),
    "trusted": (("Niobium.Invoicing.Deployment.Tests_net10.0_x64.trx", "deployment"),),
    "manual": (("Niobium.Invoicing.Deployment.Tests_net10.0_x64.trx", "deployment"),),
}


def require(condition):
    if not condition:
        raise ValueError(REFUSAL)


def hex_id(value, size):
    return type(value) is str and re.fullmatch(f"[0-9a-f]{{{size}}}", value) is not None


def positive(value):
    return type(value) is int and 0 < value < 2**53


@dataclass(frozen=True)
class ArtifactPin:
    repository: str
    kind: str
    run: int
    attempt: int
    head: str
    trusted: str | None
    artifact: int
    size: int
    digest: str

    def name(self):
        require(type(self.repository) is str and self.repository == REPOSITORY
                and type(self.kind) is str and self.kind in MEMBERS
                and positive(self.run) and positive(self.attempt) and positive(self.artifact)
                and positive(self.size) and self.size <= MAX_ZIP
                and hex_id(self.head, 40) and hex_id(self.digest, 64))
        require(hex_id(self.trusted, 40) if self.kind == "trusted" else self.trusted is None)
        suffix = "-" + self.trusted if self.trusted is not None else ""
        return f"identity-v2-{self.kind}-{self.run}-{self.attempt}-{self.head}{suffix}"


@dataclass(frozen=True)
class ObservedArtifact:
    pin: ArtifactPin
    name: str
    expired: bool


@dataclass(frozen=True)
class MemberShape:
    phase: str
    cases: int
    digest: str


@dataclass(frozen=True)
class ArtifactShape:
    contract: str
    kind: str
    zip_digest: str
    inventory_digest: str
    members: tuple[MemberShape, ...]


def ordinary_extras(extra):
    # Structural metadata only. Reject duplicate, unknown, ZIP64 and path-
    # alias fields rather than permitting a second interpretation of names.
    seen = set()
    while extra:
        require(len(extra) >= 4)
        kind, size = struct.unpack_from("<HH", extra)
        require(kind in (0x5455, 0x000a, 0x7875) and kind not in seen
                and 0 < size <= 256 and size <= len(extra) - 4)
        seen.add(kind)
        extra = extra[4 + size:]


def local_members(raw, infos, central_offset):
    """No hidden local entries, prefix, slack, overlapping payload or trailer."""
    offset = 0
    offsets = {}
    for info in sorted(infos, key=lambda row: row.header_offset):
        require(info.header_offset == offset and offset + 30 <= central_offset)
        signature, version, flags, method, _, _, crc, compressed, size, n, x = struct.unpack_from("<4s5H3I2H", raw, offset)
        require(signature == b"PK\x03\x04" and flags == info.flag_bits and method == info.compress_type
                and version == info.extract_version and 10 <= version < 45 and 0 < n <= 256 and x <= 1024)
        start = offset + 30
        end = start + n + x
        require(end <= central_offset and raw[start:start+n] == info.filename.encode("ascii"))
        ordinary_extras(raw[start+n:end])
        offsets[info.filename] = end
        offset = end + info.compress_size
        require(offset <= central_offset)
        fields = (info.CRC, info.compress_size, info.file_size)
        if flags & 8:
            require((crc, compressed, size) in ((0, 0, 0), fields))
            # A descriptor can be signed or unsigned. CRC equal to the
            # signature is deliberately ambiguous and refused.
            if raw[offset:offset+4] == b"PK\x07\x08":
                offset += 4
            require(offset + 12 <= central_offset and struct.unpack_from("<III", raw, offset) == fields)
            offset += 12
        else:
            require((crc, compressed, size) == fields)
    require(offset == central_offset)
    return offsets


def verified_members(raw, expected_names):
    require(type(raw) is bytes and 22 <= len(raw) <= MAX_ZIP)
    end = len(raw) - 22
    signature, disk, directory_disk, entries_disk, entries, central_size, central_offset, comment = struct.unpack_from("<4s4H2IH", raw, end)
    require(signature == b"PK\x05\x06" and disk == directory_disk == comment == 0
            and entries_disk == entries == len(expected_names)
            and 0 < central_size <= entries * (46 + 256 + 1024)
            and central_offset + central_size == end and 0 < central_offset < end)
    result = {}
    with ZipFile(BytesIO(raw), "r", allowZip64=False) as archive:
        infos = archive.infolist()
        require(len(infos) == entries and {row.filename for row in infos} == set(expected_names)
                and archive.comment == b"")
        # Parse the entire bounded central directory without alternate records.
        offset = central_offset
        for info in infos:
            require(offset + 46 <= end and raw[offset:offset+4] == b"PK\x01\x02")
            n, x, c = struct.unpack_from("<3H", raw, offset + 28)
            require(0 < n <= 256 and x <= 1024 and c == 0 and offset + 46 + n + x <= end)
            name = raw[offset+46:offset+46+n]
            require(name == info.filename.encode("ascii"))
            ordinary_extras(raw[offset+46+n:offset+46+n+x])
            offset += 46 + n + x
            mode = stat.S_IFMT(info.external_attr >> 16)
            require(not info.is_dir() and mode in (0, stat.S_IFREG)
                    and info.volume == 0 and not (info.external_attr & 0x10)
                    and info.flag_bits & ~(8 | 2048) == 0
                    and info.compress_type in (ZIP_STORED, ZIP_DEFLATED)
                    and 0 < info.file_size <= _SHAPE.MAX_TRX
                    and 0 < info.compress_size <= MAX_ZIP)
        require(offset == end and sum(row.file_size for row in infos) <= 2 * _SHAPE.MAX_TRX)
        offsets = local_members(raw, infos, central_offset)
        for info in infos:
            start = offsets[info.filename]
            compressed = raw[start:start + info.compress_size]
            if info.compress_type == ZIP_STORED:
                value = compressed
            else:
                decoder = zlib.decompressobj(-15)
                value = decoder.decompress(compressed, info.file_size + 1)
                require(decoder.eof and not decoder.unused_data and not decoder.unconsumed_tail)
            require(len(value) == info.file_size and zlib.crc32(value) == info.CRC)
            result[info.filename] = value
    return result


def verify_artifact(expected, observed, raw, manifest_raw, expected_manifest_digest):
    """Validate supplied artifact and inventory bytes; no provenance promotion."""
    try:
        require(type(expected) is ArtifactPin and type(observed) is ObservedArtifact
                and type(observed.pin) is ArtifactPin and observed.pin == expected
                and observed.expired is False and type(observed.name) is str
                and observed.name == expected.name() == observed.pin.name()
                and type(raw) is bytes and len(raw) == expected.size
                and sha256(raw).hexdigest() == expected.digest
                and type(manifest_raw) is bytes and 0 < len(manifest_raw) <= _SHAPE.MAX_MANIFEST)
        manifest = _SHAPE.load_manifest(manifest_raw, expected_manifest_digest)
        members = verified_members(raw, tuple(name for name, _ in MEMBERS[expected.kind]))
        shapes = []
        for name, phase in MEMBERS[expected.kind]:
            value = members[name]
            count = _SHAPE.verify_trx(value, manifest["phases"][phase]["cases"], _SHAPE.ASSEMBLIES[phase])
            shapes.append(MemberShape(phase, count, sha256(value).hexdigest()))
        return ArtifactShape(CONTRACT, expected.kind, expected.digest,
                             expected_manifest_digest, tuple(shapes))
    except (BadZipFile, ValueError, TypeError, KeyError, AttributeError, OSError,
            ParseError, UnicodeError, RecursionError, OverflowError, RuntimeError,
            NotImplementedError, struct.error, zlib.error):
        raise ValueError(REFUSAL) from None
