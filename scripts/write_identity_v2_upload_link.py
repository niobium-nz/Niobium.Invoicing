"""Fixed success-step categorical link writer; local source, no native API."""
import os
from pathlib import Path
import stat

from identity_trigger_v2_upload_link import (
    LINK_MEMBER, REPO, RID, make_record, record_bytes, need, REFUSAL,
)
from identity_trigger_v2_native import branch_valid

WORKFLOW = ".github/workflows/azure-deploy.yml"


def record_from_env(env):
    # Only selected categorical values, no credential/source data discovery.
    ref = env.get("GITHUB_REF")
    need(env.get("GITHUB_ACTIONS") == "true"
         and env.get("GITHUB_REPOSITORY") == REPO
         and env.get("GITHUB_REPOSITORY_ID") == str(RID)
         and env.get("GITHUB_EVENT_NAME") == "push"
         and type(ref) is str and ref.startswith("refs/heads/")
         and branch_valid(ref.removeprefix("refs/heads/"))
         and env.get("GITHUB_WORKFLOW_REF") == REPO+"/"+WORKFLOW+"@"+ref)
    kind = env.get("LINK_KIND")
    trusted = env.get("LINK_TRUSTED")
    need(type(trusted) is str and
         env.get("LINK_CHECKOUT_SHA") == (trusted if kind == "trusted" else env.get("GITHUB_SHA")))
    return make_record(kind,env.get("GITHUB_SHA"),env.get("GITHUB_RUN_ID"),
        env.get("GITHUB_RUN_ATTEMPT"),env.get("GITHUB_WORKFLOW_SHA"),trusted or None,
        env.get("LINK_ARTIFACT_ID"),env.get("LINK_ARTIFACT_DIGEST"),
        supplied_logical_job=env.get("GITHUB_JOB"),supplied_upload_step=env.get("LINK_UPLOAD_STEP"))


def write_link(env):
    record=record_from_env(env)
    raw=record_bytes(record)
    value=env.get("RUNNER_TEMP")
    need(type(value) is str and 0 < len(value) <= 4096 and
         value.startswith("/") and Path(value).resolve(strict=True).as_posix() == value)
    flags=os.O_RDONLY|os.O_DIRECTORY|os.O_NOFOLLOW
    parent=os.open(value,flags)
    try:
        info=os.fstat(parent)
        need(stat.S_ISDIR(info.st_mode) and info.st_uid==os.geteuid()
             and not info.st_mode&0o022)
        directory="identity-v2-upload-link-"+record.kind
        # Fixed child, exclusive creation; never overwrite or remove an
        # existing path. All subsequent opens stay under owned descriptors.
        os.mkdir(directory,0o700,dir_fd=parent)
        child=os.open(directory,flags,dir_fd=parent)
        try:
            info=os.fstat(child)
            need(stat.S_ISDIR(info.st_mode) and info.st_uid==os.geteuid()
                 and stat.S_IMODE(info.st_mode)==0o700)
            descriptor=os.open(LINK_MEMBER,os.O_WRONLY|os.O_CREAT|os.O_EXCL|os.O_NOFOLLOW,
                               0o600,dir_fd=child)
            with os.fdopen(descriptor,"wb") as file:
                info=os.fstat(file.fileno())
                need(stat.S_ISREG(info.st_mode) and info.st_uid==os.geteuid()
                     and stat.S_IMODE(info.st_mode)==0o600 and info.st_nlink==1)
                need(file.write(raw)==len(raw))
                file.flush()
                os.fsync(file.fileno())
        finally:
            os.close(child)
    finally:
        os.close(parent)
    # No output path, body, native identifiers or external effects.
    return None


def main():
    try:
        write_link(os.environ)
    except (ValueError,TypeError,KeyError,AttributeError,OSError,OverflowError):
        raise SystemExit(REFUSAL) from None


if __name__=="__main__":
    main()
