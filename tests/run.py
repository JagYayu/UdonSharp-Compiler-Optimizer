"""Run offline regression tests. All mutations are confined to a temporary directory."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parents[1]
PKG = Path("Packages/com.vrchat.worlds")
U = Path("Integrations/UdonSharp")
EDITOR = U / "Editor"
COMPILER = EDITOR / "Compiler"
CACHE = COMPILER / "UdonSharpIncrementalCache.cs"
PATCH = ROOT / "patch/udonsharp-compile-opt.patch"
SDK_SHA = "2792eb597356cdf3fa7263bf3d089a1f516f04544e4244ed180c7879ae90576b"
VALUE = COMPILER/"Emit/Value.cs"
STD = [EDITOR / p for p in ("Compiler/Emit/Value.cs", "Compiler/Emit/ValueTable.cs", "Compiler/Assembly/AssemblyModule.cs",
       "Compiler/UdonSharpCompilerV1.cs", "Compiler/CompilationContext.cs",
       "UdonSharpProgramAsset.cs", "Editors/UdonSharpSettings.cs")]
PAYLOAD = ROOT / "dist" / PKG


def verify_patch(base):
    original = files(base)
    manifest = json.loads((ROOT/"scripts/payload.json").read_bytes())
    indexed = {path.relative_to(EDITOR).as_posix():path for path in STD+[CACHE]}
    if manifest["version"]!="3.10.6" or [row["path"] for row in manifest["files"]]!=sorted(indexed):
        raise AssertionError("package version or manifest paths differ")
    for row in manifest["files"]:
        path = indexed[row["path"]]
        stock = None if path==CACHE else hashlib.sha256(original[PKG/path]).hexdigest()
        patched = hashlib.sha256((PAYLOAD/path).read_bytes()).hexdigest()
        if (row["stock"],row["patched"])!=(stock,patched) or (path==VALUE and row["v11"]!=stock):
            raise AssertionError("manifest mismatch: "+str(path))
    print("PASS manifest / stock and patched digests")
    for flags in (["--check", "--whitespace=error"], [], ["-R", "--check"], ["-R"]):
        subprocess.run(["git", "-c", "core.autocrlf=false", "apply", *flags, PATCH], cwd=base, check=True)
        if not flags:
            expected = {f.relative_to(PAYLOAD) for f in PAYLOAD.rglob("*.cs")}
            if expected != set(STD+[CACHE]):
                raise AssertionError("unexpected payload list")
            for f in expected:
                if (base/PKG/f).read_bytes() != (PAYLOAD/f).read_bytes():
                    raise AssertionError("patch differs: "+str(f))
    if files(base) != original:
        raise AssertionError("reverse patch did not restore original bytes")
    print("PASS patch forward / eight payloads / reverse")


def files(root):
    return {p.relative_to(root): p.read_bytes() for p in root.rglob("*") if p.is_file()}


def compiler(folder, sdk):
    folder.mkdir()
    for dll in ("Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp"):
        (folder/(dll+".dll")).write_bytes(sdk.read((U/"Runtime/Plugins"/(dll+".dll")).as_posix()))
    (folder/"Test.csproj").write_text("""<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType>
