# 实验性启动 Agent

**兼容实例默认开启。需要按实例测量，不保证所有整合包更快或绝对无错。** 无需额外添加启用参数。需要关闭时，在启动器实例的额外 JVM 参数中添加：

```text
-Dpclmoon.startup.disabled=true
```

启动器只对 **64 位 Java 17 / 21** 自动注入，Java 17 还要求实例标记为 Forge；其他 Java、外部参数文件、不完整引号或重复 Agent 保持原启动路径。Agent 以 Java 17 字节码编译，在 Java 17 和 21 分别验证。

## 按运行环境选择路径

- **Java 17：Forge 专用试验路径。** 不初始化 `NegativeCache`、不开放 JDK 加载器内部包，也不安装 `URLClassPath` / `ZipFile` 查找补丁。Forge 层和 MMCSS 均关闭时不提取或追加 bootstrap helper。
- **Java 21：按加载器分流。** Fabric-like 完整启用保守 JAR 位索引与整条类路径缺失缓存；Forge-like（含 NeoForge/Cleanroom）默认追加 `-Dpclmoon.startup.jdkLookup.disabled=true` 仅走 Forge 轻量路径；Vanilla 默认仅启用 MMCSS。`AppCDS` 在用户未显式开启本 Agent 时优先于自动注入，二者互斥避让（带 `-XX:+AllowArchivingWithJavaAgent` 时除外）。
- **Java 21 查找索引规格：** `MAX_JARS=1024`、`MAX_HASH_SLOTS=2097152`、单次 `buildClassIndex` 条目上限 `1500000`；单 JAR `Index.bits` 覆盖全部条目与 MR 别名，`Index.hashes` 仅存 `.class` / `.class/` 及其 MR 别名；聚合位图上限 `512 KiB`（`4194304` bits）。`addURL`/`closeLoaders`/`getClassPath()` 按实例失效，干净加载器不受其他加载器变更影响。
- **Forge 直接读取：** 基于已核验官方整类 SHA-256 白名单（`securejarhandler` 1.0.3 / 1.0.8 / 2.1.4 / 2.1.10 / 3.0.8）与严格的 `closeHandler` + `getClassBytes` 规范化指令及 `bsmArgs` 结构白名单校验，将 `getClassBytes` 替换为直接 `open/readAllBytes/close`。未知第三方调用或自造类保持原逻辑；后续 Access Transformer、Mixin、签名和 defineClass 仍执行。
- **启动减税：** `build.py` 在编译期生成 `BuildMeta`（`bootstrap-helper.jar` 与双架构 `mmcss.dll` 的 SHA-256 tag 与精确长度），`premain` 跳过同步 JCA `MessageDigest` 与全量 `Files.readAllBytes`；`mmcss.dll` 推迟到渲染线程首次调用 `Mmcss.load()` 时检查/提取与加载；已加载类扫描合并为单次 `getAllLoadedClasses()`。

## Windows MMCSS（MinecraftMMCSS 集成）

启用本 Agent 后，在 Windows 上额外提供原 MinecraftMMCSS 的 `Games` 调度注册。无需安装 Fabric 模组、JNA 或 JNA platform；本 Agent 现有注入范围仍是 64 位 Java 17/21，Java 17 自动注入仍要求 Forge。

