package com.echolink.app.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.toArgb
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import com.echolink.app.AppearanceMode
import com.echolink.app.AppearanceMaterial
import com.echolink.app.FeatureFlags
import com.echolink.app.LinkPhase
import com.echolink.app.ReceiverSettings
import com.echolink.app.ReceiverState
import com.echolink.app.i18n.Tr
import com.echolink.app.onboarding.LocalStrings
import com.echolink.app.onboarding.stringsFor
import kotlinx.collections.immutable.persistentListOf
import ui.feice.mochi.basic.MochiButton
import ui.feice.mochi.basic.MochiButtonStyle
import ui.feice.mochi.basic.MochiDialog
import ui.feice.mochi.basic.MochiDialogAction
import ui.feice.mochi.basic.MochiDialogActionRole
import ui.feice.mochi.basic.MochiDialogScrollContent
import ui.feice.mochi.basic.MochiListTextFieldRow
import ui.feice.mochi.basic.MochiLogView
import ui.feice.mochi.basic.MochiSegmentedControl
import ui.feice.mochi.basic.MochiSurface
import ui.feice.mochi.basic.MochiSwitch
import ui.feice.mochi.basic.MochiTabItem
import ui.feice.mochi.basic.Text
import ui.feice.mochi.icons.MochiLucideIcon
import ui.feice.mochi.list.MochiListCard
import ui.feice.mochi.list.MochiListDefaults
import ui.feice.mochi.list.MochiListRow
import ui.feice.mochi.list.MochiListSection
import ui.feice.mochi.list.MochiListSliderRow
import ui.feice.mochi.list.mochiListDivider
import ui.feice.mochi.navigation.MochiLazyLargeTitleScaffold
import ui.feice.mochi.navigation.MochiTabScaffold
import ui.feice.mochi.navigation.rememberMochiTabScaffoldState
import ui.feice.mochi.picker.MochiSeedPalette
import ui.feice.mochi.theme.MochiTheme
import java.util.Locale

/**
 * 发现新版本时的弹窗。
 *
 * 三个出口，分别对应三种用户意图：
 * - 立即下载：走浏览器（APK 的安装仍由系统确认，应用不静默安装）
 * - 稍后：这次先不更新，下次启动还会提醒
 * - 不再提示此版本：记住**这个版本号**，同一个版本不再弹；发新版仍会弹
 */
@Composable
fun UpdateAvailableDialog(
    version: String,
    notes: String = "",
    onDownload: () -> Unit,
    onLater: () -> Unit,
    onSkipVersion: () -> Unit,
) {
    MochiDialog(
        visible = true,
        onDismissRequest = onLater,
        title = Tr.newVersionTitle(version),
        actions = persistentListOf(
            MochiDialogAction(
                label = Tr.t("不再提示此版本"),
                role = MochiDialogActionRole.Default,
            ) { onSkipVersion() },
            MochiDialogAction(
                label = Tr.t("立即下载"),
                role = MochiDialogActionRole.Primary,
            ) { onDownload() },
            MochiDialogAction(
                label = Tr.t("稍后"),
                role = MochiDialogActionRole.Cancel,
            ),
        ),
    ) {
        UpdateDialogContent(version = version, notes = notes)
    }
}

@Composable
private fun UpdateDialogContent(version: String, notes: String) {
    val context = LocalContext.current
    val currentVersion = remember(context) {
        runCatching {
            context.packageManager.getPackageInfo(context.packageName, 0).versionName
        }.getOrNull() ?: "-"
    }
    val colors = MochiTheme.colorScheme

    MochiDialogScrollContent {
        Text(
            text = Tr.currentVersionLine(currentVersion),
            style = MochiTheme.textStyles.subhead,
            color = colors.onSurface,
        )
        if (notes.isNotBlank()) {
            Spacer(Modifier.height(12.dp))
            Text(
                text = Tr.t("更新内容"),
                style = MochiTheme.textStyles.navTitle,
                color = colors.onSurface,
            )
            Spacer(Modifier.height(4.dp))
            Text(
                text = notes,
                style = MochiTheme.textStyles.subhead,
                color = colors.onSurface,
            )
        }
        Spacer(Modifier.height(10.dp))
        Text(
            text = Tr.t("更新包会用浏览器下载，下载完点开安装即可覆盖，设置和数据都不会丢。"),
            style = MochiTheme.textStyles.footnote,
            color = colors.onSurfaceVariant,
        )
    }
}

