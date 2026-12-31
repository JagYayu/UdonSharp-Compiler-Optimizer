# UdonSharp 编译器优化补丁

适用于 **VRChat Worlds 3.10.6 / Unity 2022.3.22f1** 的非官方编辑器补丁。修改 `Packages/com.vrchat.worlds/Integrations/UdonSharp/Editor` 中的七个 SDK 源文件，新增一个缓存脚本。包含全量编译优化和有限的编辑器增量编译。

[English](README.md) · [更新日志](CHANGELOG.md) · [离线回归测试](tests/README.md) · [第三方声明](NOTICE.md)

**v1.2 · 2026-12-31** 相对 v1.1 新增对 `Compiler/Emit/Value.cs` 的修改。请使用上面指定的 Worlds SDK。更新 SDK 可能覆盖已安装的补丁。其他 SDK 版本和 Unity 6 尚未验证。

## 哪些情况会重编

| 输入 | 重新生成的程序 |
|---|---|
| 编辑器输入未变，程序资产身份匹配 | 0 个，在 Roslyn Emit 前返回 |
| 直接继承 `UdonSharpBehaviour`、没有外部引用的 sealed 类，仅修改独立实例方法体 | 只绑定并生成该程序 |
| 自定义继承链中符合条件的实例方法体或 `int` 字段字面量初值变化 | 声明该成员的程序（如有）及其全部派生程序 |
| 直接继承 SDK 基类的 sealed 类，修改符合条件的私有 void 回调或 `int` 字段字面量初值 | 所属程序 |
| 符合条件的静态辅助方法体或整数常量变化 | 使用该符号的程序，包含间接调用方与字段初值 |
| 跨脚本调用新增或撤销了非公开方法的导出需求 | 额外生成导出需求发生变化的每个程序 |
| 首次使用格式 9 的缓存、快照不可用，或平台、宏、编译器、引用、调试设置、程序身份变化 | 全部 |
| 增删文件、同时修改多个文件、签名变化或依赖无法判定 | 全部 |
| 客户端编译、返回编辑器、强制编译或关闭增量 | 全部 |

### 继承方法

符合条件的继承脚本改动会先绑定**全部程序**。生成 Udon 代码之前，编译器逐个核对跨脚本引用要求导出的非公开方法，包括基类声明的方法。兄弟类里的一处调用可能改变另一个程序的导出。日志中的编译数量表示重新生成的程序数，绑定仍然需要时间。

例如，同一抽象基类有三个派生程序。修改其中一个叶类的方法体，可能只重编该程序。修改基类的方法体，三个程序都要重编。移除对受保护方法的最后一次外部调用时，还要刷新不再需要该入口的兄弟程序。无法核对导出时会全量重编，并弃用本次快照。

增量分析要求声明结构不变。分部类中的普通方法可以参与分析。分部方法、泛型方法、包含预处理指令的方法体不走继承增量路径。单个类末尾仅含实例成员的区域允许改变行数。可能导致其他类型或被复制的辅助方法行号偏移时回退全量。

客户端与编辑器共用程序资产。每次客户端编译都会使编辑器快照失效。SDK 直接调用也走统一策略。请保持 SDK 的上传编译启用，补丁无法替代已被关闭的上传回调。

已停用旧版持久 DLL 复用。只要选中程序，就用当前源码新生成的 Roslyn 程序集获取初始值和诊断。部分编辑会比 v1.1 慢。旧 UASM 注释不再承担依赖判断。

## 安装与卸载

发布包在 `dist/Packages/com.vrchat.worlds/Integrations/UdonSharp/Editor/` 下提供 8 份可直接复制的文件。安装时覆盖 7 份 SDK 源码，新增 `Compiler/UdonSharpIncrementalCache.cs`。安装器不会改动运行时脚本和场景。以下方式任选一种，卸载时使用对应的还原步骤。

### PowerShell 安装器

先关闭 Unity，另行备份项目。请在可写的发行目录里用 Windows PowerShell 执行以下命令。目标应为原版 SDK 或完整且未修改的 v1.1。验证和撤销时保持项目路径和发行目录不变。

~~~powershell
$project = 'D:/Path/To/YourUnityProject'
powershell -NoProfile -ExecutionPolicy Bypass -File ./scripts/install.ps1 -Project $project -WhatIf
powershell -NoProfile -ExecutionPolicy Bypass -File ./scripts/install.ps1 -Project $project
powershell -NoProfile -ExecutionPolicy Bypass -File ./scripts/install.ps1 -Project $project -Verify
~~~

