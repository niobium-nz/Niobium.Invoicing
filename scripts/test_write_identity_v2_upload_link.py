"""Local invented runner directory and exact workflow source checks only."""
import os
import py_compile
from hashlib import sha256
from pathlib import Path
import stat
import subprocess
import tempfile
import unittest

import write_identity_v2_upload_link as writer
import identity_trigger_v2_upload_link as link

ROOT=Path(__file__).resolve().parents[1]
FILES=(".github/workflows/azure-deploy.yml",".github/reviewed-pipelines/azure-deploy.yml")
PINS=("scripts/write_identity_v2_upload_link.py","scripts/identity_trigger_v2_upload_link.py",
      "scripts/identity_trigger_v2_identity_bundle.py","scripts/identity_trigger_v2_artifact.py",
      "scripts/identity_trigger_v2_native.py","scripts/verify-identity-trigger-v2.py")
COMMAND='python3 -I -S -B -c \'import sys; sys.path.insert(0, sys.argv[1]); from write_identity_v2_upload_link import main; main()\' "$closure"'


def env(root,kind="local"):
    ref="refs/heads/feature/reviewed-release-invented"
    return {"GITHUB_ACTIONS":"true","GITHUB_REPOSITORY":link.REPO,"GITHUB_REPOSITORY_ID":str(link.RID),
            "GITHUB_EVENT_NAME":"push","GITHUB_REF":ref,"GITHUB_WORKFLOW_REF":link.REPO+"/"+writer.WORKFLOW+"@"+ref,
            "GITHUB_SHA":"a"*40,"GITHUB_WORKFLOW_SHA":"a"*40,"GITHUB_RUN_ID":"10","GITHUB_RUN_ATTEMPT":"2",
            "GITHUB_JOB":link.logical_job(kind),"LINK_KIND":kind,"LINK_UPLOAD_STEP":link.upload_step(kind),
            "LINK_TRUSTED":"b"*40 if kind=="trusted" else "",
            "LINK_CHECKOUT_SHA":"b"*40 if kind=="trusted" else "a"*40,
            "LINK_ARTIFACT_ID":"20","LINK_ARTIFACT_DIGEST":"c"*64,"RUNNER_TEMP":str(root)}