@Composable
fun EchoLinkApp(
    state: ReceiverState,
    onStart: () -> Unit,
    onStop: () -> Unit,
    onTestBeep: () -> Unit,
    onConfirmBeep: (Boolean) -> Unit,
    onReopen: () -> Unit,
    onSettingsChange: (ReceiverSettings) -> Unit,
    onCheckUpdate: () -> Unit,
    onOpenDownload: () -> Unit,
    updateDialogVersion: String? = null,
    updateDialogNotes: String = "",
    onDismissUpdateDialog: () -> Unit = {},
    onSkipUpdateVersion: () -> Unit = {},
    onReplayGuide: () -> Unit = {},
) {
    val strings = remember(state.settings.language) { stringsFor(state.settings.language) }
    val tabs = remember(strings) {
        persistentListOf(
            MochiTabItem(
                label = strings.tabHome,
                icon = { tint -> MochiLucideIcon("radio", tint = tint) },
            ),
            MochiTabItem(
                label = strings.tabSettings,
                icon = { tint -> MochiLucideIcon("settings", tint = tint) },
            ),
            MochiTabItem(
                label = strings.tabLog,
                icon = { tint -> MochiLucideIcon("scroll-text", tint = tint) },
            ),
        )
    }
    val tabState = rememberMochiTabScaffoldState()

    CompositionLocalProvider(LocalStrings provides strings) {
        MochiTabScaffold(
            items = tabs,
            state = tabState,
            modifier = Modifier.fillMaxSize(),
        ) { index ->
            when (index) {
                0 -> HomeTab(
                    state = state,
                    onStart = onStart,
                    onStop = onStop,
                    onTestBeep = onTestBeep,
                    onConfirmBeep = onConfirmBeep,
                    onReopen = onReopen,
                )

                1 -> SettingsTab(
                    state = state,
                    onSettingsChange = onSettingsChange,
                    onReplayGuide = onReplayGuide,
                    onCheckUpdate = onCheckUpdate,
                    onOpenDownload = onOpenDownload,
                )

                else -> LogTab(state)
            }
        }

        // 弹窗挂在标签页外面：不参与滚动，检测到就浮在最上层
        if (updateDialogVersion != null) {
            UpdateAvailableDialog(
                version = updateDialogVersion,
                notes = updateDialogNotes,
                onDownload = {
                    onDismissUpdateDialog()
                    onOpenDownload()
                },
                onLater = onDismissUpdateDialog,
                onSkipVersion = onSkipUpdateVersion,
            )
        }
    }
}

/** 连接：状态、水位、播放链路、网络、稳定性。 */
@Composable
private fun HomeTab(
    state: ReceiverState,
    onStart: () -> Unit,
    onStop: () -> Unit,
    onTestBeep: () -> Unit,
    onConfirmBeep: (Boolean) -> Unit,
    onReopen: () -> Unit,
) {
    MochiLazyLargeTitleScaffold(title = LocalStrings.current.appTitle) {
        item(key = "header") {
            HeaderSection(
                state = state,
                onStart = onStart,
                onStop = onStop,
                onTestBeep = onTestBeep,
                onReopen = onReopen,
            )
        }

        if (state.beepPromptVisible) {
            item(key = "beep") { BeepConfirmSection(onConfirmBeep) }
        }

        item(key = "quick-status") { QuickStatusSection(state) }
        item(key = "diagnostics") { DiagnosticsSection(state) }
    }
}

@Composable
private fun QuickStatusSection(state: ReceiverState) {
    val colors = MochiTheme.colorScheme
    val networkOk = state.network.lastArrivalAgeMs < 1000
    val detail = when {
        !state.isRunning -> Tr.t("点“开始接收”，再在电脑端点“启动”。")
        !networkOk -> Tr.t("等待电脑发送音频。确认 PC 端已启动并选中这台手机。")
        state.network.stallEvents > 0 -> Tr.t("网络出现停顿。优先改用 USB 网络共享。")
        state.engine.underrunEvents > 0 -> Tr.t("播放发生欠载。先试 USB；Wi-Fi 下可提高缓冲。")
        else -> Tr.t("音频链路正常。")
    }
    MochiListSection(header = Tr.t("快速状态")) {
        MetricRow(
            label = Tr.t("网络"),
            value = if (networkOk) Tr.t("已连接") else Tr.t("未连接"),
            valueColor = if (networkOk) colors.secondary else colors.tertiary,
            hint = if (networkOk) {
                state.network.senderAddress ?: Tr.t("收到电脑数据")
            } else {
                Tr.t("确认 PC 已启动并选择手机")
            },
        )
        MetricRow(
            label = Tr.t("播放"),
            value = if (networkOk && state.isRunning) Tr.t("运行中") else Tr.t("待机"),
            valueColor = if (networkOk && state.isRunning) colors.secondary else colors.onSurfaceVariant,
            hint = Tr.t("输出延迟") + "  ·  " + String.format(Locale.US, "%.1f ms", state.engine.latencyMs),
        )
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .padding(horizontal = 16.dp, vertical = 12.dp),
        ) {
            Text(
                text = detail,
                style = MochiTheme.textStyles.subhead,
                color = colors.onSurfaceVariant,
            )
            if (state.network.packetsMalformed > 0) {
                Spacer(Modifier.height(6.dp))
                Text(
                    text = Tr.t("收到不兼容数据：请更新 PC 和手机端到相同版本。"),
                    style = MochiTheme.textStyles.footnote,
                    color = colors.error,
                )
            }
        }
    }
}

