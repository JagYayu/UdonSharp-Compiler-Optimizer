# UdonSharp 编译器优化补丁

原版 UdonSharp 编译器改一行脚本就会把整个项目重编一遍。这个补丁加入增量编译，并让全量编译更快，适用于 VRChat Worlds 3.10.6。

补丁会替换 Packages/com.vrchat.worlds/Integrations/UdonSharp 下的 7 个 Editor 脚本。生成的 Udon 程序和运行时行为不变。同样的改动也提供 git patch。

- 适用版本：com.vrchat.worlds 3.10.6（Unity 2022.3.x）
- 替换文件：7 个，其中 1 个是新增
- Patch：[patch/udonsharp-compile-opt.patch](patch/udonsharp-compile-opt.patch)
- English：[README.md](README.md)

## 效果

这些数字来自一个比较大的 U# 世界，实际时间会因项目和机器而异。

| 场景 | 原版 | 使用补丁 |
|---|---|---|
| 全量编译（53 个程序） | 1–4.3 分钟 | 26–29 s |
| 改一个普通的 U# 脚本 | 全量重编（1 分钟以上） | 4–6 s |
| 改最大的程序所依赖的源文件 | 全量重编 | 约 26 s |
| 最大的程序 emit | 59.5 s | 11.5 s |
| 汇编这个程序的 UASM | 8.5 s | 5.4 s |

1.1 增加了程序集缓存，把增量过滤提前到 Roslyn Emit 之前，并在基类变化时让子类失效。在一个更大的项目里：

- 无改动编译在过滤后直接返回，0.6–1.6 s（原先 8.1 s）
- 只改方法时编译 1 个程序，7.7 s（原先 14.4 s），日志出现 "Roslyn Emit: skipped (cached assembly)"
- 改字段默认值仍会重新 emit（17.2 s）
- 全量编译 39.2 s
- U# Bind 成为最慢的阶段，约 6.5 s
- 修改基类会让所有 U# 子类重新编译（过滤测试选中 5/64），不再只依赖 UASM 里的依赖注释

那次测试里的 53 个 .uasm 文件与打补丁前逐字节一致（SHA-256）。少数程序在 domain reload 后方法顺序会变，这是 U# 自身的非确定性，原版编译器也会出现。

## 原版为什么慢

时间主要花在编译器里，而不是生成的程序上。

1. ValueTable 为每个块作用域复制父级名字集合和 ID 映射。大型生成脚本会产生几千个作用域。
2. DirtyAllValues 在每次调用、条件和短路表达式上都要沿父链走一遍。
3. GetConstantValue 线性扫描全局表。
4. UASM 是文本汇编。程序越大，StringBuilder 越大，闭源汇编器解析也越慢。
5. 最大的程序只能整体 emit 和汇编，无法分给 EmitAllPrograms 的其他线程。

## 仓库结构

| 路径 | 用途 |
|---|---|
| dist/Packages/... | 7 个已打补丁的 .cs 文件（修改过的 SDK 源码，见 NOTICE） |
| patch/udonsharp-compile-opt.patch | 同样的改动，git patch 格式 |
| scripts/install.ps1 | 安装和回滚脚本 |
| README.md / README_ZnCn.md | 英文和中文说明 |
| CHANGELOG.md、NOTICE.md、LICENSE | 版本记录、第三方声明、许可 |

## 文件清单

覆盖到 Packages/com.vrchat.worlds/Integrations/UdonSharp/ 下的同名路径。