安装前检查包名、版本、全部安装文件和已有文件哈希。混合版本、用户修改、遗留 DshIncremental 或其他 SDK 版本都会停止安装。没有强制覆盖参数。请自行保留本地改动，并一起保存 `scripts/payload.json`、`dist/` 和 `.backup/projects/`。

按项目路径隔离备份，用清单校验原件。重复安装保留首次快照。保留已有元数据，新增脚本缺少 .meta 时由安装器生成。回滚前验证已装文件和所有备份。仅还原受管源码和缓存脚本的元数据。从 v1.1 升级就恢复到 v1.1。安装器不会还原生成的程序或 Library 缓存。

~~~powershell
powershell -NoProfile -ExecutionPolicy Bypass -File ./scripts/install.ps1 -Project $project -Revert
~~~

如有中断，请关闭 Unity、解除文件占用后，使用原发行目录重试 `-Revert`。如果检测到修改，先保存并核对差异，不要删文件或套用其他项目的备份。脚本不会从旧版时间戳备份自动恢复。需要原版时使用已校验的官方 SDK。切换或撤销编译器版本后清理旧优化器缓存并执行一次全量编译。

### Git 补丁

也可对原版 Worlds 3.10.6 使用 [Git 补丁](patch/udonsharp-compile-opt.patch)。关闭 Unity，备份项目，按上文设置 `$project`。在发行目录中先检查，通过后再应用。

~~~powershell
$patch = (Resolve-Path -LiteralPath './patch/udonsharp-compile-opt.patch').Path
git -C $project -c core.autocrlf=false apply --check --whitespace=error $patch
if ($LASTEXITCODE -eq 0) { git -C $project -c core.autocrlf=false apply $patch }
~~~

撤销前运行 `git -C $project -c core.autocrlf=false apply -R --check $patch`，通过后移除 `--check` 再运行。恢复 SDK 原有行尾空格时 Git 可能给出提示。该方式不管理备份或 Unity 生成的元数据。请勿混用安装方式。使用或分发前请阅读 [NOTICE](NOTICE.md)。

### 手动覆盖

关闭 Unity，确认目标为原版 Worlds 3.10.6，并在项目外备份 SDK 包。将 `dist/Packages/` 下的内容复制到工程的 `Packages/` 目录，合并同名子目录，保留已有的 `.meta` 文件。卸载时先关闭 Unity，用自己的备份恢复原始源码。只有安装前不存在缓存脚本及其 `.meta` 时，才移除新增的这两个文件。手动复制不会生成安装器快照。

安装后重新打开工程，等待 Unity 导入编译器，执行一次 U# 全量编译。卸载后也要用还原的编译器重新编译。

## 编辑器设置

进入 **Project Settings → Udon Sharp → Compiler**。增量编译默认开启。关闭开关或显式调用 `UdonSharp.UdonSharpProgramAsset.CompileAllCsPrograms(forceCompile: true)` 可强制全量编译。`Clear U# Optimizer cache` 按钮会删除 `Library/UdonSharpCache/UdonSharpIncrementalCache.json` 中的格式 9 快照、临时文件和旧优化器缓存，保留程序资产。下次编译会从头开始。

应用程序和场景修正成功后才会发布新快照。旧快照失效后编译中断，下次会重建。日志会记录跳过的程序数。非性能诊断期间保持 `ProbeEnabled=false`。

## 性能与限制

全量编译时，在创建写时复制引用时登记候选值，按原分配顺序处理。基础类型常量和字符串可直接查表，生成汇编和计算堆大小时共用同一份有序值列表。绑定、单个大程序和文本汇编仍可能耗时，具体收益取决于项目。

离线测试使用简化宿主。隔离工程覆盖 Windows 编辑器与客户端模式的 U# 编译。v1.2 尚未验证完整世界构建、游戏内表现、Android、设备调试和交互式编辑器自动导入。请先在项目副本中测试。怀疑输出过期时，先清理优化器缓存并强制全量编译，核对结果后再上传。

## 许可

本项目与 VRChat Inc. 无隶属关系。源自 SDK 的代码仍受适用 SDK 许可约束。第三方来源和本项目贡献的许可说明见 [LICENSE](LICENSE) 与 [NOTICE.md](NOTICE.md)。