@Composable
private fun DiagnosticsSection(state: ReceiverState) {
    var expanded by remember { mutableStateOf(false) }
    val colors = MochiTheme.colorScheme
    MochiListSection(header = Tr.t("诊断")) {
        MochiListRow(
            title = if (expanded) Tr.t("收起诊断数据") else Tr.t("查看诊断数据"),
            subtitle = Tr.t("水位、网络、缓冲和稳定性"),
            onClick = { expanded = !expanded },
            chevron = true,
        )
        if (expanded) {
            WaterSection(state)
            StreamSection(state)
            NetworkSection(state)
            StabilitySection(state)
            if (state.paramWarnings.isNotEmpty()) WarningSection(state)
        }
    }
}

/** 设置：地址、端口与各项开关、版本。 */
@Composable
private fun SettingsTab(
    state: ReceiverState,
    onSettingsChange: (ReceiverSettings) -> Unit,
    onReplayGuide: () -> Unit,
    onCheckUpdate: () -> Unit,
    onOpenDownload: () -> Unit,
) {
    MochiLazyLargeTitleScaffold(title = LocalStrings.current.tabSettings) {
        item(key = "appearance") { AppearanceSection(state, onSettingsChange) }
        item(key = "address") { AddressSection(state) }
        item(key = "settings") { SettingsSection(state, onSettingsChange, onReplayGuide) }
        item(key = "update") { UpdateSection(state, onCheckUpdate, onOpenDownload) }
    }
}

/** 外观：深浅色、材质与主题色。改动立即生效并持久化。 */
@Composable
private fun AppearanceSection(
    state: ReceiverState,
    onSettingsChange: (ReceiverSettings) -> Unit,
) {
    val colors = MochiTheme.colorScheme
    val modes = persistentListOf(Tr.t("跟随系统"), Tr.t("浅色"), Tr.t("深色"))
    val materials = persistentListOf(Tr.t("纯色"), Tr.t("毛玻璃"), Tr.t("液态玻璃"))
    val seedColors = remember {
        persistentListOf(
            Color(0xFF64D2FF), // EchoLink 天青（默认）
            Color(0xFF3C7D8C),
            Color(0xFF4A6FA5),
            Color(0xFF6750A4),
            Color(0xFFB0507A),
            Color(0xFFD97757),
            Color(0xFFC08A2B),
        )
    }

    MochiListSection(header = Tr.t("外观")) {
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .mochiListDivider(MochiListDefaults.RowPadding)
                .padding(horizontal = 16.dp, vertical = 14.dp),
        ) {
            Text(
                text = Tr.t("主题"),
                style = MochiTheme.textStyles.body,
                color = colors.onSurface,
            )
            Spacer(Modifier.height(8.dp))
                MochiSegmentedControl(
                    selectedIndex = state.settings.appearance.ordinal,
                    onSelect = { index ->
                        AppearanceMode.entries.getOrNull(index)?.let { mode ->
                            onSettingsChange(state.settings.copy(appearance = mode))
                        }
                    },
                    items = modes,
                    modifier = Modifier.fillMaxWidth(),
                )
            }

            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .mochiListDivider(MochiListDefaults.RowPadding)
                    .padding(horizontal = 16.dp, vertical = 14.dp),
            ) {
                Text(
                    text = Tr.t("材质"),
                    style = MochiTheme.textStyles.body,
                    color = colors.onSurface,
                )
                Spacer(Modifier.height(4.dp))
                Text(
                    text = Tr.t("液态玻璃完整效果需要 Android 13+；旧系统会自动降级。"),
                    style = MochiTheme.textStyles.footnote,
                    color = colors.onSurfaceVariant,
                )
                Spacer(Modifier.height(8.dp))
                MochiSegmentedControl(
                    selectedIndex = state.settings.material.ordinal,
                    onSelect = { index ->
                        AppearanceMaterial.entries.getOrNull(index)?.let { material ->
                            onSettingsChange(state.settings.copy(material = material))
                        }
                    },
                    items = materials,
                    modifier = Modifier.fillMaxWidth(),
                )
            }

            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(horizontal = 16.dp, vertical = 14.dp),
            ) {
                Text(
                    text = Tr.t("主题色"),
                    style = MochiTheme.textStyles.body,
                    color = colors.onSurface,
                )
                Spacer(Modifier.height(10.dp))
                MochiSeedPalette(
                    selected = Color(state.settings.themeColor),
                    onSelect = { picked ->
                        val argb = (picked.toArgb().toLong() and 0xFFFFFFFFL) or 0xFF000000L
                        onSettingsChange(state.settings.copy(themeColor = argb))
                    },
                    seeds = seedColors,
                    custom = true,
                    modifier = Modifier.fillMaxWidth(),
                )
            }
        }
    }

