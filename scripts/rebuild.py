"""Regenerate the patch and pin the eight payload hashes from a local stock SDK."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parents[1]
PKG = Path("Packages/com.vrchat.worlds")
EDITOR = Path("Integrations/UdonSharp/Editor")
MANIFEST = ROOT/"scripts/payload.json"
PATCH = ROOT/"patch/udonsharp-compile-opt.patch"


def digest(data):
    return hashlib.sha256(data).hexdigest()


def rebuild(sdk):
    if digest(sdk.read_bytes()) != "2792eb597356cdf3fa7263bf3d089a1f516f04544e4244ed180c7879ae90576b":
        raise ValueError("Expected the official Worlds 3.10.6 zip")
    manifest=json.loads(MANIFEST.read_text(encoding="utf-8"))
    dist=ROOT/"dist"/PKG/EDITOR
    names=sorted(f.relative_to(dist).as_posix() for f in dist.rglob("*.cs"))
    if len(names)!=8 or names != [entry["path"] for entry in manifest["files"]]:
        raise ValueError("Payload and manifest paths differ")
    with tempfile.TemporaryDirectory(prefix="uopt-diff-") as directory, zipfile.ZipFile(sdk) as z:
        temp=Path(directory)
        for entry in manifest["files"]:
            name=entry["path"]
            source=(EDITOR/name).as_posix()
            if source in z.namelist():
                contents=z.read(source)
                if digest(contents)!=entry["stock"]:
                    raise ValueError(f"Wrong original: {name}")
                path=temp/"old"/PKG/source
                path.parent.mkdir(parents=True,exist_ok=True)
                path.write_bytes(contents)
            elif entry["stock"] is not None:
                raise ValueError(f"Missing original: {name}")
            dest=temp/"new"/PKG/source
            dest.parent.mkdir(parents=True,exist_ok=True)
            shutil.copyfile(dist/name,dest)
            entry["patched"]=digest(dest.read_bytes())
        git=["git","-c","core.autocrlf=false","-c","core.safecrlf=false"]
        result=subprocess.run(git+["diff","--no-index","--no-renames","--no-color","--no-ext-diff",
                                  "--src-prefix=a/","--dst-prefix=b/","--","old","new"],cwd=temp,capture_output=True)
        if result.returncode!=1 or not result.stdout:
            raise RuntimeError(result.stderr.decode(errors="replace"))
        lines=result.stdout.splitlines(keepends=True)
        for i,line in enumerate(lines):
            if line.startswith((b"diff --git ",b"--- ",b"+++ ")):
                for prefix in (b"a/",b"b/"):
                    for folder in (b"old/",b"new/"):
                        line=line.replace(prefix+folder+b"Packages/",prefix+b"Packages/")
                lines[i]=line
        patch=b"".join(lines)
        subprocess.run(git+["apply","--check","--whitespace=error","-"],input=patch,cwd=temp/"old",check=True)
        PATCH.write_bytes(patch)
        MANIFEST.write_text(json.dumps(manifest,indent=2)+"\n",encoding="utf-8",newline="\n")
        print(len(patch),"patch bytes, SHA256",digest(patch))


if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("--sdk",type=Path,required=True)
    rebuild(parser.parse_args().sdk)