<UseSharedCompilation>false</UseSharedCompilation><NuGetAudit>false</NuGetAudit></PropertyGroup>
<ItemGroup>
<Reference Include="Microsoft.CodeAnalysis"><HintPath>Microsoft.CodeAnalysis.dll</HintPath></Reference>
<Reference Include="Microsoft.CodeAnalysis.CSharp"><HintPath>Microsoft.CodeAnalysis.CSharp.dll</HintPath></Reference>
</ItemGroup></Project>""")
    (folder/"NuGet.Config").write_text("<configuration><packageSources><clear /></packageSources></configuration>")
    shutil.copyfile(PAYLOAD/CACHE, folder/"Cache.cs")
    src=(PAYLOAD/COMPILER/"UdonSharpCompilerV1.cs").read_text(encoding="utf-8-sig")
    # Compile production entry normalization and the Filter -> Emit -> Load path.
    # No SDK sources or binaries are checked into the test harness.
    def segment(start, stop):
        begin=src.index(start)
        return src[begin:src.index(stop,begin)]
    probe=(ROOT/"tests/Compiler.cs.in").read_text(encoding="utf-8")
    probe=probe.replace("// OPTIONS",segment("public class UdonSharpCompileOptions","[InitializeOnLoad]"))
    probe=probe.replace("// ENTRY",segment("public static void Compile(UdonSharpCompileOptions options", "if (UdonSharpUtils.DoesUnityProjectHaveCompileErrors()"))
    context=(PAYLOAD/COMPILER/"CompilationContext.cs").read_text(encoding="utf-8-sig")
    probe=probe.replace("// ASSEMBLIES",context[context.index("internal class ScriptAssembly"):context.index("internal static void ResetAssemblyCaches(")])
    asset=(PAYLOAD/EDITOR/"UdonSharpProgramAsset.cs").read_text(encoding="utf-8-sig")
    start=asset.index("public static void CompileAllCsPrograms(")
    probe=probe.replace("// WRAPPER",asset[start:asset.index("private static UdonSharpProgramAsset[]",start)])
    sync="private static void StartQueuedCompile("
    if sync in src:
        sync_code=segment(sync,"/// <summary>").replace("[PublicAPI]","")
        queue_code=segment("// A newer request supersedes", "Localization.Loc.InitLocalization();")
    else:
        sync_code=segment("public static void CompileSync(", "/// <summary>")
        queue_code="if (CurrentJob != null) { _queuedOptions = options; return; }"
    probe=probe.replace("// SYNC",sync_code).replace("// QUEUE",queue_code)
    probe=probe.replace("// EMIT",segment("(INamedTypeSymbol, ModuleBinding)[] rootTypes = rootUdonSharpTypes.ToArray();",
                                           "compilationContext.BuildUdonBehaviourInheritanceLookup("))
    start=context.index("internal string ReferenceExports(")
    exports=context[start:context.index("private ConcurrentDictionary<ITypeSymbol",start)]
    probe=probe.replace("// REFERENCE_EXPORTS",exports.replace("string ReferenceExports(", "string RealReferenceExports("))
    probe=probe.replace("// BIND",segment("BindAllPrograms(", "if (compilationContext.ErrorCount > 0) return;"))
    if 'UdonSharpIncrementalCache.AfterBind(' in src:
        probe=probe.replace("// AFTER_BIND",segment("rootTypesToCompile = UdonSharpIncrementalCache.AfterBind(",
                                                   "EmitAllPrograms(rootTypesToCompile"))
    # Handle the optional field-signature block in development builds.
    legacy = "private static bool TryBuildFieldSignatures("
    probe=probe.replace("// LEGACY",segment(legacy,"[PublicAPI]") if legacy in src else "")
    (folder/"Compiler.cs").write_text(probe,encoding="utf-8")
    env=dict(os.environ,DOTNET_CLI_HOME=str(folder.parent),DOTNET_NOLOGO="1",DOTNET_CLI_TELEMETRY_OPTOUT="1",
             DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="1",DOTNET_ADD_GLOBAL_TOOLS_TO_PATH="0")
    return subprocess.run(["dotnet","run","--disable-build-servers","--project","Test.csproj"],
                          cwd=folder,env=env).returncode==0


def values(folder):
    folder.mkdir()
    for f in [VALUE, COMPILER/"Emit/ValueTable.cs"]:
        shutil.copyfile(PAYLOAD/f,folder/f.name)
    shutil.copyfile(ROOT/"tests/Values.cs.in",folder/"Tests.cs")
    (folder/"Values.csproj").write_text("""<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType>