/** 日志：单独一页，别和指标抢地方。 */
@Composable
private fun LogTab(state: ReceiverState) {
    MochiLazyLargeTitleScaffold(title = LocalStrings.current.tabLog) {
        item(key = "log") { LogSection(state) }
    }
}

@Composable
private fun phaseColor(phase: LinkPhase): Color = when (phase) {
    LinkPhase.STREAMING -> MochiTheme.colorScheme.secondary
    LinkPhase.LISTENING -> MochiTheme.colorScheme.tertiary
    LinkPhase.REOPENING -> MochiTheme.colorScheme.primary
    LinkPhase.FAULT -> MochiTheme.colorScheme.error
    LinkPhase.STOPPED -> MochiTheme.colorScheme.outline
}

@Composable
private fun phaseLabel(phase: LinkPhase): String = Tr.t(
    when (phase) {
        LinkPhase.STREAMING -> "流式中"
        LinkPhase.LISTENING -> "等待数据"
        LinkPhase.REOPENING -> "重开中"
        LinkPhase.FAULT -> "故障"
        LinkPhase.STOPPED -> "已停止"
    },
)

@Composable
private fun HeaderSection(
    state: ReceiverState,
    onStart: () -> Unit,
    onStop: () -> Unit,
    onTestBeep: () -> Unit,
    onReopen: () -> Unit,
) {
    val colors = MochiTheme.colorScheme

    MochiListCard(modifier = Modifier.fillMaxWidth()) {
        Column(Modifier.fillMaxWidth().padding(16.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                StatusPill(
                    text = phaseLabel(state.phase),
                    color = phaseColor(state.phase),
                )
                Spacer(Modifier.width(10.dp))
                Text(
                    text = state.statusText,
                    style = MochiTheme.textStyles.subhead,
                    color = colors.onSurfaceVariant,
                )
            }

            Spacer(Modifier.height(12.dp))

            Row(verticalAlignment = Alignment.Bottom) {
                Text(
                    text = String.format(Locale.US, "%.1f", state.engine.waterMs),
                    style = MochiTheme.textStyles.displaySmall.copy(fontFamily = FontFamily.Monospace),
                    color = phaseColor(state.phase),
                )
                Spacer(Modifier.width(6.dp))
                Text(
                    text = Tr.waterSummary(
                        String.format(Locale.US, "%.1f", state.engine.waterMs),
                        String.format(Locale.US, "%.1f", state.targetWaterMs),
                    ),
                    style = MochiTheme.textStyles.subhead,
                    color = colors.onSurfaceVariant,
                    modifier = Modifier.padding(bottom = 8.dp),
                )
            }

            Spacer(Modifier.height(14.dp))

            MochiButton(
                onClick = if (state.isRunning) onStop else onStart,
                modifier = Modifier.fillMaxWidth(),
            ) {
                Text(if (state.isRunning) LocalStrings.current.btnStop else LocalStrings.current.btnStartReceive)
            }

            Spacer(Modifier.height(8.dp))

            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                MochiButton(
                    onClick = onTestBeep,
                    style = MochiButtonStyle.Outlined,
                    modifier = Modifier.weight(1f),
                    minHeight = 40.dp,
                    contentPadding = PaddingValues(horizontal = 10.dp, vertical = 8.dp),
                ) {
                    Text(Tr.t("测试音"))
                }
                MochiButton(
                    onClick = onReopen,
                    enabled = state.isRunning,
                    style = MochiButtonStyle.Outlined,
                    modifier = Modifier.weight(1f),
                    minHeight = 40.dp,
                    contentPadding = PaddingValues(horizontal = 10.dp, vertical = 8.dp),
                ) {
                    Text(Tr.t("重开流"))
                }
            }
        }
    }
}

@Composable
private fun BeepConfirmSection(onConfirmBeep: (Boolean) -> Unit) {
    val colors = MochiTheme.colorScheme

    MochiSurface(
        modifier = Modifier.fillMaxWidth(),
        shape = MochiTheme.shapes.large,
        color = colors.primaryContainer,
        contentColor = colors.onPrimaryContainer,
    ) {
        Column(Modifier.fillMaxWidth().padding(16.dp)) {
            Text(
                text = Tr.t("刚才那声 1 kHz 提示音，你听到了吗？"),
                style = MochiTheme.textStyles.navTitle,
                color = colors.onPrimaryContainer,
            )
            Spacer(Modifier.height(6.dp))
            Text(
                text = Tr.t("这是发现“被静默重路由到蓝牙/其他输出”的唯一务实手段——API 层检测不到，只能靠耳朵。"),
                style = MochiTheme.textStyles.footnote,
                color = colors.onPrimaryContainer,
            )
            Spacer(Modifier.height(10.dp))
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                MochiButton(
                    onClick = { onConfirmBeep(true) },
                    modifier = Modifier.weight(1f),
                ) {
                    Text(Tr.t("听到了"))
                }
                MochiButton(
                    onClick = { onConfirmBeep(false) },
                    style = MochiButtonStyle.Outlined,
                    modifier = Modifier.weight(1f),
                ) {
                    Text(Tr.t("没听到"))
                }
            }
        }
    }
}