- 仅在实际渲染线程第一次调用 `GLFW.glfwSwapBuffers` 或 LWJGL2 `Display.swapBuffers` 时调用 `AvSetMmThreadCharacteristicsW("Games")`。不会提升 premain 工作线程，也不改变整个进程优先级，不逐帧重复注册。
- 同线程销毁窗口／GLFW 终止时注销；`glfwMakeContextCurrent(0)` 或 LWJGL2 `Display.releaseContext()` 正常返回后也在上下文所属线程注销，重新交换缓冲区时可再次注册。跨线程销毁须遵守 GLFW 约定：先在渲染线程解绑上下文，再由主线程销毁；线程仍存活也不会保留此次注册。原生 FLS 在线程退出时兜底注销，并提供成功释放计数供回归断言。`Games` 注册不受 60 秒启动查找缓存窗口限制。
- 内嵌 Windows x64／ARM64 JNI 桥接库，按内容哈希写到 Agent 同目录并复用。仅从 System32 加载系统 `avrt.dll`。服务不可用、资源缺失或 API 失败时保留原调度，不阻止游戏。
- `-Dpclmoon.startup.mmcss.disabled=true` 仅关闭 MMCSS；整个 Agent 的总开关仍生效。单独关闭 Forge 查找优化不会关闭 MMCSS。
- 不保证提升 FPS 或减少卡顿；这里验证的是原生任务注册、释放及 Agent 兼容性，而不是游戏性能承诺。ARM64 桥接经过交叉编译，实际注册测试在 Windows x64 上运行。

来源与完整 MIT 授权见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)，同样内嵌于交付 JAR 的 `META-INF/MinecraftMMCSS-LICENSE.txt`。

原生库源码位于 `native/mmcss.c`，使用 Zig 0.14.1 和 Windows JDK 头文件重新生成：

```bash
python -X utf8 tools/startup-agent/native/build.py --zig '<zig.exe>' --javac '<Windows JDK>/bin/javac.exe'
python -X utf8 tools/startup-agent/build.py
```


真实 LWJGL3 窗口链路（Windows x64，需要本地已有 3.3.3 的 `lwjgl` / `lwjgl-glfw` 及其 Windows native JAR）：

```bash
python -X utf8 tools/startup-agent/test_real_glfw.py --libraries '<Minecraft 根目录>/libraries'
```

该测试创建独立隐藏窗口，查询真实 avrt 状态，并覆盖上下文解绑／重新绑定及渲染线程仍存活时由主线程销毁窗口；不启动游戏、不读写实例配置。
常规 Agent 打包直接使用仓库内的桥接 DLL，不要求开发者额外下载编译器。

## 关闭与诊断

```text
-Dpclmoon.startup.disabled=true                   # 禁用整个 Agent
-Dpclmoon.startup.jdkLookup.disabled=true          # Java 21 关闭 JDK URLClassPath 查找补丁，走 Forge 轻量路径
-Dpclmoon.startup.forgeCache.disabled=true         # 禁用 Forge 读取优化层（保留兼容旧参数名）
-Dpclmoon.startup.forgeFastRead.disabled=true      # 禁用 getClassBytes 直接读取替换
-Dpclmoon.startup.classpathCache.disabled=true     # 禁用 Java 21 整条类路径缓存
-Dpclmoon.startup.metrics=true                     # 开启诊断计数，默认关闭
-Dpclmoon.startup.durationMs=60000                 # Java 21 JDK 查找缓存窗口；轻量路径仅为 metrics 打印时间，限制在 1000..120000 ms
```

删除关闭参数即可恢复默认开启；`-Dpclmoon.startup.enabled=false` 也可关闭启动器自动注入，旧版 `mooncl.startup` 参数仍兼容。提取资源失败不追加 Agent；未知类/方法形态不修改原字节码。Agent 成功安装后保留转换器，供后续正常重转换重新应用钩子。bootstrap helper 按内容哈希命名（`pcl-moon-startup-helper-<sha256前16位>.jar`）写到 Agent JAR 同目录，跨启动复用、不写 %TEMP%。

追加 bootstrap helper 可能限制应用类 CDS 共享，这是实测时必须包含的成本。未验证任意 JVM、第三方 Agent 或 Mod 的组合，不能作无错误保证。

## 构建与检查

无需下载 Java 依赖，使用 JDK 17+（建议用 JDK 17 编译同一交付 JAR）：