class UploadLinkWriterTests(unittest.TestCase):
    def test_each_fixed_kind_private_create_only_canonical_bytes(self):
        with tempfile.TemporaryDirectory() as name:
            root=Path(name)
            for kind in link.KINDS:
                e=env(root,kind)
                want=link.record_bytes(writer.record_from_env(e))
                self.assertIsNone(writer.write_link(e))
                child=root/("identity-v2-upload-link-"+kind)
                file=child/link.LINK_MEMBER
                self.assertEqual(stat.S_IMODE(child.stat().st_mode),0o700)
                self.assertEqual(stat.S_IMODE(file.stat().st_mode),0o600)
                self.assertEqual(file.stat().st_nlink,1)
                self.assertEqual(file.read_bytes(),want)
                with self.assertRaises(FileExistsError):writer.write_link(e)
                self.assertEqual(file.read_bytes(),want)

    def test_wrong_context_no_output_or_path(self):
        for key,value in (("GITHUB_ACTIONS","false"),("GITHUB_REPOSITORY","other/repo"),
                          ("GITHUB_REPOSITORY_ID","1"),("GITHUB_EVENT_NAME","workflow_dispatch"),
                          ("GITHUB_REF","refs/heads/main"),("GITHUB_WORKFLOW_REF","other"),
                          ("GITHUB_JOB","trusted-test"),("GITHUB_WORKFLOW_SHA","b"*40),
                          ("LINK_UPLOAD_STEP","other"),("LINK_KIND","manual"),("LINK_TRUSTED","b"*40),("LINK_CHECKOUT_SHA","b"*40),
                          ("LINK_ARTIFACT_ID","20;other"),("LINK_ARTIFACT_DIGEST","a"*64+"\n")):
            with tempfile.TemporaryDirectory() as name:
                root=Path(name);e=env(root);e[key]=value
                with self.assertRaises(ValueError):writer.write_link(e)
                self.assertEqual(list(root.iterdir()),[])
        with tempfile.TemporaryDirectory() as name:
            root=Path(name);target=root/"owned";target.mkdir(mode=0o700)
            alias=root/"alias";alias.symlink_to(target,target_is_directory=True)
            with self.assertRaises(ValueError):writer.write_link(env(alias))
            self.assertEqual(list(target.iterdir()),[])
            linkpath=target/"identity-v2-upload-link-local"
            linkpath.symlink_to(root,target_is_directory=True)
            with self.assertRaises(FileExistsError):writer.write_link(env(target))
            self.assertFalse((root/link.LINK_MEMBER).exists())

    def test_exact_both_workflow_bindings_only_three_nested_success_steps(self):
        actual=[]
        for name in FILES:
            source=(ROOT/name).read_text()
            self.assertEqual(source.count(COMMAND),3)
            self.assertEqual(source.count("identity-v2-upload-link-"),6)
            blocks=[]
            for kind in link.KINDS:
                label=f"      - name: Upload exact {kind} v2 TRX evidence\n"
                self.assertEqual(source.count(label),1)
                start=source.index(label)
                end=source.index("\n      -",source.index(f"      - name: Upload exact {kind} v2 upload link\n",start)+len(f"      - name: Upload exact {kind} v2 upload link\n"))
                block=source[start:end]
                self.assertEqual(block.count("      - name:"),3)
                self.assertEqual(block.count(link.ACTION),2)
                self.assertEqual(block.count("if-no-files-found: error"),2)
                self.assertIn(f"id: v2-{kind}-trx",block)
                self.assertIn(f"LINK_KIND: {kind}",block)
                self.assertIn(f"LINK_UPLOAD_STEP: v2-{kind}-trx",block)
                self.assertIn(f"LINK_ARTIFACT_ID: ${{{{ steps.v2-{kind}-trx.outputs.artifact-id }}}}",block)
                self.assertIn(f"LINK_ARTIFACT_DIGEST: ${{{{ steps.v2-{kind}-trx.outputs.artifact-digest }}}}",block)
                self.assertIn(f"path: ${{{{ runner.temp }}}}/identity-v2-upload-link-{kind}/identity-v2-upload-link.json",block)
                self.assertIn("overwrite: false",block)
                self.assertNotIn("if: always()",block)
                self.assertNotIn("secrets.",block)
                self.assertNotIn("permissions:",block)
                if kind=="trusted":
                    self.assertIn("LINK_TRUSTED: ${{ steps.source.outputs.sha }}",block)
                    self.assertIn("LINK_CHECKOUT_SHA: ${{ steps.source.outputs.sha }}",block)
                else:
                    self.assertIn("LINK_TRUSTED: ''",block)
                    self.assertIn("LINK_CHECKOUT_SHA: ${{ github.sha }}",block)
                self.assertIn('test "$(git rev-parse HEAD)" = "$LINK_CHECKOUT_SHA"',block)
                self.assertIn('closure="$(mktemp -d "$RUNNER_TEMP/identity-v2-source.XXXXXXXX")"',block)
                for path in PINS:
                    self.assertIn(f'cp -- {path} "$closure/"',block)
                    self.assertIn(f"test -f {path} && test ! -L {path}",block)
                    self.assertIn(sha256((ROOT/path).read_bytes()).hexdigest(),block)
                blocks.append(block)
            actual.append(blocks)
        self.assertEqual(actual[0],actual[1])
        # Execute the exact source block against separately invented
        # candidate and trusted Git checkouts, not merely current ROOT.
        for kind,block in zip(link.KINDS,actual[0],strict=True):
            lines=block.split("        run: |\n",1)[1].split("\n      -",1)[0].splitlines()
            command="\n".join(line[10:] for line in lines)
            with tempfile.TemporaryDirectory() as name:
                root=Path(name);checkout=root/"checkout";checkout.mkdir();temp=root/"temp";temp.mkdir(mode=0o700)
                for path in PINS:
                    target=checkout/path;target.parent.mkdir(parents=True,exist_ok=True)
                    target.write_bytes((ROOT/path).read_bytes())
                git_env={"PATH":"/usr/bin:/bin","LANG":"C.UTF-8","HOME":str(root)}
                def git(*args):
                    return subprocess.check_output(["git","-C",str(checkout),*args],env=git_env,stderr=subprocess.DEVNULL).decode().strip()
                git("init");git("add",".");git("-c","user.name=Fixture","-c","user.email=fixture@example.invalid","commit","-m","fictional immutable local source")
                source=git("rev-parse","HEAD")
                e=env(temp,kind);e["LINK_CHECKOUT_SHA"]=source
                if kind=="trusted":e["LINK_TRUSTED"]=source
                else:e["GITHUB_SHA"]=e["GITHUB_WORKFLOW_SHA"]=source
                def run(values):
                    return subprocess.run(["bash","-c",command],cwd=checkout,
                        env={"PATH":"/usr/bin:/bin","LANG":"C.UTF-8",**values},capture_output=True)
                wrong={**e,"LINK_CHECKOUT_SHA":"0"*40}
                self.assertNotEqual(run(wrong).returncode,0);self.assertEqual(list(temp.iterdir()),[])
                path=checkout/PINS[0];exact=path.read_bytes();path.unlink()
                self.assertNotEqual(run(e).returncode,0);self.assertEqual(list(temp.iterdir()),[])
                path.write_bytes(b"fictional stale writer")
                self.assertNotEqual(run(e).returncode,0);self.assertEqual(list(temp.iterdir()),[])
                path.write_bytes(exact)
                # Earlier tests or alternate import resolution cannot supply code:
                # seed an invented timestamp/size-matched bytecode cache and
                # same-name package and standard-module shadows in the checkout.
                source_dir=checkout/"scripts"
                source_file=source_dir/"write_identity_v2_upload_link.py"
                original=source_file.read_bytes()
                original_stat=source_file.stat()
                poison=b"raise RuntimeError('fictional cache shadow')\n"
                source_file.write_bytes(poison+b"#"*(len(original)-len(poison)))
                os.utime(source_file,ns=(original_stat.st_atime_ns,original_stat.st_mtime_ns))
                py_compile.compile(str(source_file),doraise=True)
                source_file.write_bytes(original)
                os.utime(source_file,ns=(original_stat.st_atime_ns,original_stat.st_mtime_ns))
                shadow=source_dir/"identity_trigger_v2_upload_link"
                shadow.mkdir();(shadow/"__init__.py").write_bytes(poison)
                (source_dir/"hashlib.py").write_bytes(poison)
                result=run(e);self.assertEqual(result.returncode,0,result.stderr.decode())
                self.assertEqual(list(temp.iterdir()),[temp/("identity-v2-upload-link-"+kind)])
                self.assertEqual(result.stdout,b"");self.assertEqual(result.stderr,b"")
                self.assertEqual((temp/("identity-v2-upload-link-"+kind)/link.LINK_MEMBER).read_bytes(),
                                 link.record_bytes(writer.record_from_env(e)))
                repeat=run(e);self.assertNotEqual(repeat.returncode,0)
                self.assertEqual(repeat.stdout,b"")
                self.assertEqual(repeat.stderr,(link.REFUSAL+"\n").encode())


if __name__=="__main__":
    unittest.main()