@Composable
private fun WaterSection(state: ReceiverState) {
    val colors = MochiTheme.colorScheme

    MochiListSection(header = LocalStrings.current.sectionWater) {
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .mochiListDivider(MochiListDefaults.RowPadding)
                .padding(horizontal = 16.dp, vertical = 12.dp),
        ) {
            WaterSparkline(
                history = state.waterHistory,
                targetMs = state.targetWaterMs.toFloat(),
            )
        }
        MetricRow(
            "水位最低值（1 s 窗口）",
            String.format(Locale.US, "%.2f ms", state.waterMinMs),
            valueColor = if (state.waterMinMs < state.targetWaterMs * 0.6 && state.targetWaterMs > 0) {
                colors.error
            } else {
                colors.onSurface
            },
            hint = "闭环控制量",
        )
        // 同窗口的平均值：与上面的最小值严格同批样本，不会再出现 min > avg
        MetricRow(
            "水位平均值（1 s 窗口）",
            String.format(Locale.US, "%.2f ms", state.waterAvgMs),
            hint = "与上一行同批样本",
        )
        // 回调入口水位的历史最低：原生累计口径，是“读端到底见过多干”的可靠值
        MetricRow(
            "水位历史最低（回调入口）",
            String.format(Locale.US, "%.2f ms", state.waterSessionMinMs),
            hint = "原生累计，不会重置",
        )
        MetricRow("当前水位", String.format(Locale.US, "%.2f ms", state.engine.waterMs))
        MetricRow("目标（低谷）", String.format(Locale.US, "%.2f ms", state.targetWaterMs))
        // 音量由 PC 端滑条控制，这里只做回显：能对上就说明控制包真的到了
        MetricRow(
            "手机音量",
            String.format(Locale.US, "%d %%", Math.round(state.gain * 100f)),
            hint = "由 PC 端滑条控制",
        )
        MetricRow(
            "重采样比率",
            String.format(Locale.US, "%+.4f %%", (state.engine.ratio - 1.0) * 100.0),
            hint = "限 ±0.1%",
        )
        MetricRow("链路抖动 P50", String.format(Locale.US, "%.2f ms", state.jitterP50Ms))
        MetricRow("链路抖动 P99", String.format(Locale.US, "%.2f ms", state.jitterP99Ms), hint = "仅展示")
    }
}

@Composable
private fun StreamSection(state: ReceiverState) {
    val colors = MochiTheme.colorScheme

    MochiListSection(header = LocalStrings.current.sectionPlayback) {
        MetricRow("采样率", "${state.engine.sampleRate} Hz")
        MetricRow("声道", "${state.engine.channels}")
        MetricRow("burst", Tr.frames(state.engine.framesPerBurst))
        MetricRow(
            "Oboe 缓冲",
            Tr.buffered(state.engine.bufferSizeFrames, String.format(Locale.US, "%.1f", state.engine.bufferMs)),
            valueColor = if (state.bufferBursts <= 2) colors.secondary else colors.tertiary,
            hint = "${state.bufferBursts} burst",
        )
        MetricRow(
            "MMAP",
            when {
                state.engine.mmapUsed -> Tr.t("正在使用")
                state.engine.mmapSupported -> Tr.t("支持但未使用")
                else -> Tr.t("设备不支持")
            },
            valueColor = if (state.engine.mmapUsed) colors.secondary else colors.tertiary,
            hint = "绕开混音层的关键",
        )
        MetricRow(
            "回调帧数上限",
            if (state.engine.maxCallbackFrames > 0) Tr.frames(state.engine.maxCallbackFrames) else "-",
            hint = "应 ≤ burst",
        )
        MetricRow(
            "回调间隔峰值",
            if (state.engine.schedGapMaxMs > 0) {
                String.format(Locale.US, "%.1f ms", state.engine.schedGapMaxMs)
            } else {
                "-"
            },
            valueColor = if (state.engine.schedGapMaxMs > state.engine.bufferMs && state.engine.bufferMs > 0) {
                colors.error
            } else {
                colors.onSurface
            },
            hint = "剔除开流停顿",
        )
        MetricRow(
            "共享模式",
            state.engine.sharingModeText,
            valueColor = if (state.engine.exclusive) colors.secondary else colors.tertiary,
        )
        val exclusiveFailure = state.engine.exclusiveFailureText
        if (exclusiveFailure != null) {
            MetricRow("独占失败", exclusiveFailure, valueColor = colors.tertiary)
        }
        MetricRow("开流尝试", Tr.times(state.engine.openAttempts), hint = "独占 48k → 独占原生 → 共享")
        MetricRow("输出延迟", String.format(Locale.US, "%.2f ms", state.engine.latencyMs))
        MetricRow("开流代数", "${state.engine.streamGeneration}", hint = Tr.reopens(state.reopenCount))
        MetricRow(
            "回调最大间隔",
            String.format(Locale.US, "%.2f ms", state.engine.maxCallbackGapMs),
            valueColor = if (state.engine.maxCallbackGapMs > 100) colors.error else colors.onSurface,
        )
        val lastReason = state.lastReopenReason
        if (lastReason != null) {
            MetricRow("最近重开原因", lastReason)
        }
    }
}