| 文件 | 改动 |
|---|---|
| Editor/Compiler/Emit/ValueTable.cs | 名字集合和计数器改为沿父链查找，不再逐作用域复制；新增可脏值列表；常量查询加缓存 |
| Editor/Compiler/Assembly/AssemblyModule.cs | BuildUasmStr 里的 StringBuilder 预分配容量 |
| Editor/Compiler/UdonSharpIncrementalCache.cs | 新增：增量缓存、依赖失效判断，以及可复用的 Roslyn 程序集缓存 |
| Editor/Compiler/UdonSharpCompilerV1.cs | 在 Roslyn Emit 之前做过滤，只 Bind/Emit 选中的程序；字段签名匹配时复用程序集缓存；TickCompile 跳过未编译程序；ProbeEnabled 开关 |
| Editor/Compiler/CompilationContext.cs | 增加 incrementalSkipped、hasSerializedProgram、SourceFingerprints、IncrementalPrograms、IncrementalSkippedCount |
| Editor/UdonSharpProgramAsset.cs | 把 forceCompile 和设置开关传给编译器（IncrementalForceFullRecompile） |
| Editor/Editors/UdonSharpSettings.cs | 在 Project Settings > Udon Sharp > Compiler 里增加增量开关和清理缓存按钮 |

## 安装

1. 先关闭 Unity。
2. 备份当前的包目录；如果项目是 git 仓库，也可以先提交当前状态。
3. 从下面三种方式里选一种安装。

方式 A，脚本：

~~~powershell
powershell -ExecutionPolicy Bypass -File ./scripts/install.ps1 -Project "D:/Path/To/YourUnityProject"
~~~

脚本会检查 com.vrchat.worlds 是否为 3.10.6，把 7 个原始文件备份到 .backup/<timestamp>/，然后覆盖。脚本还会刷新这些文件的修改时间，确保 Unity 重新导入编译器，而不是继续使用旧的 UdonSharp.Editor.dll。

方式 B，git patch：

~~~bash
cd /path/to/YourUnityProject
git apply --check /path/to/repo/patch/udonsharp-compile-opt.patch
git apply /path/to/repo/patch/udonsharp-compile-opt.patch
git add -f Packages/com.vrchat.worlds/Integrations/UdonSharp/Editor/Compiler/UdonSharpIncrementalCache.cs
~~~

方式 C，手动复制：把 dist/Packages/com.vrchat.worlds/Integrations/UdonSharp/** 覆盖到项目里的同名路径。

4. 打开 Unity，等待脚本重新编译。会出现一次 domain reload，这是正常的。
5. 打开 Project Settings > Udon Sharp > Compiler，确认 "Incremental compile (U# Optimizer)" 存在并且已勾选。同一区域还有 Clear U# Optimizer cache 按钮。

安装后的第一次编译是全量，用来建立指纹缓存和程序集缓存；之后才会走增量。已有的版本 5 缓存会自动迁移，版本 4 缓存会丢弃并重建一次。如果程序集缓存缺失，下一次需要它的编译会正常 emit，然后重新填充。

如果 Console 报 error CS，先确认 com.vrchat.worlds 是 3.10.6。不要把这个补丁强行用到其他 SDK 版本上，应该从对应版本的源码重新生成 patch。

## 使用

### 增量编译

Project Settings > Udon Sharp > Compiler > Incremental compile (U# Optimizer)

- 开启（默认）：只重编自身文件或依赖发生变化的程序，其余继续使用已有的程序资产。
- 关闭：每次编译都全量重编，和原版一样，适合排查问题。

Force Compile、切换构建平台，以及 CompileAllCsPrograms(forceCompile: true, ...) 仍然会绕过增量。

### 确认是否生效

Console 会多出这类日志：

~~~text
[U# Optimizer] incremental: compiling 1/53 programs, 52 unchanged skipped
[U# Optimizer] incremental: 52 unchanged programs reused from cache
[UdonSharp] Compile of 1 script finished in 00:05.632
~~~

全量编译仍然只打印一条 "Compile of 53 scripts finished"。打开探针后，复用程序集缓存的方法改动还会打印 "[U# PROBE] Roslyn Emit: skipped (cached assembly)"。

### 清空缓存

打开 Project Settings > Udon Sharp > Compiler > Clear U# Optimizer cache。它会删除 Library/UdonSharpCache/ 下的三个文件：

- UdonSharpIncrementalCache.json
- UdonSharpIncrementalAssembly.dll
- UdonSharpIncrementalAssembly.json

同时会清空内存缓存。下一次编译是全量，已有程序资产不受影响。也可以手动删除这些文件。

### 查看各阶段耗时

把 Editor/Compiler/UdonSharpIncrementalCache.cs 顶部的 UdonSharpIncrementalCache.ProbeEnabled 改成 true。Console 会打印 [U# PROBE] 各阶段耗时，包括 setup、Roslyn Emit、Bind、Emit + Assembly、每个程序的 emit，以及 UASM 的各段。平时不要打开，探针本身有额外开销。

## 卸载

1. 关闭 Unity。
2. 用备份恢复，或者从 VRChat Creator Companion / 官方 SDK 重新安装 com.vrchat.worlds 3.10.6。
3. 可选：删除上面列出的三个缓存文件。
4. 重新打开 Unity。设置面板里的开关会随补丁一起消失。

如果项目是 git 仓库，并且这个补丁是唯一的改动，执行 git apply -R patch/udonsharp-compile-opt.patch 即可还原。用脚本安装的，执行 install.ps1 -Project <path> -Revert；它会从 .backup/<timestamp>/ 恢复原始文件，并删除新增的缓存文件。

## 已知限制

- 升级 VRChat SDK 会覆盖这些文件。升级后需要重新打补丁，并且只能用在仍然匹配 3.10.6 的源码上。
- Packages/.gitignore 里的 com.vrchat.*/ 会忽略整个包目录，新增的 UdonSharpIncrementalCache.cs 不会出现在 git status 里。提交前需要用 git add -f 一次。
- 在很大的世界里，峰值内存仍然会比较高。文本汇编器和指令对象是主要开销；要真正降下来，需要绕开文本汇编，直接构造 IUdonProgram。
- 改最大的程序所依赖的源文件仍然要约 26 s。这个程序是整体 emit 和汇编的；拆分它能提速，但会改变行为之间的边界。
- 依赖判断是基于上一次 UASM 的启发式规则。删文件、缓存缺失、程序资产缺失时都会退回到全量编译。如果怀疑漏编，用一次 Force Compile，或者临时关闭增量开关。
- U# 自带的 Roslyn 版本无法关闭 debug info。

