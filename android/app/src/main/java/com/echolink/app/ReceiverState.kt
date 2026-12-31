package com.echolink.app

import com.echolink.app.audio.EngineStats
import com.echolink.app.audio.Protocol
import com.echolink.app.net.NetworkSnapshot
import com.echolink.app.onboarding.AppLanguage
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow

enum class LinkPhase {
    STOPPED,
    LISTENING,
    STREAMING,
    REOPENING,
    FAULT,
}

/** 应用外观：跟随系统 / 浅色 / 深色。默认跟随系统。 */
enum class AppearanceMode(val id: String) {
    SYSTEM("system"),
    LIGHT("light"),
    DARK("dark"),
    ;

    companion object {
        fun fromId(id: String?): AppearanceMode =
            entries.firstOrNull { it.id.equals(id, ignoreCase = true) } ?: SYSTEM
    }
}

/** 界面材质：纯色（默认）、毛玻璃、液态玻璃。 */
enum class AppearanceMaterial(val id: String) {
    SOLID("solid"),
    FROSTED("frosted"),
    LIQUID_GLASS("liquid_glass"),
    ;

    companion object {
        fun fromId(id: String?): AppearanceMaterial =
            entries.firstOrNull { it.id.equals(id, ignoreCase = true) } ?: SOLID
    }
}

/** 默认主题色：EchoLink 天青。 */
const val DefaultThemeColorArgb: Long = 0xFF64D2FF

data class ReceiverSettings(
    val port: Int = Protocol.DEFAULT_AUDIO_PORT,
    val requestExclusive: Boolean = true,
    val autoTargetWater: Boolean = true,

    /**
     * 按「媒体 / 音乐」声明音频用途（默认开启）。
     *
     * 只影响厂商 DSP 走哪条处理链，不影响延迟。EchoLink 放的就是音乐，
     * 声明成游戏时，某些多扬声器设备（带分频 / 低音管理的平板）的音乐处理链
     * 不参与，表现为只有高音单元出声。
     */
    val mediaUsage: Boolean = true,

    val manualTargetWaterMs: Int = 30,
    val keepScreenOn: Boolean = false,

    /** 上行麦克风：把手机麦克风发回 PC 当麦克风用。 */
    // 默认开启：装了本应用就是要用它当麦克风，且权限会在首次启动时弹窗询问。
    // 不想要的人关一次即可（会持久化）。
    val micEnabled: Boolean = true,

    /** 麦克风走语音链路（VOICE_COMMUNICATION + 平台 AEC）。关掉退回原始信号。 */
    val micVoiceMode: Boolean = true,

    /** 平台声学回声消除。语音链路下才生效。 */
    val micAec: Boolean = true,

    /** 平台降噪。 */
    val micNs: Boolean = true,

    /** 平台自动增益。默认关：会把底噪一起抬起来。 */
    val micAgc: Boolean = false,

    /** 界面语言（引导第一页可选，之后在设置里也能改）。 */
    val language: AppLanguage = AppLanguage.ZH_CN,

    /** 外观模式（跟随系统 / 浅色 / 深色）。 */
    val appearance: AppearanceMode = AppearanceMode.SYSTEM,

    /** 界面材质（纯色 / 毛玻璃 / 液态玻璃）。 */
    val material: AppearanceMaterial = AppearanceMaterial.SOLID,

    /** 主题种子色（ARGB，0xFFRRGGBB）。 */
    val themeColor: Long = DefaultThemeColorArgb,
)

/** UI 唯一的状态源。由 AudioEngineController 覆盖写，Activity 只读。 */
data class ReceiverState(
    val phase: LinkPhase = LinkPhase.STOPPED,
    val statusText: String = "已停止",
    val engine: EngineStats = EngineStats.EMPTY,
    val network: NetworkSnapshot = NetworkSnapshot(),
    val settings: ReceiverSettings = ReceiverSettings(),
    val targetWaterMs: Double = 30.0,
    val waterMinMs: Double = 0.0,

    /** 最近 1 秒窗口的平均水位（与 waterMinMs 同口径、同批样本）。 */
    val waterAvgMs: Double = 0.0,

    /** 回调入口水位的历史最低（原生累计口径）。 */
    val waterSessionMinMs: Double = 0.0,
    val jitterP99Ms: Double = 0.0,
    val jitterP50Ms: Double = 0.0,
    val controlWarm: Boolean = false,
    val bufferBursts: Int = 2,
    /** 播放增益（1.0 = 原始），由 PC 端音量滑条设置。 */
    val gain: Float = 1.0f,
    val reopenCount: Int = 0,
    val lastReopenReason: String? = null,
    val paramWarnings: List<String> = emptyList(),
    val localAddresses: List<String> = emptyList(),
    val waterHistory: List<Float> = emptyList(),
    val beepPromptVisible: Boolean = false,
    val beepConfirmed: Boolean? = null,
    val log: List<String> = emptyList(),

    // ---- 上行麦克风 ----
    val micRunning: Boolean = false,
    val micSource: String = "-",
    val micPackets: Long = 0,
    val micPeak: Double = 0.0,
    val micDuckGain: Float = 1.0f,
    val micError: String? = null,

    // ---- 版本自检 ----
    val updateCheckText: String = "",
    val latestVersion: String? = null,
    /** 新版本的「更新内容」，随版本检查结果一起放在这里，设置页常驻显示。 */
    val updateNotes: String = "",
    /** 是否已确认当前就是最新版（此时不再显示「下载最新版」按钮）。 */
    val isLatestKnown: Boolean = false,
) {
    val isRunning: Boolean get() = phase != LinkPhase.STOPPED
    val targetWaterFrames: Long get() = engine.targetWaterFrames
}

/**
 * 进程内的状态持有者：Service 写，Activity 读。
 * 用单例而不是 binder，是为了让 UI 在 Service 已经跑起来的情况下也能立刻拿到状态。
 */
object EchoLinkStateHolder {
    private val mutable = MutableStateFlow(ReceiverState())

    val state: StateFlow<ReceiverState> = mutable

    /** Activity 修改设置后写入；控制闭环每周期读取（只影响可热更的项：目标水位模式）。 */
    @Volatile
    var liveSettings: ReceiverSettings = ReceiverSettings()
        private set

    fun publish(state: ReceiverState) {
        mutable.value = state
    }

    fun updateSettings(settings: ReceiverSettings) {
        liveSettings = settings
        mutable.value = mutable.value.copy(settings = settings)
    }

    /** 版本自检结果（Activity 在 IO 线程查完写回）。 */
    fun setUpdate(
        text: String,
        latestVersion: String?,
        latestNotes: String = "",
        isLatestKnown: Boolean = false,
    ) {
        mutable.value = mutable.value.copy(
            updateCheckText = text,
            latestVersion = latestVersion,
            updateNotes = latestNotes,
            isLatestKnown = isLatestKnown,
        )
    }
}