@Composable
private fun NetworkSection(state: ReceiverState) {
        val net = state.network
    val colors = MochiTheme.colorScheme

    MochiListSection(header = LocalStrings.current.sectionNetwork) {
        MetricRow("发送端", net.senderAddress ?: Tr.t("尚未收到数据"))
        MetricRow("收包", "${net.packetsReceived}")
        MetricRow("收包速率", Tr.packetsPerSecond(String.format(Locale.US, "%.1f", net.packetsPerSecond)))
        MetricRow(
            "丢包",
            "${net.packetsLost}",
            valueColor = if (net.packetsLost > 0) colors.tertiary else colors.onSurface,
        )
        MetricRow("乱序", "${net.packetsOutOfOrder}")
        MetricRow(
            "畸形包",
            "${net.packetsMalformed}",
            valueColor = if (net.packetsMalformed > 0) colors.error else colors.onSurface,
        )
        MetricRow("时间线跳变", "${net.sampleCountJumps}", hint = "丢包/乱序或发送端重启")

        // 成串停顿：WiFi 热点不稳时最直接的证据，抖动直方图看不出来
        MetricRow(
            Tr.stallLabel(),
            Tr.stallValue(net.stallEvents, net.stallMaxMs),
            valueColor = if (net.stallEvents > 0) colors.error else colors.onSurface,
            hint = if (net.stallEvents > 0) Tr.t("优先改用 USB 网络共享；Wi-Fi 热点请尝试 2.4 GHz。") else null,
        )
        MetricRow(Tr.catchUpLabel(), Tr.catchUpValue(net.catchUpEvents))
        MetricRow(
            "最后一包距今",
            if (net.lastArrivalAgeMs == Long.MAX_VALUE) "—" else "${net.lastArrivalAgeMs} ms",
        )
    }
}

@Composable
private fun StabilitySection(state: ReceiverState) {
    val e = state.engine
    val colors = MochiTheme.colorScheme

    MochiListSection(header = LocalStrings.current.sectionStability) {
        MetricRow(
            "欠载次数",
            "${e.underrunEvents}",
            valueColor = if (e.underrunEvents > 0) colors.error else colors.onSurface,
        )
        MetricRow("欠载补静音", Tr.frames(e.underrunFrames))
        // 两个不同事件必须分开看：读端饥饿是“我们的环没料”（多半是网络洞），
        // xrun 是“回调没赶上”（调度问题）。混在一起会误判因果。
        MetricRow(
            "├ 读端饥饿",
            Tr.frames(e.readStarveFrames),
            hint = "环里没数据，多半是网络成串丢包",
        )
        MetricRow(
            "└ 硬件 xrun",
            if (e.xRunCount < 0) Tr.t("不可用") else Tr.times(e.xRunCount),
            hint = if (e.xRunCount < 0) "本设备未提供 getXRunCount" else "回调迟到，调度问题",
        )
        MetricRow("启动垫水位", Tr.frames(e.prefillFrames), hint = "不计欠载")
        MetricRow("积压丢帧", Tr.times(e.dropEvents) + " / " + Tr.frames(e.dropFrames))
        MetricRow("缺包补静音", Tr.frames(e.silenceFilledFrames))
        MetricRow("时间线重建", Tr.times(e.resyncEvents))
        MetricRow("环缓冲溢出", Tr.frames(e.overflowDrops))
        MetricRow("已播放", String.format(Locale.US, "%.1f s", e.framesPlayed / 48000.0))
        MetricRow("回调次数", "${e.callbackCount}")
    }
}

@Composable
private fun WarningSection(state: ReceiverState) {
    val error = MochiTheme.colorScheme.error

    MochiListSection(header = Tr.t("参数核对")) {
        Column(
            modifier = Modifier.fillMaxWidth().padding(16.dp),
            verticalArrangement = Arrangement.spacedBy(4.dp),
        ) {
            state.paramWarnings.forEach { warning ->
                Text(
                    text = "• $warning",
                    style = MochiTheme.textStyles.footnote,
                    color = error,
                )
            }
        }
    }
}