<UseSharedCompilation>false</UseSharedCompilation><NuGetAudit>false</NuGetAudit></PropertyGroup>
</Project>""",encoding="utf-8")
    (folder/"NuGet.Config").write_text("<configuration><packageSources><clear /></packageSources></configuration>")
    env=dict(os.environ,DOTNET_CLI_HOME=str(folder.parent),DOTNET_NOLOGO="1",DOTNET_CLI_TELEMETRY_OPTOUT="1",
             DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="1",DOTNET_ADD_GLOBAL_TOOLS_TO_PATH="0")
    return subprocess.run(["dotnet","run","--disable-build-servers","--project","Values.csproj"],
                          cwd=folder,env=env).returncode==0


def installers(tmp, stock, shell, v11):
    failures=[]
    def test(name, action):
        kit=tmp/name/"kit"
        shutil.copytree(ROOT/"scripts",kit/"scripts")
        shutil.copytree(ROOT/"dist",kit/"dist")
        project=tmp/name/"Project A"
        shutil.copytree(stock,project)
        def run(*flags, target=project, ok=True):
            cmd=[shell,"-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",
                 kit/"scripts/install.ps1","-Project",target,*flags]
            proc=subprocess.run(cmd,capture_output=True,cwd=tmp)
            if (proc.returncode==0)!=ok:
                raise AssertionError(f"{flags} exit={proc.returncode}: "+proc.stderr.decode(errors="replace")[:450])
        try:
            action(run,project,kit)
            print("PASS",name)
        except Exception as error:
            failures.append(name)
            print("FAIL",name,error)
    def same(before,p):
        after=files(p)
        if before!=after:
            raise AssertionError([str(f) for f in before.keys()|after.keys() if before.get(f)!=after.get(f)])
    def roundtrip(run,p,k):
        before=files(p)
        run()
        for f in STD+[CACHE]:
            if (p/PKG/f).read_bytes()!=(PAYLOAD/f).read_bytes():
                raise AssertionError(str(f))
        run("-Revert")
        same(before,p)
    def repeat(run,p,k):
        before=files(p)
        run()
        run()
        run("-Revert")
        same(before,p)
    def pair(run,p,k):
        b=p.parent/"Project B"
        shutil.copytree(p,b)
        # An unrelated project also contains a local edit. No backup exists for it.
        (b/PKG/STD[0]).write_text("local change")
        a0,b0=files(p),files(b)
        run()
        run("-Revert",target=b,ok=False)
        same(b0,b)
        run("-Revert")
        same(a0,p)
    def both(run,p,k):
        b=p.parent/"Project B"
        shutil.copytree(p,b)
        a0,b0=files(p),files(b)
        run()
        run(target=b)
        run("-Revert")
        same(a0,p)
        run("-Revert",target=b)
        same(b0,b)
    def incomplete(run,p,k):
        before=files(p)
        (k/"dist"/PKG/"Integrations/UdonSharp/Editor/Editors/UdonSharpSettings.cs").unlink()
        run(ok=False)
        same(before,p)
        run("-Revert",ok=False)
        same(before,p)
    def guard(run,p,k):
        cfg=p/PKG/"package.json"
        for data in (None,'{"name":"com.vrchat.worlds","version":"3.10.7"}',
                     '{"name":"other","version":"3.10.6"}'):
            if data is None:
                cfg.unlink()
            else:
                cfg.write_text(data)
            before=files(p)
            run(ok=False)
            same(before,p)
    def edited(run,p,k):
        run()
        (p/PKG/STD[0]).write_text("my change")
        before=files(p)
        run("-Revert",ok=False)
        same(before,p)
        run(ok=False)
        same(before,p)
    def unknown(run,p,k):
        (p/PKG/STD[-1]).write_text("custom copy")
        before=files(p)
        run(ok=False)
        same(before,p)
    def broken_backup(run,p,k):
        run()
        backup=next((k/".backup").rglob("UdonSharpSettings.cs"))
        backup.unlink()
        before=files(p)
        run("-Revert",ok=False)
        same(before,p)
    def tampered(run,p,k):
        (k/"dist"/PKG/CACHE).write_text("not a valid payload")
        before=files(p)
        run(ok=False)
        same(before,p)
    def legacy(run,p,k):
        old=p/PKG/COMPILER/"DshIncremental.cs"
        old.write_text("legacy")
        old.with_suffix(".cs.meta").write_text("guid: legacy")
        before=files(p)
        run(ok=False)
        same(before,p)
    def special(run,p,k):
        b=p.parent/"[Test] #1"
        shutil.copytree(p,b)
        before=files(b)
        run("-WhatIf",target=b)
        same(before,b)
        run(target=b)
        run("-Verify",target=b)
        installed=files(b)
        run("-Revert","-WhatIf",target=b)
        same(installed,b)
        run("-Revert",target=b)
        same(before,b)
    def metadata(run,p,k):
        meta=p/PKG/Path(str(CACHE)+".meta")
        meta.write_bytes(b"fileFormatVersion: 2\nguid: 55555555555555555555555555555555\n")
        roundtrip(run,p,k)
    def interrupted_write(run,p,k):
        before=files(p)
        # On Windows an open file without FILE_SHARE_DELETE blocks atomic replacement.
        # The installer has already processed AssemblyModule.cs when it reaches this file.
        with (p/PKG/"Integrations/UdonSharp/Editor/Compiler/CompilationContext.cs").open("rb"):
            run(ok=False)
        same(before,p)
        run()
        run("-Revert")
        same(before,p)
    def interrupted_restore(run,p,k):
        before=files(p)
        run()
        with (p/PKG/STD[0]).open("rb"):
            run("-Revert",ok=False)
        run("-Revert")
        same(before,p)
    def changed_sdk(run,p,k):
        run()
        (p/PKG/"package.json").write_text('{"name":"com.vrchat.worlds","version":"3.10.7"}')
        before=files(p)
        run("-Revert",ok=False)
        same(before,p)
    def corrupt_record(run,p,k):
        run()
        before=files(p)
        manifest=next((k/".backup").rglob("manifest.json"))
        manifest.write_bytes(b"{}")
        run("-Revert",ok=False)
        same(before,p)
    def upgrade(run,p,k):
        with zipfile.ZipFile(v11) as z:
            for f in STD+[CACHE]:
                if f==VALUE:
                    continue  # v1.1 left Value.cs at the original SDK bytes
                suffix="/dist/"+(PKG/f).as_posix()
                name,=[x for x in z.namelist() if ("/"+x).endswith(suffix)]
                (p/PKG/f).write_bytes(z.read(name))
        metadata(run,p,k)
    def altered_value(run,p,k):
        (p/PKG/VALUE).write_text("unmanaged value class")
        before=files(p)
        run(ok=False)
        same(before,p)
    test("altered_value",altered_value)
    if v11:
        test("upgrade",upgrade)
    if os.name=="nt":
        test("interrupted_write",interrupted_write)
        test("interrupted_restore",interrupted_restore)
    for case in (roundtrip,repeat,pair,both,incomplete,guard,edited,unknown,broken_backup,tampered,legacy,
                 special,metadata,changed_sdk,corrupt_record):
        test(case.__name__,case)
    print("Installer failures:",len(failures),failures)
    return not failures


if __name__=="__main__":
    default=Path(os.environ.get("LOCALAPPDATA","."))/"VRChatCreatorCompanion/Repos/com.vrchat.worlds/vrc-get-com.vrchat.worlds-3.10.6.zip"
    parser=argparse.ArgumentParser()
    parser.add_argument("--sdk",type=Path,default=default)
    parser.add_argument("--only",choices=["compiler","values","installer","patch"])
    parser.add_argument("--shell",default="powershell.exe")
    parser.add_argument("--v11",type=Path,help="Optional previous release ZIP for upgrade/undo coverage")
    args=parser.parse_args()
    if hashlib.sha256(args.sdk.read_bytes()).hexdigest()!=SDK_SHA:
        sys.exit("Expected stock Worlds 3.10.6 ZIP")
    with tempfile.TemporaryDirectory(prefix="uopt-test-") as folder, zipfile.ZipFile(args.sdk) as sdk:
        tmp=Path(folder)
        stock=tmp/"stock"
        for f in STD+[Path(str(f)+".meta") for f in STD]+[Path("package.json")]:
            out=stock/PKG/f
            out.parent.mkdir(parents=True,exist_ok=True)
            out.write_bytes(sdk.read(f.as_posix()))
        success=True
        if args.only in (None,"compiler"):
            success=compiler(tmp/"compiler",sdk) and success
        if args.only in (None,"values"):
            success=values(tmp/"values") and success
        if args.only in (None,"installer"):
            success=installers(tmp,stock,args.shell,args.v11) and success
        if args.only in (None,"patch"):
            verify_patch(stock)
    sys.exit(0 if success else 1)
