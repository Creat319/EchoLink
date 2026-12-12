# EchoLink 优化清单（只评审、不改代码）

> 用途：交给后续实现者逐条修改。每条含：位置 / 问题 / 建议改法 / 验收标准。
> 评审范围：EchoLinkService（PC 端服务：MonitorThread、OnReportReceived、Log、EchoLinkOptions）、android/app/src/main/cpp/src/audio_engine.cpp（常量区）、docs/design-review.md。
> 未读到的文件中的推断，标注为【需核实】——实现者动手前必须先打开对应代码确认。
> 优先级：P0 = 可能导致崩溃/无声/错误状态；P1 = 稳定性与延迟；P2 = 体验、可维护性、文档。

---

## 执行状态（v0.7.6 已处理）

| 条目 | 状态 | 说明 |
| --- | --- | --- |
| OPT-01 重采样器/抓取器竞态 | ✅ 已修 | 改为按格式对账自愈，不再依赖发布时序 |
| OPT-02 恢复退避 | ⚠️ 部分 | 已改指数退避（1→30 s）+ 稳定 10 s 才清零；**设备事件监听未做**，最坏 30 s 才恢复 |
| OPT-03 保活/环回成组重建 | ✅ 已修 | 先保活后环回，顺序符合路径 B 要求 |
| OPT-04 跨线程字段 | ✅ 已修 | 电平改合并最大值+显示副本；链路状态改整体替换的不可变记录 |
| OPT-06 多扬声器 Usage | ❌ 问题不存在 | 代码早已是 `Usage::Media`/`ContentType::Music`，`mediaUsage` 默认 true 且有开关。评审判断有误 |
| OPT-07 WifiLock | ✅ 已修 | 安卓端补 `FULL_HIGH_PERF` + `FULL_LOW_LATENCY`（API 29+） |
| OPT-11 UI 刷新 | ❌ 问题不存在 | 本来就是 `UiTimer(250 ms)` 定时拉取，不是事件推送。评审判断有误 |
| OPT-12 日志 | ✅ 已修 | 环形缓冲 + 异步落盘 `%LOCALAPPDATA%\EchoLink\logs\`，保留 7 天 |
| OPT-05/08/09/10/13/14/15/16/17 | ⏳ 未做 | 见下方各自条目 |

**未做 OPT-02 的设备事件监听（IMMNotificationClient）的理由**：
需要在 Core 里实现 COM 回调接口并注册到设备枚举器，跨线程回调与生命周期管理容易引入
新的稳定性问题；而退避策略已经把最坏恢复时间压到 30 秒，对"设备拔插"这类低频事件够用。
如果后续要做，建议单独一个改动，不要和其它恢复逻辑混在一起提交。

---
## 实现者须知

1. 一次只改一条，每条单独提交，提交信息带条目编号（如 OPT-03）。
2. 不要同时改两个会影响延迟/欠载的参数（见 design-review.md 第 4 节第 5 条的教训：无法归因）。
3. 热路径（抓取回调 → 重采样 → 分包 → sendto）不能引入锁、分配、日志 I/O。
4. 每条改完都要跑：PC 端编译 + 手机端构建 + 至少 5 分钟实机播放，并对比改前后的 P99 / 欠载计数。

---

## P0：正确性与线程安全

### OPT-01 环回重开时 _resampler 与 _capture 的跨线程替换存在竞态
- 位置：EchoLinkService.MonitorThread，重开环回抓取分支。
- 问题：监控线程执行 _capture.Dispose()，再新建 LoopbackCapture、Start()，再赋值 _resampler = new StreamingResampler(...)。新 capture 的 Start() 在 _resampler 替换之前就已经开始回调，第一批回调会用旧采样率的重采样器处理新格式数据（设备切换后采样率可能变化，如 44.1k 到 48k）。另外 _capture / _resampler 字段没有 volatile 或内存屏障。
- 建议：先构造新的 StreamingResampler，再构造并 Start 新 capture；或者让 LoopbackCapture 自己持有重采样器（在其 EngineInfo 确定后、首个回调前创建）。字段改为 volatile 或用 Volatile.Write 发布。【需核实】回调里是直接读 _resampler 字段还是有局部捕获。
- 验收：抓取过程中在 Windows 声音设置里切换默认输出设备（48k 设备和 44.1k 设备来回切）10 次，无异常、无爆音、日志无重采样相关错误。

### OPT-02 环回重试用尽后永久 Faulted，且无退避
- 位置：MonitorThread，restartAttempts 逻辑。
- 问题：(a) 每秒重试一次、连续 5 次就进入 Faulted，之后不再尝试——设备拔插/驱动重装需要超过 5 秒时，用户必须手动重启服务。(b) 只要某次 Start 成功一瞬间 IsRunning=true，计数就清零，设备反复抖动时会无限循环重建并刷日志。
- 建议：指数退避（1, 2, 4, 8, 16, 30 秒封顶），Faulted 状态下仍以 30 秒间隔低频重试；计数清零条件改为「连续运行 ≥10 秒」。监听 IMMNotificationClient 的 OnDefaultDeviceChanged / OnDeviceStateChanged，事件到达时立即重试一次（重置退避）。
- 验收：拔掉 USB 声卡 60 秒再插回，服务自动恢复，期间日志不超过约 10 行重试记录。

### OPT-03 保活流重开没有次数限制，且会破坏路径 B 的启动顺序
- 位置：MonitorThread，_keepAlive 重开分支。
- 问题：(a) 失败时每秒写一行日志，没有上限 → 日志被刷满（日志只保留 400 行，会冲掉真正有用的信息）。(b) design-review 1.2 明确要求「先起保活流，再起环回流」，否则环回已按默认周期建好、拿不到小周期。现在只重开保活流不重开环回，重开后抓取粒度会从 2.67 ms 退回 10 ms，延迟悄悄变大且无提示。
- 建议：保活流和环回流作为一组重建（先停环回 → 重开保活 → 再开环回），复用 OPT-02 的退避策略。重建后比对新 EngineInfo 的周期与重建前是否一致，不一致就写一条警告。
- 验收：人为让保活流失败（例如独占占用设备）后恢复，日志显示周期仍为 2.67 ms（S/PDIF 端点）。

### OPT-04 多线程读写的 double / enum 字段没有同步
- 位置：_packetsPerSecond、_peakHold、_rmsInstant、_linkState、_linkDescription、_phoneReport、_lastError。
- 问题：_peakHold *= 0.75 与 _rmsInstant *= 0.5 在监控线程执行读-改-写，而抓取线程同时在更新电平 → 更新丢失（电平表偶尔跳变，属轻微问题）。_linkState / _linkDescription 由回报接收线程和监控线程同时写，两个字段不是原子地一起更新，UI 可能读到状态和描述不匹配。
- 建议：电平值改为抓取线程只写「本周期峰值」到一个 Interlocked 交换的 long（用 BitConverter.DoubleToInt64Bits），衰减由 UI 侧计算；链路状态改为不可变记录 record LinkStatus(State, Description)，整体用 Volatile.Write 替换。
- 验收：代码审查确认没有跨线程的读-改-写；UI 不再出现状态与描述不一致的情况。

### OPT-05 局域网模式下手机 IP 变化后不会重新发现
- 位置：MonitorThread 中 Connected 到 StreamingAwaitingReport 的转换；目标列表构建函数（发现 + 手动备用）。
- 问题：回报中断超过 5 秒只改状态、继续向旧地址发送。Wi-Fi 下 DHCP 续租换 IP、手机切换网络、USB 共享重新插拔（网段会变）后，PC 会一直往旧地址发包，直到用户手动重连。
- 建议：StreamingAwaitingReport 持续超过 10 秒且是自动发现模式时，后台重新执行发现 + 探测；找到新地址就无缝切换目标（不重建抓取）。手动模式只提示、不自动切换。【需核实】OnReportReceived 的 source 若与当前目标不同，可直接把目标改为 source（手机先回报的情况）。
- 验收：播放中关闭再打开手机 USB 网络共享，30 秒内自动恢复出声。

### OPT-06【已核实：问题不存在】多扬声器平板只出高音单元
- 位置：audio_engine.cpp，kOutputChannels = 2；开流参数 Usage::Game（design-review 2.1）。
- 问题：BKY-W10 这类 4/6 扬声器设备，厂商的扬声器路由/分频通常只挂在 Usage::Media（STREAM_MUSIC）上；Game 用途或 FAST/低延迟路径可能绕过厂商音效链，结果只驱动部分单元。
- 建议：增加「输出用途」设置（Media / Game），默认用 Media，并在设置页说明「Game 延迟可能略低，但多扬声器设备可能只出部分单元」。可选：检测 AudioManager 输出设备的声道掩码，大于 2 声道时在 UI 上提示。【需核实】当前代码是否已经改过 Usage；若已改，只需补充验收。
- 验收：BKY-W10 四角扬声器都有声音（用 20 Hz 到 20 kHz 扫频测试），同时记录两种 Usage 下的端到端延迟对比。

---

## P1：稳定性、延迟与网络

### OPT-07 Wi-Fi 模式的包长与 WifiLock（design-review 5.4，现在已经有局域网模式，应当落地）
- 问题：变长包在 S/PDIF 端点下约 373 包/秒，Wi-Fi 每包都要一次空口仲裁 + ACK，丢包和抖动明显比 USB 大。design-review 写的是「未实现，因为没有 Wi-Fi 模式」——现在已经有了。
- 建议：
  1. PC 端按传输类型选包长：USB 共享 = 跟随抓取粒度；局域网 = 聚合到 240 帧（5 ms，976 B，不超过 MTU）。传输类型由选中的网卡判断（无线/有线局域网 → 聚合）。
  2. 手机端局域网模式同时持有 WifiManager.WIFI_MODE_FULL_LOW_LATENCY 和 WIFI_MODE_FULL_HIGH_PERF 两把锁，停止时释放。
  3. 局域网模式的目标水位基线单独设置（建议 burst + 15 ms 起步，再由棘轮自适应）。
- 验收：同一路由器下 30 分钟浸泡，对比聚合前后的丢包率与欠载次数。

### OPT-08 目标水位棘轮衰减过慢（design-review 5.2）
- 问题：衰减 0.1 ms/s，10 ms 的棘轮需要 100 秒才能退完，加上 60 秒保持，一次偶发欠载会多付近 3 分钟的额外延迟。
- 建议：衰减改为 0.5 ms/s（仍低于比率上限 ±0.1% 约等于 1 ms/s 的回落能力），保持时间改为 30 s；同一 60 秒内第二次欠载时，保持时间加倍（上限 5 分钟），这样反复欠载的环境会自然停在较高水位。
- 验收：用 trace CSV 对比：单次欠载后目标回到基线的时间 < 60 s；人为制造周期性停顿时，欠载次数不比现在多。

### OPT-09 每秒重复发送音量控制包
- 位置：MonitorThread，SendControl(ControlSetGain)。
- 问题：功能上没问题（为了丢包和重连后追平），但它是无认证的明文控制包（见 OPT-10）。
- 建议：保留每秒重发，但改为「值变化时立即发 + 每 2 秒发一次」；与 OPT-10 的会话令牌一起携带。

### OPT-10 局域网控制/音频包没有任何身份校验
- 问题：Wi-Fi 局域网模式下，同网段任何设备都能向手机 47810 端口发音频或 SetGain 包（比如把音量拉满、播放任意声音）；公共 Wi-Fi 或宿舍网络里是真实风险。
- 建议：首次连接时生成 32 位随机会话令牌（PC 生成，由发现/探测握手带给手机），之后所有包头带令牌，手机丢弃令牌不匹配的包。成本：每包 4 字节，对延迟无影响。协议版本加 1，并更新 protocol.md。可选：手机端增加「只接受这台电脑」的配对确认。
- 验收：用另一台机器向手机发伪造包，手机不出声、音量不变，并在统计里计数「已拒绝」。

### OPT-11【已核实：判断有误】PC 端 CPU 占用
- 问题：收端只用 1.56%，说明发送热路径本身不重，大头在 UI。
- 建议：(a) 电平表、统计数字的 UI 刷新限制在 15 到 20 Hz，并用单一 DispatcherTimer 拉取快照，替代每次事件都 Dispatcher.Invoke；(b) 窗口最小化到托盘时完全停止 UI 刷新（窗口不可见时不更新绑定）；(c) LogEmitted 事件批量合并后再推给 UI。【需核实】现在 UI 是用定时器拉取，还是由事件推送。
- 验收：最小化到托盘后 CPU < 5% 单核；窗口打开时 < 10%。

### OPT-12 日志实现
- 位置：Log() / GetLog()。
- 问题：(a) List 加 RemoveRange(0, 100) 是 O(n) 搬移，问题不大但多余；(b) 只在内存里保存 400 行，崩溃或重启后全部丢失，排查用户问题困难；(c) LogEmitted 在调用线程（监控线程/接收线程）同步触发，订阅方如果做 UI 操作会阻塞这些线程；(d) DateTime.Now 每次都查时区。
- 建议：改成固定容量环形缓冲；另外把日志滚动写入 %LOCALAPPDATA%\EchoLink\logs\（每个文件 1 MB、保留 5 个），用后台线程配合 Channel 异步写盘；LogEmitted 改为由 UI 定时拉取（与 OPT-11 合并）。设置页加「打开日志目录」「导出诊断包」（日志 + 设备列表 + 版本 + 最后一次手机回报）。
- 验收：杀进程后重新打开，能看到上一次运行的日志。

### OPT-13 旧版本 APK 警告只提示一次
- 位置：OnReportReceived，_warnedPhoneVersion。
- 问题：标志在整个进程生命周期内不重置。用户换了另一台装旧 APK 的手机，不会再收到提示——而这种情况的表现恰恰是「完全没声音」。
- 建议：按回报来源地址（或手机设备 ID）去重，而不是全局只提示一次；同时在 UI 状态栏常驻显示这条提示，不能只写日志。

---

## P2：体验、国际化、文档

### OPT-14 服务层日志与状态描述是硬编码的中文
- 问题：项目要求 4 种语言界面，但 _linkDescription（例如「已连通 ...」「手机回报中断（超过 5 秒），仍在发送」「环回抓取反复失败，请检查输出设备」）以及 EchoLinkOptions.CaptureDeviceName / MicDeviceName 的默认值都是中文，会直接显示在英文/其他语言界面里。
- 建议：服务层只输出状态码 + 参数（例如 LinkStatus.AwaitingReport, seconds=5），由 UI 层按资源文件翻译。日志正文可以继续保持中文（面向开发者），但凡显示给用户的文字都走资源文件。增加一个 CI 检查：扫描 UI 可见字符串中是否含未翻译的中文字面量。

### OPT-15 文档版本落后
- 问题：design-review.md 标注 v0.2.0 / 协议 v2，但应用已到 0.5.2（versionCode 24），而且已有局域网模式、麦克风上行、托盘、更新自检等功能；5.4 写着「未实现，因为没有 Wi-Fi 模式」已经不成立。
- 建议：更新 design-review.md / architecture.md / protocol.md 到当前版本；README 增加「局域网模式的延迟不做承诺，Windows 防火墙需要放行 UDP 47811 入站」的说明；如果实施了 OPT-10，同步更新协议版本。

### OPT-16 干扰场景测试仍未执行（design-review 5.8）
- 建议按顺序执行并把结果写进 verification.md：PC 游戏负载、手机息屏 30 分钟、手机 CPU 满载、同一 USB 链路大流量、耳机/蓝牙插拔、（新增）局域网模式下手机在 2.4G 与 5G 之间漫游。每项记录 trace CSV 中的最小水位、欠载次数、比率。

### OPT-17 延迟自动测量补完（design-review 5.3）
- 建议：手机端用 AAudio getTimestamp 计算输出延迟，取 1 秒窗口的中位数和 P95 写入 trace CSV；只看趋势和尾部的话不需要 PC 与手机之间的钟差同步，保持现有非目标即可。

---

## 建议执行顺序

1. OPT-01, 02, 03（抓取恢复与路径 B 顺序，同一块代码，可以合成一次重构，但要分开提交）
2. OPT-04, 12, 11（线程安全 + 日志 + UI 刷新，互相关联）
3. OPT-06（多扬声器设备，用户已报告）
4. OPT-05, 07, 10（局域网模式三件套；OPT-10 涉及协议升级，要和手机端一起发布）
5. OPT-08, 13, 09
6. OPT-14, 15, 16, 17

## 需核实清单（评审时没读到的部分）

- LoopbackCapture 回调里如何引用重采样器（影响 OPT-01 的改法）
- 手机端开流时实际使用的 Usage（OPT-06）
- WPF 是通过事件推送还是定时拉取来刷新（OPT-11）
- 发现/探测握手的包格式（OPT-10 的令牌放在哪里）
- 手机端是否已经持有 WifiLock（OPT-07）
