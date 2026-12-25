"""Read exactly one synthetic capture receipt bound to its GitHub artifact digest."""
from datetime import datetime,timezone
import hashlib
from io import BytesIO
import json
import os
from pathlib import Path
import re
import stat
from zipfile import ZipFile,BadZipFile

def parse(path,digest,run):
    if not re.fullmatch(r"[a-f0-9]{64}",digest) or not re.fullmatch(r"[1-9][0-9]{0,15}-[1-9][0-9]{0,5}",run):
        raise ValueError("invalid original capture artifact coordinates")
    if not path.is_file() or path.is_symlink() or not 0<path.stat().st_size<=16384:
        raise ValueError("invalid bounded original capture artifact")
    raw=path.read_bytes()
    if hashlib.sha256(raw).hexdigest()!=digest:
        raise ValueError("capture artifact digest differs from exact run evidence")
    with ZipFile(BytesIO(raw)) as archive:
        entries=archive.infolist()
        if len(entries)!=1 or entries[0].filename!="test-invoice-retained-capture.json" or not 0<entries[0].file_size<=8192 or entries[0].flag_bits&1 or stat.S_ISLNK(entries[0].external_attr>>16):
            raise ValueError("invalid original capture receipt archive")
        def unique(items):
            result={}
            for key,value in items:
                if key in result: raise ValueError("duplicate capture receipt field")
                result[key]=value
            return result
        value=json.loads(archive.read(entries[0]),object_pairs_hook=unique)
    if not isinstance(value,dict) or set(value)!={"cutoffUtc","commit","handoffDigest","invoice"}:
        raise ValueError("invalid capture receipt fields")
    if not isinstance(value["cutoffUtc"],str):
        raise ValueError("invalid capture cutoff")
    cutoff=datetime.fromisoformat(value["cutoffUtc"].replace("Z","+00:00"))
    if cutoff.utcoffset() is None or cutoff>datetime.now(timezone.utc):
        raise ValueError("invalid capture cutoff")
    if not re.fullmatch(r"[a-f0-9]{40}",value["commit"]) or not re.fullmatch(r"[A-F0-9]{64}",value["handoffDigest"]) or type(value["invoice"]) is not int or not 0<value["invoice"]<2**63:
        raise ValueError("invalid exact synthetic owner receipt")
    return {"run":run,"commit":value["commit"],"digest":value["handoffDigest"],"invoice":str(value["invoice"]),"cutoff":cutoff.astimezone(timezone.utc).isoformat()}

def main(env):
    try:
        result=parse(Path(env["CAPTURE_RECEIPT_ZIP"]),env["CAPTURE_RECEIPT_DIGEST"],env["ORIGINAL_CAPTURE_RUN"])
        with open(env["GITHUB_OUTPUT"],"a",encoding="utf-8") as out:
            for key,value in result.items(): out.write(f"{key}={value}\n")
        # Only synthetic capture metadata can enter the job output; original
        # private Blob content and credentials never leave the TEST account.
        print("Authenticated exact synthetic capture receipt.")
        return 0
    except (OSError,ValueError,TypeError,KeyError,BadZipFile,RuntimeError,OverflowError):
        print("Original capture receipt unavailable or unverified; no cleanup performed.")
        return 1

if __name__=="__main__":
    raise SystemExit(main(os.environ))
