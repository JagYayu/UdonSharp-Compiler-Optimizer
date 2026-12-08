# UdonSharp 编译器优化补丁 / UdonSharp Compiler Optimizer

[English](README.md) | 简体中文

对 **VRChat UdonSharp（U#）编译器 Editor 源码**的替换型补丁，解决"修改任意一行脚本就卡在 *U# Compile 99%* 数分钟"的问题：编译全量程序变快约 2–3 倍，并新增**只重编受影响程序**的增量编译。

- 适用版本：`com.vrchat.worlds` **3.10.6**（Unity 2022.3.x）
- 性质：**替换 Unity 项目内嵌包 `Packages/com.vrchat.worlds/Integrations/UdonSharp` 中的 7 个 .cs 文件**（纯 Editor 代码，不影响运行时）
- 生成方式：对官方源码的 patch，见 [patch/udonsharp-compile-opt.patch](patch/udonsharp-compile-opt.patch)（`git apply` 可用）

---

## 效果

测试项目：Crypt of the Necrodancer VRChat Edition（53 个 U# 程序，其中 `NecroLevel` 单程序 3 万行、92 万条 Udon 指令，UASM 41MB）

| 场景 | 原版 | 打补丁后 |
|---|---|---|
| 全量编译（53 程序） | 1–4.3 分钟（历史日志） | **26–29 s** |
| 改叶子脚本（如 `Skeleton1.cs`） | 触发全量，≈1 分钟+ | **4–6 s**（`compiling 1/53`） |
| 改 `level.cs`（NecroLevel 的依赖，30,543 行） | 触发全量 | **≈26 s**（`compiling 2/53`，仍由 NecroLevel 主导） |
| 单程序 emit（探针） | 59.5 s | **11.5 s** |
| Udon 文本汇编（41 MB，闭源汇编器） | 8.5 s | 5.4 s（只是减少了字符串拼接） |

**1.0.2 实测（63 程序项目）：** 无改动编译在过滤后直接返回，**0.6–1.6 s**（原先 8.1 s）；纯方法改动编译 `1/63` 为 **7.7 s**（原先 14.4 s），日志出现 `Roslyn Emit: skipped (cached assembly)`。改字段默认值仍会重新 emit（17.2 s）；U# Bind（约 6.5 s）成为新的主要阶段。全量编译 63 程序为 39.2 s。

正确性：53 个 `.uasm` 与打补丁前逐文件 sha256 对比 **53/53 相同**（opcode 直方图、行数也一致）。跨 domain 时少数程序的方法顺序差异是 U# 自身非确定性，原版同样存在。

---

## 根因（为什么原来那么慢）

1. **`ValueTable` 每个块作用域都深拷贝父表**
   `new HashSet<string>(ParentTable._nameCollisionCheckSet)` / `new Dictionary<>(ParentTable._uniqueIDTracker)`。
   NecroLevel 编译时产生 11,851 个作用域表，累计 **1.57 亿次字符串插入**、887 万次字典复制（约 15 s CPU，外加大量 GC）。
2. **`DirtyAllValues()` 全链扫描**：每个方法调用 / 条件 / 短路表达式都从当前作用域一路走到 root 表，把 root 的 ~4.4k 个可脏值 `ToArray()` 后遍历（root 一共有 7.98 万个值）。
   实测 19,172 次调用、**2.87 亿次访问、24.5 s CPU**。
3. **`GetConstantValue` 线性扫描**全局表：9.2 万次查找、**9792 万次比较、5.3 s**。
4. **41 MB uasm 文本**（`StringBuilder` 无预分配，反复扩容）+ 闭源 `VRC.Udon.UAssembly.dll` 只能吃文本，解析 4.6–8.8 s。
5. 单个巨型程序无法并行：`EmitAllPrograms` 虽然 12 线程并行，但 41 MB 的那个程序独占全部时间。

---


## 仓库结构

| 路径 | 用途 |
|---|---|
| `dist/Packages/...` | 7 个已打补丁的 .cs（可直接覆盖；对应 SDK 源码，见 NOTICE） |
| `patch/udonsharp-compile-opt.patch` | 与 dist 等价的 git patch（推荐用于已有 git 仓库的项目） |
| `scripts/install.ps1` | 一键安装 / 回滚（自动备份、校验 U# 版本） |
| `README.md` / `README_ZnCn.md` | 英文 / 中文说明 |
| `CHANGELOG.md`、`NOTICE.md`、`LICENSE` | 版本记录、第三方声明、许可 |

---

## 文件清单

覆盖到 VRChat unity 项目 `Packages/com.vrchat.worlds/Integrations/UdonSharp/` 下同名路径：