@Composable
private fun AddressSection(state: ReceiverState) {
    MochiListSection(
        header = LocalStrings.current.sectionAddress,
        footer = Tr.listeningPort(state.settings.port),
    ) {
        if (state.localAddresses.isEmpty()) {
            MochiListRow(title = Tr.t("未检测到可用 IPv4 地址"))
        } else {
            state.localAddresses.forEach { address ->
                MochiListRow(
                    title = address,
                    leading = { MochiLucideIcon("server", size = 20.dp) },
                )
            }
        }
    }
}

@Composable
private fun SettingsSection(
    state: ReceiverState,
    onSettingsChange: (ReceiverSettings) -> Unit,
    onReplayGuide: () -> Unit,
) {
    var portText by remember(state.settings.port) { mutableStateOf(state.settings.port.toString()) }
    var manualTarget by remember(state.settings.manualTargetWaterMs) {
        mutableStateOf(state.settings.manualTargetWaterMs.toFloat())
    }
    val colors = MochiTheme.colorScheme

    MochiListSection(
        header = LocalStrings.current.sectionSettings,
        footer = Tr.t("端口与独占模式的改动在下次“开始接收”时生效。"),
    ) {
        // 上行麦克风暂时关闭（见 FeatureFlags），整块不显示；代码保留，开关打开后回来。
        if (FeatureFlags.MicUplink) {
            ToggleRow(
                label = LocalStrings.current.sectionMic,
                hint = "需要重启接收才生效；PC 端要选虚拟麦克风（如 CABLE Input）",
                checked = state.settings.micEnabled,
                enabled = true,
            ) { onSettingsChange(state.settings.copy(micEnabled = it)) }

            if (state.micRunning) {
                MetricRow("上行已发送", Tr.packets(state.micPackets), hint = state.micSource)
                MetricRow(
                    "上行电平",
                    String.format(Locale.US, "%.3f", state.micPeak),
                    hint = if (state.micDuckGain < 1.0f) "已压低 20 dB" else "正常",
                )
            } else if (state.settings.micEnabled && state.isRunning) {
                Column(
                    modifier = Modifier
                        .fillMaxWidth()
                        .mochiListDivider(MochiListDefaults.RowPadding)
                        .padding(horizontal = 16.dp, vertical = 12.dp),
                ) {
                    Text(
                        text = Tr.t("上行麦克风未运行：") + (state.micError ?: "-"),
                        style = MochiTheme.textStyles.subhead,
                        color = colors.error,
                    )
                }
            }

            if (state.settings.micEnabled) {
                // 采集链路与平台音频处理。改任意一项都会重开麦克风（平台 effect 绑在会话上）。
                ToggleRow(
                    label = "语音链路（VOICE_COMMUNICATION）",
                    hint = "关闭后拿到原始信号，但也就没有回声消除了",
                    checked = state.settings.micVoiceMode,
                    enabled = true,
                ) { onSettingsChange(state.settings.copy(micVoiceMode = it)) }
                ToggleRow(
                    label = "回声消除（AEC）",
                    hint = if (state.settings.micVoiceMode) {
                        "消除手机扬声器放出来的回声；生效后不再压低你的声音"
                    } else {
                        "需要先打开语音链路"
                    },
                    checked = state.settings.micAec && state.settings.micVoiceMode,
                    enabled = state.settings.micVoiceMode,
                ) { onSettingsChange(state.settings.copy(micAec = it)) }
                ToggleRow(
                    label = "降噪（NS）",
                    hint = "压掉稳定底噪，对风扇声、电流声有效",
                    checked = state.settings.micNs,
                    enabled = true,
                ) { onSettingsChange(state.settings.copy(micNs = it)) }
                ToggleRow(
                    label = "自动增益（AGC）",
                    hint = "默认关闭：它会把底噪一起抬起来",
                    checked = state.settings.micAgc,
                    enabled = true,
                ) { onSettingsChange(state.settings.copy(micAgc = it)) }
            }
        }

        MochiListRow(
            title = Tr.t("独占模式（拿不到会自动回退共享）"),
            trailing = {
                MochiSwitch(
                    checked = state.settings.requestExclusive,
                    onCheckedChange = { onSettingsChange(state.settings.copy(requestExclusive = it)) },
                )
            },
        )

        // 音频用途：决定厂商 DSP 走哪条处理链。多扬声器设备（带分频/低音管理）
        // 只有高音出声时，第一件事就是换这里试。
        ToggleRow(
            label = "按「媒体 / 音乐」播放",
            hint = "关掉会按「游戏」声明。多扬声器设备低音单元不出声时，两个都试一下",
            checked = state.settings.mediaUsage,
            enabled = true,
        ) { onSettingsChange(state.settings.copy(mediaUsage = it)) }

        MochiListRow(
            title = Tr.t("自动目标水位"),
            trailing = {
                MochiSwitch(
                    checked = state.settings.autoTargetWater,
                    onCheckedChange = { onSettingsChange(state.settings.copy(autoTargetWater = it)) },
                )
            },
        )

        if (!state.settings.autoTargetWater) {
            MochiListSliderRow(
                value = manualTarget,
                onValueChange = { manualTarget = it },
                modifier = Modifier.fillMaxWidth(),
                valueRange = 10f..60f,
                steps = 49,
                title = Tr.manualTarget(manualTarget.toInt()),
                onValueChangeFinished = {
                    onSettingsChange(state.settings.copy(manualTargetWaterMs = manualTarget.toInt()))
                },
            )
        }

        MochiListTextFieldRow(
            value = portText,
            onValueChange = { input ->
                portText = input.filter { it.isDigit() }.take(5)
                portText.toIntOrNull()?.let { port ->
                    if (port in 1024..65535) {
                        onSettingsChange(state.settings.copy(port = port))
                    }
                }
            },
            label = Tr.t("UDP 端口"),
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
            singleLine = true,
        )

        MochiListRow(
            title = Tr.t("保持屏幕常亮"),
            trailing = {
                MochiSwitch(
                    checked = state.settings.keepScreenOn,
                    onCheckedChange = { onSettingsChange(state.settings.copy(keepScreenOn = it)) },
                )
            },
        )

        MochiListRow(
            title = LocalStrings.current.settingsReplayGuide,
            onClick = onReplayGuide,
            chevron = true,
        )
    }
}