## 许可

这是一个非官方项目，和 VRChat Inc. 没有关联，也没有得到它的背书。

dist/ 下的 7 个文件是 VRChat SDK - Worlds 3.10.6 的修改版，版权归 VRChat Inc.，仍受 VRChat SDK License 约束，详见 NOTICE.md。

新增的缓存文件、U#_OPT 改动、安装脚本和这些文档以 WTFPL 发布，详见 LICENSE。

使用风险由你承担。如果你是权利人并希望移除某个文件，开一个 issue，我会尽快处理。

## 工作方式

- 入口：UdonSharpProgramAsset.CompileAllCsPrograms(bool forceCompile, bool editorBuild) 调用 UdonSharpCompilerV1.Compile(options)。
- 阶段：setup、Roslyn compile、根类型发现和过滤、Roslyn Emit（或复用缓存程序集）、Bind、Emit + Udon Assembly，最后在主线程执行 ApplyProgram / Rehash / Scene Fixup。
- 过滤发生在 Roslyn Emit 之前。如果没有需要编译的根类型，编译会直接返回，不做 emit。BuildUdonBehaviourInheritanceLookup 仍然使用完整的根类型集合。
- 主缓存结构是 { version: 5, files: [{ path, hash }], programs: [{ path, deps }] }，位于 Library/UdonSharpCache/UdonSharpIncrementalCache.json。
- 程序集缓存是同一目录下的 UdonSharpIncrementalAssembly.dll 和 UdonSharpIncrementalAssembly.json（version 1）。JSON 为每个类型记录字段签名：类型/基类链、字段名、字段类型、特性，以及常量或默认初始值。只有所有根类型的签名都匹配，并且没有显式构造函数时，才会复用程序集；否则编译器正常 emit，并覆盖缓存。

## 版本

- 当前版本：1.1
- 基线：com.vrchat.worlds 3.10.6（Unity 2022.3.22f1）
- 文件数：7（1 个新增）
- Patch 大小：约 58 KB（59,151 字节）
