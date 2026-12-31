package com.echolink.app.audio

import android.content.Context
import android.os.SystemClock
import com.echolink.app.EchoLinkStateHolder
import com.echolink.app.LinkPhase
import com.echolink.app.FeatureFlags
import com.echolink.app.ReceiverSettings
import com.echolink.app.ReceiverState
import com.echolink.app.net.NetworkSnapshot
import com.echolink.app.net.UdpReceiver
import java.util.ArrayDeque
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

/**
 * 接收端总控：native 引擎 + UDP 收包 + 控制闭环 + 看门狗。
 *
 * 线程模型：
 *  - UDP 收包在自己的线程（最高优先级），只做解析与写入环形缓冲；
 *  - 控制闭环与看门狗跑在同一个单线程 dispatcher 上（顺序执行，不用锁），20 Hz / 4 Hz；
 *  - 音频回调由 Oboe 驱动，只碰 native 的环形缓冲与原子量。
 */
class AudioEngineController(
    private val context: Context,
    private val onLogLine: (String) -> Unit = {},
) : AutoCloseable {

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default.limitedParallelism(1))
    private val latency = LatencyController()
    private val statsBuffer = DoubleArray(StatsIndex.COUNT)
    private val waterHistory = ArrayDeque<Float>(HISTORY_POINTS + 1)
    private val logLines = ArrayDeque<String>(MAX_LOG_LINES + 1)
    private val paramWarnings = mutableListOf<String>()
    private var socketError: String? = null

    @Volatile
    private var stats: EngineStats = EngineStats.EMPTY

    private var engine: NativeAudioEngine? = null
    private var receiver: UdpReceiver? = null
    private var routeMonitor: AudioRouteMonitor? = null
    private var controlJob: Job? = null
    private var watchdogJob: Job? = null

    private var settings = ReceiverSettings()
    private var startedAtMs = 0L
    private var lastUnderrunEvents = 0L
    private var lastUnderrunLogMs = 0L
    private var underrunPendingCheckMs = 0L
    private var lastPrefillRequestMs = 0L
    private var lastBufferBumpMs = 0L
    private var lastBufferBumpUnderruns = 0L
    private var traceWriter: java.io.BufferedWriter? = null
    private var lastTraceMs = 0L
    private var micUplink: MicUplink? = null
    private var duckUntilMs = 0L
    private var lastDuckGain = 1.0f
    private var bufferBursts = START_BUFFER_BURSTS

    /** 当前播放增益（1.0 = 原始音量），由 PC 端音量滑条经控制包设置。 */
    @Volatile
    private var gainValue = 1.0f
    private val waterMinWindow = ArrayDeque<Double>(WATER_WINDOW_TICKS + 1)
    private var lastCallbackCount = -1L
    private var lastCallbackAdvanceMs = 0L
    private var reopenCount = 0
    private var lastReopenReason: String? = null
    private var beepPromptVisible = false
    private var beepConfirmed: Boolean? = null
    private var firstPacketSeen = false
    private var reportSeq = 0
    private var tick = 0

    private var targetWaterMs = 30.0

    /** 控制器**想要**的水位（未受缓冲容量限制）。缓冲扩容的判断依据。 */
    private var desiredWaterMs = 30.0
    private var waterMinMs = 0.0
    private var waterAvgMs = 0.0
    private var waterSessionMinMs = 0.0
    private var jitterP99Ms = 0.0
    private var jitterP50Ms = 0.0
    private var controlWarm = false
    private var phase = LinkPhase.STOPPED

    val isRunning: Boolean get() = engine != null

    fun start(newSettings: ReceiverSettings) {
        scope.launch {
            if (engine != null) return@launch
            settings = newSettings
            EchoLinkStateHolder.updateSettings(newSettings)
            phase = LinkPhase.LISTENING
            socketError = null
            stats = EngineStats.EMPTY
            gainValue = 1.0f
            publish("正在打开音频设备…")
            val newEngine = NativeAudioEngine()
            engine = newEngine

            val startResult = newEngine.start(
                Protocol.SAMPLE_RATE,
                newSettings.requestExclusive,
                newSettings.mediaUsage,
            )
            if (startResult != 0) {
                log("音频流开流失败，返回码 $startResult（继续尝试收包）")
            }

            newEngine.setTargetWaterFrames(Protocol.msToFrames(START_WATER_MS))
            newEngine.setResampleRatio(1.0)

            latency.reset()
            paramWarnings.clear()
            lastUnderrunEvents = 0
            lastUnderrunLogMs = 0
            underrunPendingCheckMs = 0
            lastPrefillRequestMs = 0
            lastBufferBumpMs = 0
            lastBufferBumpUnderruns = 0
            bufferBursts = START_BUFFER_BURSTS
            openTrace()
            waterMinWindow.clear()
            lastCallbackCount = -1
            firstPacketSeen = false
            waterHistory.clear()
            reopenCount = 0
            lastReopenReason = null
            beepPromptVisible = false

            val newReceiver = UdpReceiver(
                port = newSettings.port,
                externalFrameConsumer = { refFrameIndex, buffer, offset, frames ->
                    newEngine.push(refFrameIndex, buffer, offset, frames)
                },
                onJitterMicros = { micros -> latency.onJitter(micros) },
                reportPayload = { network -> buildReport(network) },
                onGainCommand = { gain ->
                    // PC 端音量滑条：直接改播放增益，不动系统音量，
                    // 所以不会弹音量条、也不需要额外权限。
                    runCatching { newEngine.setGain(gain) }
                    gainValue = gain
                },
            )
            receiver = newReceiver
            runCatching { newReceiver.start() }
                .onFailure {
                    socketError = "UDP 端口 ${newSettings.port} 打不开：${it.message}"
                    log(socketError!!)
                    phase = LinkPhase.FAULT
                    publish(socketError!!)
                    return@launch
                }

            startedAtMs = SystemClock.elapsedRealtime()
            lastCallbackAdvanceMs = startedAtMs

            routeMonitor = AudioRouteMonitor(context) { reason -> onRouteChanged(reason) }.also { it.start() }

            log("开始监听 UDP ${newSettings.port}，请求 ${if (newSettings.requestExclusive) "独占" else "共享"}模式")

            if (newSettings.micEnabled) {
                startMic()
            }

            startLoops()
            publish("等待 PC 数据…")
        }
    }

    fun updateSettings(newSettings: ReceiverSettings) {
        val portChanged = newSettings.port != settings.port && receiver != null
        val micProcessingChanged = newSettings.micVoiceMode != settings.micVoiceMode ||
            newSettings.micAec != settings.micAec ||
            newSettings.micNs != settings.micNs ||
            newSettings.micAgc != settings.micAgc
        settings = newSettings

        if (portChanged) {
            log("端口变更需要重启接收：请先停止再启动")
        }

        if (micProcessingChanged && micUplink != null) {
            // 平台音频处理只能在采集会话上重建，所以改了就重开一次麦克风
            log("麦克风处理参数变更，正在重新打开采集…")
            stopMic()
            startMic()
        }
    }

    fun stop() {
        scope.launch { stopSession() }
    }

    private fun stopSession() {
        if (engine == null) return
        controlJob?.cancel()
        watchdogJob?.cancel()
        controlJob = null
        watchdogJob = null
        stopMic()
        closeTrace()

        receiver?.close()
        receiver = null
        routeMonitor?.stop()
        routeMonitor = null
        engine?.stop()
        engine?.close()
        engine = null
        phase = LinkPhase.STOPPED
        stats = EngineStats.EMPTY
        beepPromptVisible = false
        log("已停止")
        publish("已停止")
    }

    fun playTestBeep() {
        scope.launch {
            engine?.playBeep() ?: return@launch
            log("播放测试音（1 kHz / 400 ms）")
        }
    }

    fun confirmBeep(heard: Boolean) {
        scope.launch {
            beepConfirmed = heard
            beepPromptVisible = false
            log(if (heard) "用户确认听到测试音" else "用户表示没听到测试音：请检查媒体音量/输出设备/是否被重路由到蓝牙")
            publish(if (heard) "已确认出声" else "请注意：用户未确认听到测试音")
        }
    }

    fun requestReopen(reason: String) {
        scope.launch { reopen(reason) }
    }

    private fun startLoops() {
        controlJob = scope.launch {
            while (isActive) {
                delay(CONTROL_INTERVAL_MS)
                runCatching { controlTick() }.onFailure { log("控制闭环异常：${it.message}") }
            }
        }

        watchdogJob = scope.launch {
            while (isActive) {
                delay(WATCHDOG_INTERVAL_MS)
                runCatching { watchdogTick() }.onFailure { log("看门狗异常：${it.message}") }
            }
        }
    }

    private fun controlTick() {
        val activeEngine = engine ?: return
        activeEngine.readStats(statsBuffer)
        stats = EngineStats.from(statsBuffer)

        val underrunDelta = stats.underrunEvents - lastUnderrunEvents
        lastUnderrunEvents = stats.underrunEvents

        // 控制量：最近 1 秒内水位的最小值。
        // 原生的 kWaterMinFrames 覆盖“上次读取到现在”（≈50 ms，足以跨过多个发包批次），
        // 这里再取 20 个周期（1 s）的最小值，得到对锯齿低谷的稳健估计。
        waterMinWindow.addLast(stats.waterMinMs)
        while (waterMinWindow.size > WATER_WINDOW_TICKS) {
            waterMinWindow.removeFirst()
        }

        val windowMinMs = waterMinWindow.min()
        // 「平均」必须是同一批样本的平均，不能拿瞬时值冒充——
        // 之前 waterAvgMs 传的是 stats.waterMs（瞬时），于是 UI 上出现过
        // 「最小值 37.0 ms > 平均值 36.7 ms」这种不可能的数字。
        val windowAvgMs = if (waterMinWindow.isEmpty()) 0.0 else waterMinWindow.average()
        // 回调入口水位的历史最低（原生累计口径）：这是判断"读端到底见过多干"的唯一可靠值
        val sessionMinMs = stats.waterAtCallbackMinFrames / 48.0
        val nowMs = SystemClock.elapsedRealtime()

        // 目标水位模式允许运行中热切换；端口/独占模式需要重开流，只在 start 时读取
        val live = EchoLinkStateHolder.liveSettings
        val fixedTarget = if (live.autoTargetWater) null else live.manualTargetWaterMs.toDouble()

        val decision = latency.update(
            waterMinMs = windowMinMs,
            waterAvgMs = windowAvgMs,
            underrunDelta = underrunDelta,
            framesPerBurst = stats.framesPerBurst,
            bufferMs = stats.bufferMs,
            nowMs = nowMs,
            fixedTargetMs = fixedTarget,
            capacityWaterMs = sustainableWaterMs(),
            outputRate = stats.sampleRate,
        )

        // 缓冲扩容要用"控制器想要的水位"，不能用被容量压过的 targetMs，
        // 否则一旦触到容量上限就再也不会上报"我想更高"，扩容逻辑永远不触发。
        desiredWaterMs = decision.desiredMs

        activeEngine.setTargetWaterFrames(decision.targetFrames)
        activeEngine.setResampleRatio(decision.ratio)

        targetWaterMs = decision.targetMs
        jitterP99Ms = decision.jitterP99Ms
        jitterP50Ms = decision.jitterP50Ms
        waterMinMs = windowMinMs
        waterAvgMs = windowAvgMs
        waterSessionMinMs = sessionMinMs
        controlWarm = stats.prefillFrames > 0 && !stats.prefillActive

        if (underrunDelta > 0) {
            // 先只记一笔，等 50 ms 后回来看水位：停顿型欠载（数据晚到但没丢）会自己把环补满，
            // 立刻重垫水位反而多加一段静音。只有数据真的缺了才重垫。
            if (underrunPendingCheckMs <= 0) {
                underrunPendingCheckMs = nowMs
            }
            if (nowMs - lastUnderrunLogMs >= UNDERRUN_DEBOUNCE_MS) {
                lastUnderrunLogMs = nowMs
                log("欠载（水位最低 ${"%.1f".format(windowMinMs)} ms / 目标 ${"%.1f".format(decision.targetMs)} ms）")
            }
        }
        // 连续欠载更需要复查，不能等到已经恢复的第一个周期才重垫。
        if (underrunPendingCheckMs > 0 && nowMs - underrunPendingCheckMs >= UNDERRUN_SETTLE_MS) {
            underrunPendingCheckMs = 0
            settleAfterUnderrun(activeEngine, nowMs)
        }

        // Oboe 缓冲该多大，由**相邻回调间隔**决定（不是欠载次数）：
        // 回调迟到时网络线程照常写环，环水位只会涨；被抽干的是 Oboe 缓冲。
        if (stats.running && !stats.prefillActive) maybeGrowBuffer(activeEngine, nowMs)

        pushWaterHistory(stats.waterMs)
        writeTraceRow(nowMs, windowMinMs, decision.targetMs)
        updateDucking(nowMs, receiver?.snapshot?.downlinkPeak ?: 0.0)

        // 20 Hz 采样、10 Hz 发布，避免 Compose 过度重组
        tick++
        if (tick % 2 != 0) {
            return
        }

        val network = receiver?.snapshot ?: NetworkSnapshot()
        phase = playbackPhase(stats, network)

        publish(statusTextFor(phase, network))
    }

    /**
     * 欠载后 50 ms 的复查。
     *
     * 关键区分：
     * - 停顿型（数据晚到但没丢）→ 积压会把环自己补满，水位甚至超过目标，交给丢帧迟滞/比率消化，
     *   此时重垫水位只会**多加一段静音**、白白抬高延迟；
     * - 真缺失（补过静音后水位仍然很低）→ 才值得重走一次垫水位。
     */
    private fun settleAfterUnderrun(activeEngine: NativeAudioEngine, nowMs: Long) {
        val target = targetWaterMs
        val water = stats.waterMs

        if (water < target * 0.5 && nowMs - lastPrefillRequestMs >= UNDERRUN_DEBOUNCE_MS) {
            lastPrefillRequestMs = nowMs
            activeEngine.requestPrefill()
            log("欠载后水位仍偏低（${"%.1f".format(water)} ms < 目标一半），重新垫水位")
            return
        }

        if (water > target + 6.0) {
            log("停顿型欠载：积压已回填到 ${"%.1f".format(water)} ms，靠比率/丢帧消化")
        }
    }

    /**
     * 决定要不要加大 Oboe 缓冲。两个触发条件，任一成立即扩：
     *
     * 1. 回调间隔逼近缓冲（提前预警）；
     * 2. **欠载次数在增长** —— 实机 2 小时跑下来欠载 2390 次，但回调间隔峰值只有 5.6 ms，
     *    旧逻辑只盯条件 1，于是全程一次都没扩容，10.7 ms 的缓冲配 20 ms 的目标水位，
     *    每隔几秒就欠载一次。欠载本身就是最直接的证据。
     */
    /**
     * 当前**环形缓冲**能容纳的最大目标水位。
     *
     * 注意这里用的是 `ringCapacityFrames`（本平板上 341 ms），
     * **不是** `bufferSizeFrames`（Oboe 设备缓冲，只有 8 ms）。
     * v0.7.1 曾经拿后者当上限，把用户手动设的 45 ms 压成 6 ms，
     * 导致持续欠载与电流声 —— 两者是不同的缓冲，不能混用。
     */
    private fun sustainableWaterMs(): Double {
        return BufferSizing.maxWaterForRing(
            ringCapacityFrames = stats.ringCapacityFrames,
            burstFrames = stats.framesPerBurst,
            sampleRate = Protocol.SAMPLE_RATE,
            minWaterMs = MIN_WATER_MS,
        )
    }

    private fun maybeGrowBuffer(activeEngine: NativeAudioEngine, nowMs: Long) {
        if (bufferBursts >= MAX_BUFFER_BURSTS) {
            return
        }

        if (nowMs - lastBufferBumpMs < BUFFER_BUMP_COOLDOWN_MS) {
            return
        }

        // 用"调度型"间隔（原生已剔除开流 1 秒内的空档与 >100 ms 的流级停顿），
        // 否则流启动时那个 200 ms 的正常空档会把缓冲一路顶到上限、再也降不回来。
        val gapMs = stats.schedGapMaxMs
        val gapWants = gapMs > 0.0 && stats.bufferMs > 0.0 && gapMs >= stats.bufferMs * BUFFER_GAP_HEADROOM

        val underrunDelta = stats.underrunEvents - lastBufferBumpUnderruns
        val underrunWants = underrunDelta >= UNDERRUNS_TO_GROW

        if (!gapWants && !underrunWants) {
            return
        }

        lastBufferBumpMs = nowMs
        lastBufferBumpUnderruns = stats.underrunEvents

        val burst = stats.framesPerBurst
        val outputRate = stats.sampleRate.takeIf { it > 0 } ?: Protocol.SAMPLE_RATE
        val burstMs = if (burst > 0) burst * 1000.0 / outputRate else 0.0

        // 一次跳到"够用"的档位，而不是每次 +1（见 BufferSizing 的说明）
        // 用"想要的水位"而不是被容量压过的目标：容量不足正是要扩容的理由。
        val wantedWaterMs = maxOf(targetWaterMs, desiredWaterMs)
        val attempt = BufferSizing.nextBursts(
            targetWaterMs = wantedWaterMs,
            burstMs = burstMs,
            currentBursts = bufferBursts,
            maxBursts = MAX_BUFFER_BURSTS,
        )
        val frames = activeEngine.setBufferSizeInBursts(attempt)
        val cause = if (underrunWants) {
            "欠载 +$underrunDelta 次"
        } else {
            "回调间隔 ${"%.1f".format(gapMs)} ms 逼近缓冲 ${"%.1f".format(stats.bufferMs)} ms"
        }

        // 必须回读实际值：AAudio 可能"返回成功但尺寸不变"，只看返回码会误判成已扩容
        if (frames > 0 && burst > 0) {
            val actualBursts = frames / burst
            if (actualBursts > bufferBursts) {
                bufferBursts = actualBursts
                // 用帧数自己换算毫秒：stats.bufferMs 是**改之前**的采样值，
                // 直接打出来会永远比实际小一档（日志里出现过"1024 帧 / 16.0 ms"，
                // 实际 1024 帧 @48k 是 21.3 ms），排查时容易被带偏。
                val actualMs = frames * 1000.0 / outputRate
                log("缓冲上调到 $bufferBursts burst（$frames 帧 / ${"%.1f".format(actualMs)} ms）：$cause")
            } else {
                log("缓冲扩容未生效：请求 $attempt burst，设备实际仍是 $frames 帧 —— $cause")
            }
        } else {
            log("缓冲扩容失败：$cause")
        }
    }

    private fun watchdogTick() {
        val activeEngine = engine ?: return
        val now = SystemClock.elapsedRealtime()

        // 1) 错误回调（onErrorAfterClose）——流已经 disconnected，必须重开
        if (stats.errorPending) {
            reopen("错误回调 onErrorAfterClose(code=${stats.lastErrorCode})")
            return
        }

        // 2) 回调停摆检测：运行中但数据回调不推进 → 判定流异常
        if (stats.callbackCount != lastCallbackCount) {
            lastCallbackCount = stats.callbackCount
            lastCallbackAdvanceMs = now
        } else if (now - lastCallbackAdvanceMs > STALL_THRESHOLD_MS) {
            reopen("数据回调停摆 ${now - lastCallbackAdvanceMs} ms")
            return
        }

        // 3) 开流后核对实际参数（只做一次）
        verifyStreamParameters()

        // 4) 首次收到数据：放测试音并请用户确认（发现“静默重路由”的唯一务实手段）
        val network = receiver?.snapshot ?: NetworkSnapshot()
        if (!firstPacketSeen && network.packetsReceived > 0) {
            firstPacketSeen = true
            beepPromptVisible = true
            activeEngine.playBeep()
            log("收到第一包数据，播放测试音请用户确认")
            publish(statusTextFor(LinkPhase.STREAMING, network))
        }
    }

    private fun reopen(reason: String) {
        val activeEngine = engine ?: return
        if (socketError != null) return
        reopenCount++
        lastReopenReason = reason
        log("重开音频流（第 $reopenCount 次）：$reason")

        val result = activeEngine.reopen()
        // 路由切换后 burst 大小可能改变，绝不能用旧设备的参数换算新设备的缓冲。
        activeEngine.readStats(statsBuffer)
        stats = EngineStats.from(statsBuffer)
        waterMinWindow.clear()
        paramWarnings.clear()
        underrunPendingCheckMs = 0
        lastUnderrunEvents = stats.underrunEvents
        controlWarm = false
        if (result != 0) {
            log("重开失败，返回码 $result")
            phase = LinkPhase.FAULT
        } else {
            phase = playbackPhase(stats, receiver?.snapshot ?: NetworkSnapshot())

            // 重开后原生侧会按默认 2 burst 重新开流，上一次调好的缓冲就丢了 ——
            // 实测「耳机拔出」重开一次要白吃约 10 次欠载（2→3→4 burst 重走一遍）。
            // 这里直接把上次的档位补回去。
            if (bufferBursts > START_BUFFER_BURSTS) {
                activeEngine.setBufferSizeInBursts(bufferBursts)
                activeEngine.readStats(statsBuffer)
                stats = EngineStats.from(statsBuffer)
                val restored = stats.bufferSizeFrames
                val burst = stats.framesPerBurst
                if (restored > 0 && burst > 0) {
                    val actual = restored / burst
                    if (actual >= bufferBursts) {
                        log("重开后缓冲已恢复到 $actual burst（$restored 帧）")
                    } else {
                        bufferBursts = actual.coerceAtLeast(START_BUFFER_BURSTS)
                        log("重开后缓冲只恢复到 $actual burst，按实际值继续")
                    }
                }
            }

            // 重开算新的一轮：欠载计数基准与扩容节流都要重置，否则扩容逻辑会误判
            lastBufferBumpMs = 0
            lastBufferBumpUnderruns = stats.underrunEvents
        }

        lastCallbackCount = -1
        lastCallbackAdvanceMs = SystemClock.elapsedRealtime()
        // 时间线重建：保留目标水位与比率（那是网络侧结论），但重新计时
        startedAtMs = SystemClock.elapsedRealtime()
        publish(statusTextFor(phase, receiver?.snapshot ?: NetworkSnapshot()))
    }

    private fun onRouteChanged(reason: String) {
        scope.launch { reopen(reason) }
    }

    private fun verifyStreamParameters() {
        if (paramWarnings.isNotEmpty() || !stats.running) {
            return
        }

        if (stats.sampleRate != Protocol.SAMPLE_RATE) {
            paramWarnings += "实际采样率 ${stats.sampleRate} Hz（请求 48000，已按 ${"%.4f".format(stats.baseStep)} 倍率校正）"
        }

        if (stats.channels != Protocol.CHANNELS) {
            paramWarnings += "实际声道数 ${stats.channels}（请求 2）"
        }

        stats.exclusiveFailureText?.let { paramWarnings += it }

        if (stats.framesPerBurst <= 0) {
            paramWarnings += "拿不到 burst 大小"
        }

        // Oboe 缓冲必须能跨过 PC 端 10 ms 的成批发包间隔，否则会周期性欠载。
        // 注意：这一条**不放进 paramWarnings**——那是启动时的一次性快照，
        // 缓冲后来会被自动扩容，快照就变成了骗人的旧数字
        // （实机截图里出现过"缓冲仅 10.7 ms"，而同一屏的上方已经是 21.3 ms）。
        // 缓冲相关的提示改由 liveBufferWarning() 每帧实时算。

        if (stats.bufferSetResult != 0 && stats.bufferSetResult != OBOE_ERROR_UNIMPLEMENTED) {
            paramWarnings += "setBufferSizeInFrames 返回 ${stats.bufferSetResult}，缓冲未能调整"
        }

        if (stats.openAttempts > 2) {
            paramWarnings += "连共享模式都要 ${stats.openAttempts} 次尝试才成功，设备音频栈可能有问题"
        }

        paramWarnings.forEach { log("参数核对：$it") }
    }

    /** 给界面用的告警列表：一次性项 + 实时项。 */
    private fun warningsForUi(): List<String> {
        val list = paramWarnings.toMutableList()
        liveBufferWarning()?.let { list += it }
        return list
    }

    /**
     * 水位相关的**实时**提示。
     *
     * 只在「目标水位超出环形缓冲容量」这种真问题时才提示。
     * 不再拿 Oboe 设备缓冲去比水位 —— 两者是不同的缓冲，
     * 那样比出来的"缓冲只够支撑 X ms 水位"是错误结论（v0.7.1 的教训）。
     */
    private fun liveBufferWarning(): String? {
        if (!stats.running || stats.ringCapacityFrames <= 0) {
            return null
        }

        val capacityMs = stats.ringCapacityFrames * 1000.0 / Protocol.SAMPLE_RATE
        if (desiredWaterMs <= capacityMs - 10.0) {
            return null
        }

        return "目标水位 ${"%.1f".format(desiredWaterMs)} ms 接近环形缓冲上限 " +
            "${"%.1f".format(capacityMs)} ms —— 请调低目标水位"
    }


    private fun buildReport(network: NetworkSnapshot): ByteArray {
        val current = stats
        return StatusReport.build(
            reportSeq = reportSeq++,
            framesPlayed = current.framesPlayed,
            packetsReceived = network.packetsReceived.toInt(),
            packetsLost = network.packetsLost.toInt(),
            underruns = current.underrunEvents.toInt(),
            waterMs = current.waterMs.toInt(),
            targetWaterMs = current.targetWaterMs.toInt(),
            jitterP99Us = network.jitterP99Us.toInt(),
            latencyMs = current.latencyMs.toInt(),
        )
    }

    private fun statusTextFor(phase: LinkPhase, network: NetworkSnapshot): String = when (phase) {
        LinkPhase.STOPPED -> "已停止"
        LinkPhase.LISTENING -> "等待 PC 数据（UDP ${settings.port}）"
        LinkPhase.STREAMING -> "流式中 · 水位 ${"%.1f".format(stats.waterMs)} ms"
        LinkPhase.REOPENING -> "正在重开音频流…"
        LinkPhase.FAULT -> "音频流故障：${lastReopenReason ?: "未知"}"
    }

    private fun pushWaterHistory(waterMs: Double) {
        if (waterHistory.size >= HISTORY_POINTS) {
            waterHistory.removeFirst()
        }

        waterHistory.addLast(waterMs.toFloat())
    }

    private fun publish(statusText: String) {
        val network = receiver?.snapshot ?: NetworkSnapshot()
        // 版本自检的结果由 Activity 写入，这里必须原样带过去，
        // 否则每 500 ms 一次的状态发布会把它冲掉。
        val previous = EchoLinkStateHolder.state.value
        EchoLinkStateHolder.publish(
            ReceiverState(
                phase = phase,
                statusText = statusText,
                engine = stats,
                network = network,
                settings = EchoLinkStateHolder.liveSettings,
                targetWaterMs = targetWaterMs,
                waterMinMs = waterMinMs,
                waterAvgMs = waterAvgMs,
                waterSessionMinMs = waterSessionMinMs,
                jitterP99Ms = jitterP99Ms,
                jitterP50Ms = jitterP50Ms,
                controlWarm = controlWarm,
                bufferBursts = bufferBursts,
                gain = gainValue,
                reopenCount = reopenCount,
                lastReopenReason = lastReopenReason,
                paramWarnings = warningsForUi(),
                localAddresses = NetworkInfo.localAddresses(),
                waterHistory = waterHistory.toList(),
                beepPromptVisible = beepPromptVisible,
                beepConfirmed = beepConfirmed,
                log = logLines.toList(),
                micRunning = micUplink?.isRunning == true,
                micSource = micUplink?.sourceLabel ?: "-",
                micPackets = micUplink?.packetsSent ?: 0,
                micPeak = (micUplink?.peakLevel ?: 0.0) / 32768.0,
                micDuckGain = lastDuckGain,
                micError = micUplink?.openError,
                updateCheckText = previous.updateCheckText,
                latestVersion = previous.latestVersion,
                updateNotes = previous.updateNotes,
                isLatestKnown = previous.isLatestKnown,
            ),
        )
    }

    /**
     * 收敛判据靠趋势，不靠"有没有断音"。每 10 秒往 CSV 写一行，
     * 长测结束后直接看曲线：水位最小值斜率、比率是否单向漂移、缓冲是否被抬起。
     *
     * 字段：秒、最小水位、均值水位、比率、目标、Oboe burst、欠载累计、输出延迟、调度间隔峰值
     */
    private fun openTrace() {
        closeTrace()
        try {
            val dir = java.io.File(context.filesDir, "logs")
            if (!dir.exists() && !dir.mkdirs()) {
                log("轨迹日志目录创建失败，跳过记录")
                return
            }

            val stamp = java.text.SimpleDateFormat("yyyyMMdd-HHmmss", java.util.Locale.US)
                .format(java.util.Date())
            val file = java.io.File(dir, "trace-$stamp.csv")
            traceWriter = file.bufferedWriter()
            traceWriter?.let {
                it.write("elapsedSec,waterMinMs,waterAvgMs,ratio,targetMs,bufferBursts,underruns,outputLatencyMs,schedGapMaxMs")
                it.newLine()
                it.flush()
                log("轨迹日志：${file.absolutePath}")
            }
        } catch (t: Throwable) {
            log("轨迹日志开启失败：${t.message}")
            traceWriter = null
        }
    }

    private fun closeTrace() {
        try {
            traceWriter?.flush()
            traceWriter?.close()
        } catch (_: Throwable) {
            // 关闭失败不影响收流
        }

        traceWriter = null
    }

    private fun writeTraceRow(nowMs: Long, waterMinMs: Double, targetMs: Double) {
        val writer = traceWriter ?: return
        if (nowMs - lastTraceMs < TRACE_INTERVAL_MS) {
            return
        }

        lastTraceMs = nowMs
        try {
            val elapsedSec = (nowMs - startedAtMs) / 1000.0
            writer.write(
                String.format(
                    java.util.Locale.US,
                    "%.1f,%.2f,%.2f,%.6f,%.2f,%d,%d,%.1f,%.1f",
                    elapsedSec,
                    waterMinMs,
                    waterAvgMs,
                    stats.ratio,
                    targetMs,
                    bufferBursts,
                    stats.underrunEvents,
                    stats.latencyMs,
                    stats.schedGapMaxMs,
                ),
            )
            writer.newLine()
            writer.flush()
        } catch (t: Throwable) {
            log("轨迹日志写入失败：${t.message}")
            closeTrace()
        }
    }

    /**
     * 启动上行麦克风。目标地址取"下行包的源地址"——手机不需要知道 PC 的 IP，
     * 谁给我发音频我就发给谁。
     */
    private fun startMic() {
        // 上行麦克风暂时关闭（见 FeatureFlags）：不开采集、不发上行包
        if (!FeatureFlags.MicUplink) {
            return
        }

        if (micUplink != null) {
            return
        }

        val uplink = MicUplink(
            targetProvider = { receiver?.serverEndpoint() },
            onLog = { log(it) },
            // 必须走接收端那个 socket：换端口会被 Windows 防火墙当陌生入站丢掉
            sender = { buffer, target -> receiver?.sendUplink(buffer, target) ?: false },
            processing = MicProcessing(
                voiceMode = settings.micVoiceMode,
                aec = settings.micAec,
                ns = settings.micNs,
                agc = settings.micAgc,
            ),
        )

        if (uplink.start()) {
            micUplink = uplink
            val ducking = if (uplink.aecActive) {
                "已启用回声消除（不再压低你的声音，可以随时插话）"
            } else {
                "平台回声消除不可用，退回半双工：下行响时自动压低"
            }
            log("上行麦克风已开启：源 ${uplink.sourceLabel}，处理 ${uplink.processingLabel}；$ducking")
        } else {
            log("上行麦克风启动失败：${uplink.openError ?: "未知原因"}")
        }
    }

    private fun stopMic() {
        micUplink?.stop()
        micUplink = null
    }

    /**
     * 半双工压低：**只在平台 AEC 没挂上时**才使用的兜底手段。
     * 下行电平超过阈值就把上行压到 −20 dB，并保持 300 ms，避免在语音停顿处反复开关。
     *
     * AEC 生效时这里直接返回：此时压低没有任何收益，只会让人插不上话。
     */
    private fun updateDucking(nowMs: Long, downlinkPeak: Double) {
        val uplink = micUplink ?: return

        if (uplink.aecActive) {
            // 从"没有 AEC"切到"有 AEC"（或反之）时要把增益恢复回去，否则会一直闷着
            if (lastDuckGain != 1.0f) {
                lastDuckGain = 1.0f
                uplink.setDuckGain(1.0f)
            }
            return
        }

        if (downlinkPeak > DUCK_ON_PEAK) {
            duckUntilMs = nowMs + DUCK_HOLD_MS
        }

        val ducked = nowMs < duckUntilMs
        val gain = if (ducked) DUCK_GAIN else 1.0f
        if (gain != lastDuckGain) {
            lastDuckGain = gain
            uplink.setDuckGain(gain)
        }
    }

    private fun log(message: String) {
        val line = "%s  %s".format(
            java.text.SimpleDateFormat("HH:mm:ss.SSS", java.util.Locale.US).format(java.util.Date()),
            message,
        )
        if (logLines.size >= MAX_LOG_LINES) {
            logLines.removeFirst()
        }

        logLines.addLast(line)
        onLogLine(line)
        android.util.Log.i("EchoLink", message)
    }

    override fun close() {
        // onDestroy 可能紧随 ACTION_STOP；先完成串行释放，再取消调度域。
        scope.launch {
            try {
                stopSession()
            } finally {
                scope.cancel()
            }
        }
    }

    private companion object {
        const val CONTROL_INTERVAL_MS = 50L
        const val WATCHDOG_INTERVAL_MS = 250L
        const val STALL_THRESHOLD_MS = 400L
        const val START_WATER_MS = 30.0
        const val HISTORY_POINTS = 400
        const val MAX_LOG_LINES = 120

        /** 控制量窗口：20 个 50 ms 周期 = 1 s */
        const val WATER_WINDOW_TICKS = 20

        /** 欠载处理去抖：1 秒内只处理一次 */
        const val UNDERRUN_DEBOUNCE_MS = 1_000L

        /** 欠载后多久回来看水位（区分"停顿型"与"真缺失"） */
        const val UNDERRUN_SETTLE_MS = 50L

        /** 回调间隔达到缓冲的多少比例就该加缓冲 */
        const val BUFFER_GAP_HEADROOM = 0.8

        /** 缓冲上调的最小间隔，避免抖动期频繁调整 */
        const val BUFFER_BUMP_COOLDOWN_MS = 3_000L

        /** 轨迹日志写入间隔 */
        const val TRACE_INTERVAL_MS = 10_000L

        /** 半双工压低：下行峰值超过这个就压上行 */
        const val DUCK_ON_PEAK = 0.06

        /** 压低后保持的时长，避免语音停顿处反复开关 */
        const val DUCK_HOLD_MS = 300L

        /** −20 dB */
        const val DUCK_GAIN = 0.1f

        /** Oboe 缓冲起始 burst 数，以及允许上调到的上限 */
        const val START_BUFFER_BURSTS = 2
        const val MAX_BUFFER_BURSTS = 4

        /**
         * 目标水位的下限（ms）。
         * 与缓冲容量上限配合使用：容量再小也不能把目标压到这条线以下，
         * 否则控制器会为了"迁就小缓冲"把水位压到注定欠载的高度。
         */
        const val MIN_WATER_MS = 6.0

        /** 窗口内新增这么多次欠载就认为缓冲不够（比"回调间隔逼近缓冲"更直接）。 */
        const val UNDERRUNS_TO_GROW = 3L

        /** oboe::Result::ErrorUnimplemented。独占（MMAP）下缓冲由驱动固定时返回，属正常情况。 */
        const val OBOE_ERROR_UNIMPLEMENTED = -898
    }
}

internal fun playbackPhase(engine: EngineStats, network: NetworkSnapshot): LinkPhase = when {
    engine.errorPending -> LinkPhase.REOPENING
    !engine.running -> LinkPhase.FAULT
    network.packetsReceived > 0 && network.lastArrivalAgeMs < 1000 -> LinkPhase.STREAMING
    else -> LinkPhase.LISTENING
}