/**
 * 版本自检。只提示、不自动安装：APK 由浏览器下载后由用户手动安装。
 */
@Composable
private fun UpdateSection(
    state: ReceiverState,
    onCheckUpdate: () -> Unit,
    onOpenDownload: () -> Unit,
) {
    val context = LocalContext.current
    val currentVersion = remember(context) {
        runCatching {
            context.packageManager.getPackageInfo(context.packageName, 0).versionName
        }.getOrNull() ?: "-"
    }
    val colors = MochiTheme.colorScheme

    Column(Modifier.fillMaxWidth()) {
        MochiListSection(header = LocalStrings.current.sectionVersion) {
            MochiListRow(
                title = Tr.currentVersionShort(currentVersion),
                subtitle = if (state.updateCheckText.isBlank()) Tr.t("尚未检查") else state.updateCheckText,
                trailing = {
                    MochiButton(
                        onClick = onCheckUpdate,
                        style = MochiButtonStyle.Tonal,
                        minHeight = 36.dp,
                        contentPadding = PaddingValues(horizontal = 12.dp, vertical = 6.dp),
                    ) {
                        Text(Tr.t("检查更新"))
                    }
                },
            )
        }

        // 新版本的「更新内容」：弹窗点「稍后」后仍能在这里回看，不必再等一次检查
        if (state.updateNotes.isNotBlank()) {
            Spacer(Modifier.height(12.dp))
            MochiListSection(header = Tr.t("更新内容")) {
                Column(Modifier.fillMaxWidth().padding(16.dp)) {
                    Text(
                        text = state.updateNotes,
                        style = MochiTheme.textStyles.footnote,
                        color = colors.onSurfaceVariant,
                    )
                }
            }
        }

        // 已确认当前就是最新版时隐藏下载按钮；有新版本、未检查或检查失败时仍保留入口。
        if (state.latestVersion != null || !state.isLatestKnown) {
            Spacer(Modifier.height(12.dp))
            MochiButton(
                onClick = onOpenDownload,
                modifier = Modifier.fillMaxWidth(),
            ) {
                val latest = state.latestVersion
                Text(if (latest != null) Tr.downloadVersion(latest) else Tr.t("下载最新版"))
            }
        }
    }
}

@Composable
private fun LogSection(state: ReceiverState) {
    val colors = MochiTheme.colorScheme

    Column(Modifier.fillMaxWidth()) {
        // 日志是技术排查用的，刻意只保留中文；这里明说，避免用户以为是漏翻译
        Text(
            text = Tr.logNote() + " · ${state.log.size}",
            style = MochiTheme.textStyles.footnote,
            color = colors.onSurfaceVariant,
            modifier = Modifier.padding(horizontal = 4.dp),
        )
        Spacer(Modifier.height(10.dp))

        val tail = state.log.takeLast(14)
        if (tail.isEmpty()) {
            MochiListSection {
                Column(Modifier.fillMaxWidth().padding(16.dp)) {
                    Text(
                        text = "—",
                        style = MochiTheme.textStyles.footnote,
                        color = colors.onSurfaceVariant,
                    )
                }
            }
        } else {
            MochiLogView(
                lines = persistentListOf(*tail.toTypedArray()),
                modifier = Modifier.fillMaxWidth().heightIn(max = 360.dp),
                followTail = true,
            )
        }
    }
}