| 文件 | 变更 |
|---|---|
| `Editor/Compiler/Emit/ValueTable.cs` | 名字集合 / 计数器改为**父链查找**（不再逐作用域拷贝）；新增 `_dirtyableValues` 让 `DirtyAllValues` 只遍历可脏值；`GetConstantValue` 加 **记忆化缓存** |
| `Editor/Compiler/Assembly/AssemblyModule.cs` | `BuildUasmStr` 的 `StringBuilder` **预分配**容量（`_instructions.Count * 48 + 4096`） |
| `Editor/Compiler/UdonSharpIncrementalCache.cs` | **新增**：增量编译核心（文件 SHA256 指纹 + 依赖类型名失效判断 + 主缓存 `Library/UdonSharpCache/UdonSharpIncrementalCache.json`），并缓存可复用的 Roslyn 程序集（`UdonSharpIncrementalAssembly.dll` + `.json`） |
| `Editor/Compiler/UdonSharpCompilerV1.cs` | 接入增量编译：在 Roslyn Emit **之前**过滤，只 Bind/Emit 需要重编的程序，并对字段安全的纯方法改动复用程序集缓存；`TickCompile` 跳过未编译程序；探针开关 `UdonSharpIncrementalCache.ProbeEnabled` |
| `Editor/Compiler/CompilationContext.cs` | 增加 `incrementalSkipped` / `hasSerializedProgram` / `SourceFingerprints` / `IncrementalPrograms` / `IncrementalSkippedCount` |
| `Editor/UdonSharpProgramAsset.cs` | `CompileAllCsPrograms` 把 `forceCompile` 和设置开关传给编译器（`IncrementalForceFullRecompile`） |
| `Editor/Editors/UdonSharpSettings.cs` | 设置面板新增 **"Incremental compile (U# Optimizer)"** 开关和 **"Clear U# Optimizer cache"** 按钮，开关默认开启 |

---

## 安装

1. **关闭 Unity**（避免它把文件写回去）。
2. **备份**（二选一）：
   - 整个 `Packages/com.vrchat.worlds/Integrations/UdonSharp` 复制一份；
   - 或项目是 git 仓库时先 `git add -f` 提交当前状态。
3. **安装（三选一）**：

   **方式 A —— 脚本（推荐，不需要 git）**

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\scripts\install.ps1 -Project "D:\Path\To\YourUnityProject"
   ```

   脚本会校验 `com.vrchat.worlds` 是否为 3.10.6，把 7 个原始文件备份到 `.backup\<时间戳>\`，再覆盖。

   **方式 B —— git patch**

   ```bash
   cd /path/to/YourUnityProject
   git apply --check /path/to/repo/patch/udonsharp-compile-opt.patch   # 先试运行
   git apply /path/to/repo/patch/udonsharp-compile-opt.patch
   git add -f Packages/com.vrchat.worlds/Integrations/UdonSharp/Editor/Compiler/UdonSharpIncrementalCache.cs
   ```

   **方式 C —— 手动复制**

   把 `dist/Packages/com.vrchat.worlds/Integrations/UdonSharp/**` 覆盖到项目内同名路径。

4. 打开 Unity，等待脚本重新编译（会出现一次 domain reload，属正常）。
5. 打开 **Project Settings → Udon Sharp → Compiler**，确认出现新选项 **"Incremental compile (U# Optimizer)"** 且为勾选状态；同一区域还有 **Clear U# Optimizer cache** 按钮。

首次编译是**全量**（用于建立指纹缓存和程序集缓存），之后才有增量效果。已有的版本 5 缓存会自动迁移；1.0.0 的版本 4 缓存会被丢弃并重建一次。程序集缓存缺失时，下一次需要它的编译会正常 emit 一次并重新填充。

> 若 Console 报 `error CS`，先确认你的 `com.vrchat.worlds` 版本是 **3.10.6**；版本不符时不要强行使用，重新拿对应版本的源码打补丁。

---

## 使用

### 增量编译开关

**Project Settings → Udon Sharp → Compiler → Incremental compile (U# Optimizer)**

- ✅ 开启（默认）：只重编"自身文件或依赖发生变化"的程序，其余直接复用上次的程序资产。
- ⬜ 关闭：每次编译都全量重编（等价于原版行为，方便排查问题）。

另外，任何**强制全量**的操作仍会绕过增量：U# 菜单里的 Force Compile、切换构建平台、以及 `UdonSharpProgramAsset.CompileAllCsPrograms(forceCompile: true, ...)`。

### 确认它真的生效

Console 里会多出这类日志：

```
[U# Optimizer] incremental: compiling 1/53 programs, 52 unchanged skipped
[U# Optimizer] incremental: 52 unchanged programs reused from cache
[UdonSharp] Compile of 1 script finished in 00:05.632
```

全量时日志仍是 `Compile of 53 scripts finished in 00:26.997` 这种形式。打开探针后，复用程序集的纯方法改动还会打印 `[U# PROBE] Roslyn Emit: skipped (cached assembly)`。

### 清空增量缓存

打开 **Project Settings → Udon Sharp → Compiler → Clear U# Optimizer cache**。它会删除 `Library/UdonSharpCache/UdonSharpIncrementalCache.json`、`UdonSharpIncrementalAssembly.dll` 和 `UdonSharpIncrementalAssembly.json`，清空内存缓存，下次编译为全量；不会影响已有程序资产。也可以手动删除这些文件。

### 重新做性能测量

把 `UdonSharpIncrementalCache.ProbeEnabled` 改成 `true`（`Editor/Compiler/UdonSharpIncrementalCache.cs` 顶部），编译时 Console 会打印 `[U# PROBE]` 各阶段耗时（Setup / Roslyn Emit / Bind / Emit+Assembly / 每程序 emit / uasm 各段）。**只在排查时打开**，探针本身有额外开销。

---

## 卸载 / 回滚

1. 关闭 Unity；
2. 用第 2 步的备份覆盖回去（或从 VRChat Creator Companion / 官方 SDK 重新安装 `com.vrchat.worlds` 3.10.6）；
3. 删除 `Library/UdonSharpCache/UdonSharpIncrementalCache.json`、`UdonSharpIncrementalAssembly.dll`、`UdonSharpIncrementalAssembly.json`（可选）；
4. 打开 Unity，设置面板中的开关会随之消失。

如果项目是 git 仓库且本补丁是唯一改动：`git apply -R patch/udonsharp-compile-opt.patch` 即可反向清除。
用脚本安装的，执行 `install.ps1 -Project <项目路径> -Revert`：它会从 `.backup/<时间戳>` 恢复原始文件，并删掉新增的 `UdonSharpIncrementalCache.cs`。

---

## 注意事项 / 已知限制

- **升级 VRChat SDK 会覆盖这些文件**（`com.vrchat.worlds` 升级即整包替换），升级后需要重新应用本补丁，并先确认版本号仍是 3.10.6 的源码结构。
- `Packages/.gitignore` 里的 `com.vrchat.*/` 会忽略整个包目录：**新增**的 `UdonSharpIncrementalCache.cs` 不会出现在 `git status` 中，提交前需要 `git add -f` 一次。
- **内存峰值依然约 9.9 GB**：41 MB 的 uasm 文本、92 万条指令对象、闭源汇编器的中间结构都还在。要降内存必须绕开文本汇编（直接构造 `IUdonProgram`），不在本补丁范围内。
- **改 `level.cs` 仍需 ≈26 s**：`NecroLevel` 是单个程序，emit + 汇编无法并行。要再快只能拆分这个巨型程序（代价是跨行为调用要走 `SendCustomEvent`）。
- 增量编译的依赖判断是从上次生成的 uasm 里反推类型名（`# Calling Type.Member(` 等符号），属于启发式：删文件、缓存缺失、程序还没有程序资产时都会保守地全量；若怀疑漏编，执行一次 Force Compile 或临时关闭开关即可。
- 调试信息（debug info）仍然强制开启：本项目所用的 Roslyn 版本没有 `DebugInformationFormat.None`，`buildDebugInfo` 关不掉。