```bash
python -X utf8 tools/startup-agent/build.py --javac 'C:/Program Files/Java/jdk-17/bin/javac.exe'
python -X utf8 tools/startup-agent/test.py --java 'C:/Program Files/Java/jdk-17/bin/java.exe'
python -X utf8 tools/startup-agent/test.py --java 'C:/Program Files/Zulu/zulu-21/bin/java.exe'
python -X utf8 scripts/test-benchmark-instance-startup.py
dotnet test PCL.Core.Test/PCL.Core.Test.csproj -c Release --filter 'FullyQualifiedName~StartupAccelerationPolicyTest|FullyQualifiedName~JvmLaunchTuningTest' -p:UseSharedCompilation=false
```

当前 Java 17/21 各 21 组回归：原 15 组覆盖资源/MR/碰撞、动态目录/Manifest、路径追加/关闭、重转换、实际计时器、Forge 哈希门槛与读取异常、metrics 关闭及 Java 17 Forge 层关闭；另 6 组验证 MMCSS 原生注册与 avrt 查询、重复帧、GLFW/LWJGL2 上下文解绑／重新绑定／异常、跨线程窗口销毁、FLS 成功释放计数、总开关、独立开关、非 Windows、关闭 Forge 层和缺失原生资源。Java 21 另覆盖延迟建表、聚合复用、预算耗尽、并发构建和停止后禁止重新登记；测试包含 `-Xverify:all`。完整游戏加载、主菜单交互和存档运行是不同验收，不用“窗口出现”冒充全部完成。

## 索引性能对照

```bash
python -X utf8 tools/startup-agent/benchmark.py \
  --java 'C:/Program Files/Zulu/zulu-21/bin/java.exe' \
  --baseline-agent 'artifacts/test/startup-agent-opt/baseline-agent.jar' \
  --candidate-agent 'Plain Craft Launcher 2/Resources/pcl-moon-startup-agent.jar' \
  --output 'artifacts/test/startup-agent-opt/lookup-comparison-new' --rounds 6
```

输出目录必须不存在。工具交错运行无 Agent、旧 Agent、新 Agent；每个查询场景使用独立 JVM，并分别记录首次查询、完整查询循环和进程启动至退出耗时。metrics 关闭，测试输入为 32 个 JAR、每个 1,000 个资源，每场景 4,000 次查询。该合成负载不等于 Minecraft 启动时间；短负载中 Agent 的准备成本可能超过查询收益。

## 实例计时

`scripts/benchmark-instance-startup.py` 保留现代版本 JSON 的 JVM/游戏参数，包含 Forge 模块参数；使用临时离线身份，拒绝自动进入世界/服务器，仅终止自己创建的进程。本地库解压至输出目录，记录 Mod 内容哈希、Java、阶段与 ERROR/FATAL 数量。它不下载依赖，不支持继承型/旧版 JSON。

```bash
python -X utf8 scripts/benchmark-instance-startup.py \
  --instance '<隔离副本目录>' --minecraft-root 'D:/StarRailHarpyExpress' \
  --java 'C:/Program Files/Java/jdk-17/bin/java.exe' \
  --output "artifacts/test/startup-prefetch/new-baseline" --heap 6G --timeout 180 --settle-seconds 12
# 对照仅增加 --agent。helper 会生成在 agent 同目录，先复制到产物目录再用副本，
# 避免在 Resources/ 下产生运行期文件：
cp 'Plain Craft Launcher 2/Resources/pcl-moon-startup-agent.jar' artifacts/test/startup-prefetch/
#   --agent 'artifacts/test/startup-prefetch/pcl-moon-startup-agent.jar'
```

输出目录必须不存在。`--jfr` 与 `--jvm-arg=-Dname=value` 用于独立诊断，不把带采样/统计的时间混入无采样组。`first_atlas` 只是首次图集创建日志，不是主菜单可交互时间；命令生成、原生库准备、登录及启动器准备时间不包含在 Java 进程阶段计时内。

2026-11-06 的索引优化、六轮新旧 Agent 对照及测试限制见 [optimization-validation.md](optimization-validation.md)。

肉鸽生化去除启动优化 Mod 后的历史样本、限制与恢复说明见 [forge-roguelike-experiment.md](forge-roguelike-experiment.md)。