---

## 许可与免责

- 本仓库是**非官方**项目，与 VRChat Inc. 无关联，也未获其背书。
- `dist/` 下的 7 个文件是 **VRChat SDK - Worlds 3.10.6** 的修改版，版权归 VRChat Inc.，仍受 [VRChat SDK 许可](https://hello.vrchat.com/legal/sdk) 约束，详见 [NOTICE.md](NOTICE.md)。
- 本仓库新增的代码（`UdonSharpIncrementalCache.cs`、标注 `U#_OPT` 的改动、安装脚本与文档）以 [WTFPL](LICENSE)（Do What The Fuck You Want To Public License）授权——随你怎么用。
- 使用本补丁造成的任何问题由使用者自行承担；若你是权利人并认为本仓库不应包含这些文件，请开 issue，会立即移除。

---

## 技术细节（给二次开发者）

- 入口：`UdonSharpProgramAsset.CompileAllCsPrograms(bool forceCompile, bool editorBuild)` → `UdonSharpCompilerV1.Compile(options)`。
- 阶段：Setup → Roslyn Compile → 根类型发现/过滤 → Roslyn Emit（或复用缓存程序集）→ Bind → Emit + Udon Assembly →（主线程）ApplyProgram / Rehash / Scene Fixup。
- 增量过滤点：`UdonSharpCompilerV1.Compile(context, options)` 内在 **Roslyn Emit 之前**调 `UdonSharpIncrementalCache.Filter(...)`，得到 `rootTypesToCompile`；Bind 与 Emit 只处理这个子集，`BuildUdonBehaviourInheritanceLookup` 仍用全集。`rootTypesToCompile` 为空时直接返回，不做任何 emit。
- 主缓存结构：`{ version: 5, files: [{ path, hash }], programs: [{ path, deps }] }`（`Library/UdonSharpCache/UdonSharpIncrementalCache.json`）。
- 程序集缓存：同目录的 `UdonSharpIncrementalAssembly.dll` + `UdonSharpIncrementalAssembly.json`（version 1）。JSON 按类型记录字段签名（类型/基类链、字段名/类型/特性、常量或默认初始值）；只有待编译根类型的签名全部匹配且没有显式构造函数时才复用，否则正常 emit 并覆盖缓存。
- 探针开关：`UdonSharpIncrementalCache.ProbeEnabled`。

## 版本

- 补丁基线：`com.vrchat.worlds` 3.10.6（Unity 2022.3.22f1）
- 文件数：7（其中 1 个新增）
- 补丁体积：约 57 KB（`udonsharp-compile-opt.patch`）
