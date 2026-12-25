package com.echolink.app.onboarding

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.systemBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.pager.HorizontalPager
import androidx.compose.foundation.pager.rememberPagerState
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.unit.dp
import com.echolink.app.net.UsbTetherDetector
import kotlinx.coroutines.delay
import ui.feice.mochi.basic.MochiButton
import ui.feice.mochi.basic.MochiButtonStyle
import ui.feice.mochi.basic.MochiSurface
import ui.feice.mochi.basic.Text
import ui.feice.mochi.icons.MochiLucideIcon
import ui.feice.mochi.list.MochiListCard
import ui.feice.mochi.list.MochiListDefaults
import ui.feice.mochi.list.MochiListRow
import ui.feice.mochi.list.MochiListSection
import ui.feice.mochi.list.mochiListDivider
import ui.feice.mochi.theme.MochiTheme

/** 语言 / 介绍 / 连接 —— 三页，够用就好。 */
private const val PageWelcome = 0
private const val PageIntro = 1
private const val PageConnect = 2
private const val PageCount = 3

/** 超过这个时长还没检测到 USB，就给一个“手动继续”的出口。 */
private const val ManualFallbackAfterMs = 10_000L

/**
 * 首次启动的引导。
 *
 * 三个设计上的坑，都是踩过之后改的：
 * - **不要**用 `verticalScroll` + `Arrangement.Center` + `fillMaxSize` 组合：
 *   内容一旦超过一屏，居中会把顶部裁掉，表现为“只剩序号、文字不见了”。
 *   现在一律顶对齐 + 滚动。
 * - **不要**画页指示圆点：用户反馈“那三个点是什么鬼”，去掉了，用顶部的「1 / 3」和按钮表达进度。
 * - 最后页要求真实检测到 USB，但**超时后给手动出口**、且「跳过引导」始终可用：
 *   检测逻辑再准也会有认不出的机型，不能让用户被卡死在引导里。
 */
@Composable
fun OnboardingScreen(
    initialLanguage: AppLanguage,
    onLanguageChange: (AppLanguage) -> Unit,
    onFinish: () -> Unit,
) {
    var language by remember { mutableStateOf(initialLanguage) }
    val strings = remember(language) { stringsFor(language) }
    val pagerState = rememberPagerState(initialPage = 0) { PageCount }
    val colors = MochiTheme.colorScheme

    var usbConnected by remember { mutableStateOf(false) }
    var interfaces by remember { mutableStateOf(emptyList<UsbTetherDetector.InterfaceInfo>()) }
    var waitedMs by remember { mutableStateOf(0L) }

    // 只在最后一页轮询；离开就停
    LaunchedEffect(pagerState.currentPage) {
        if (pagerState.currentPage != PageConnect) {
            return@LaunchedEffect
        }

        waitedMs = 0L
        while (true) {
            usbConnected = UsbTetherDetector.isConnected()
            interfaces = UsbTetherDetector.listInterfaces()
            delay(700)
            if (!usbConnected) {
                waitedMs += 700
            }
        }
    }

    val manualFallback = !usbConnected && waitedMs >= ManualFallbackAfterMs

    Column(
        Modifier
            .fillMaxSize()
            .background(colors.background)
            .systemBarsPadding(),
    ) {
        // 顶栏：品牌 + 进度 + 跳过。品牌标记和进度胶囊都用 Mochi 表面绘制。
        Row(
            Modifier
                .fillMaxWidth()
                .padding(start = 20.dp, end = 12.dp, top = 8.dp, bottom = 4.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            MochiSurface(
                shape = MochiTheme.shapes.full,
                color = colors.primaryContainer,
                contentColor = colors.onPrimaryContainer,
                modifier = Modifier.size(32.dp),
            ) {
                MochiLucideIcon(
                    name = "audio-lines",
                    modifier = Modifier.align(Alignment.Center),
                    tint = colors.onPrimaryContainer,
                    size = 18.dp,
                )
            }
            Spacer(Modifier.width(10.dp))
            Text(
                text = "EchoLink",
                style = MochiTheme.textStyles.navTitle,
                color = colors.onSurface,
            )
            Spacer(Modifier.weight(1f))
            MochiSurface(
                shape = MochiTheme.shapes.full,
                color = colors.surfaceContainerHigh,
                contentColor = colors.onSurfaceVariant,
            ) {
                Text(
                    text = "${pagerState.currentPage + 1} / $PageCount",
                    modifier = Modifier.padding(horizontal = 10.dp, vertical = 5.dp),
                    style = MochiTheme.textStyles.labelSmall,
                    color = colors.onSurfaceVariant,
                )
            }
            Spacer(Modifier.width(4.dp))
            MochiButton(
                onClick = onFinish,
                style = MochiButtonStyle.Text,
                minHeight = 36.dp,
                contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp),
            ) {
                Text(strings.skip)
            }
        }

        HorizontalPager(
            state = pagerState,
            modifier = Modifier.weight(1f),
        ) { page ->
            when (page) {
                PageWelcome -> WelcomePage(
                    strings = strings,
                    selected = language,
                    onSelect = { picked ->
                        language = picked
                        onLanguageChange(picked)
                    },
                )

                PageIntro -> IntroPage(strings)

                else -> ConnectPage(
                    strings = strings,
                    connected = usbConnected,
                    interfaces = interfaces,
                )
            }
        }

        // 底部操作条：返回 / 下一步（或开始使用）。按钮高度统一 48dp。
        Row(
            Modifier
                .fillMaxWidth()
                .padding(horizontal = 20.dp, vertical = 12.dp),
            horizontalArrangement = Arrangement.spacedBy(10.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            if (pagerState.currentPage > 0) {
                MochiButton(
                    onClick = { pagerState.requestScrollToPage(pagerState.currentPage - 1) },
                    style = MochiButtonStyle.Outlined,
                    minHeight = 48.dp,
                    contentPadding = PaddingValues(horizontal = 18.dp, vertical = 10.dp),
                ) {
                    Text(strings.back)
                }
            }

            Spacer(Modifier.weight(1f))

            if (pagerState.currentPage == PageConnect) {
                MochiButton(
                    onClick = onFinish,
                    enabled = usbConnected || manualFallback,
                    minHeight = 48.dp,
                ) {
                    Text(
                        if (manualFallback) strings.connectManualContinue else strings.start,
                        maxLines = 1,
                    )
                }
            } else {
                MochiButton(
                    onClick = { pagerState.requestScrollToPage(pagerState.currentPage + 1) },
                    minHeight = 48.dp,
                ) {
                    Text(strings.next)
                }
            }
        }
    }
}

/** 所有页面的统一滚动容器：顶对齐，绝不居中裁内容。 */
@Composable
private fun ScrollPage(content: @Composable () -> Unit) {
    Column(
        Modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(horizontal = 20.dp)
            .padding(top = 8.dp, bottom = 24.dp),
    ) {
        content()
    }
}

@Composable
private fun PageTitle(text: String) {
    Text(
        text = text,
        style = MochiTheme.textStyles.headlineSmall,
        color = MochiTheme.colorScheme.onSurface,
    )
    Spacer(Modifier.height(8.dp))
}

@Composable
private fun BodyText(text: String, color: Color = MochiTheme.colorScheme.onSurfaceVariant) {
    Text(
        text = text,
        style = MochiTheme.textStyles.body,
        color = color,
    )
}

@Composable
private fun WelcomePage(strings: Strings, selected: AppLanguage, onSelect: (AppLanguage) -> Unit) {
    val colors = MochiTheme.colorScheme

    ScrollPage {
        // 欢迎主卡：主题色容器 + 图标 + 大标题，第一眼就有品牌感
        MochiSurface(
            modifier = Modifier.fillMaxWidth(),
            shape = MochiTheme.shapes.extraLarge,
            color = colors.primaryContainer,
            contentColor = colors.onPrimaryContainer,
        ) {
            Column(Modifier.fillMaxWidth().padding(20.dp)) {
                MochiSurface(
                    shape = MochiTheme.shapes.large,
                    color = colors.primary,
                    contentColor = colors.onPrimary,
                    modifier = Modifier.size(44.dp),
                ) {
                    MochiLucideIcon(
                        name = "audio-lines",
                        modifier = Modifier.align(Alignment.Center),
                        tint = colors.onPrimary,
                        size = 24.dp,
                    )
                }
                Spacer(Modifier.height(14.dp))
                Text(
                    text = strings.welcomeTitle,
                    style = MochiTheme.textStyles.largeTitle,
                    color = colors.onPrimaryContainer,
                )
                Spacer(Modifier.height(8.dp))
                Text(
                    text = strings.welcomeBody,
                    style = MochiTheme.textStyles.body,
                    color = colors.onPrimaryContainer.copy(alpha = 0.86f),
                )
            }
        }

        Spacer(Modifier.height(24.dp))

        MochiListSection(header = strings.languageTitle) {
            AppLanguage.entries.forEach { language ->
                MochiListRow(
                    title = language.nativeName,
                    checked = language == selected,
                    onClick = { onSelect(language) },
                )
            }
        }
    }
}

/** 第 2 页：把原来两页介绍合成一页（用户反馈分成两页太啰嗦）。 */
@Composable
private fun IntroPage(strings: Strings) {
    ScrollPage {
        PageTitle(strings.intro1Title)
        BodyText(strings.intro1Body)
        Spacer(Modifier.height(12.dp))
        FeatureList(
            items = strings.intro1Bullets,
            icons = listOf("audio-lines", "volume-2", "usb"),
        )

        Spacer(Modifier.height(24.dp))

        PageTitle(strings.intro2Title)
        BodyText(strings.intro2Body)
        Spacer(Modifier.height(12.dp))
        FeatureList(
            items = strings.intro2Bullets,
            icons = listOf("audio-waveform", "server", "timer"),
        )
    }
}

/** 带图标的要点列表：完整换行显示，不用单行标题的列表行，避免长句被截断。 */
@Composable
private fun FeatureList(items: List<String>, icons: List<String>) {
    val colors = MochiTheme.colorScheme
    MochiListSection {
        items.forEachIndexed { index, item ->
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .mochiListDivider(MochiListDefaults.RowPadding)
                    .padding(horizontal = 16.dp, vertical = 12.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                MochiSurface(
                    shape = MochiTheme.shapes.medium,
                    color = colors.primaryContainer,
                    contentColor = colors.onPrimaryContainer,
                    modifier = Modifier.size(32.dp),
                ) {
                    MochiLucideIcon(
                        name = icons.getOrElse(index) { "check" },
                        modifier = Modifier.align(Alignment.Center),
                        tint = colors.onPrimaryContainer,
                        size = 18.dp,
                    )
                }
                Spacer(Modifier.width(12.dp))
                Text(
                    text = item,
                    modifier = Modifier.weight(1f),
                    style = MochiTheme.textStyles.body,
                    color = colors.onSurface,
                )
            }
        }
    }
}

@Composable
private fun ConnectPage(
    strings: Strings,
    connected: Boolean,
    interfaces: List<UsbTetherDetector.InterfaceInfo>,
) {
    val colors = MochiTheme.colorScheme
    val statusColor = if (connected) colors.secondary else colors.onSurfaceVariant
    val statusContainer = if (connected) colors.secondaryContainer else colors.surfaceContainerHigh
    val statusContent = if (connected) colors.onSecondaryContainer else colors.onSurfaceVariant

    ScrollPage {
        PageTitle(strings.connectTitle)
        BodyText(strings.connectBody)
        Spacer(Modifier.height(14.dp))

        // 给“不知道 USB 线是什么”的人一句人话
        MochiListCard {
            Row(
                modifier = Modifier.fillMaxWidth().padding(16.dp),
                verticalAlignment = Alignment.Top,
            ) {
                MochiLucideIcon(
                    name = "usb",
                    tint = colors.primary,
                    size = 22.dp,
                )
                Spacer(Modifier.width(12.dp))
                Text(
                    text = strings.connectCableHint,
                    modifier = Modifier.weight(1f),
                    style = MochiTheme.textStyles.subhead,
                    color = colors.onSurface,
                )
            }
        }

        Spacer(Modifier.height(18.dp))

        // 步骤：序号画成圆角方块，文字紧挨着，长步骤完整换行
        MochiListSection {
            strings.connectSteps.forEachIndexed { index, step ->
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .mochiListDivider(MochiListDefaults.RowPadding)
                        .padding(horizontal = 16.dp, vertical = 11.dp),
                ) {
                    Box(Modifier.padding(top = 1.dp)) {
                        MochiSurface(
                            shape = MochiTheme.shapes.medium,
                            color = colors.primary,
                            contentColor = colors.onPrimary,
                            modifier = Modifier.size(28.dp),
                        ) {
                            Text(
                                text = "${index + 1}",
                                modifier = Modifier.align(Alignment.Center),
                                style = MochiTheme.textStyles.labelMedium,
                                color = colors.onPrimary,
                            )
                        }
                    }
                    Spacer(Modifier.width(12.dp))
                    Text(
                        text = step,
                        modifier = Modifier.weight(1f),
                        style = MochiTheme.textStyles.body,
                        color = colors.onSurface,
                    )
                }
            }
        }

        Spacer(Modifier.height(18.dp))

        // 实时状态卡：连接成功用 secondaryContainer，等待中用表面容器
        MochiSurface(
            modifier = Modifier.fillMaxWidth(),
            shape = MochiTheme.shapes.large,
            color = statusContainer,
            contentColor = statusContent,
        ) {
            Column(Modifier.fillMaxWidth().padding(16.dp)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    MochiLucideIcon(
                        name = if (connected) "circle-check" else "usb",
                        tint = statusColor,
                        size = 22.dp,
                    )
                    Spacer(Modifier.width(10.dp))
                    Text(
                        text = if (connected) strings.connectDetected else strings.connectWaiting,
                        modifier = Modifier.weight(1f),
                        style = MochiTheme.textStyles.navTitle,
                        color = statusColor,
                    )
                }
                if (!connected) {
                    Spacer(Modifier.height(8.dp))
                    Text(
                        text = strings.connectNextBlocked,
                        style = MochiTheme.textStyles.footnote,
                        color = statusContent,
                    )
                }
            }
        }

        // 把当前网卡列出来：检测不到时，这行文字就是唯一能帮上忙的线索
        if (!connected && interfaces.isNotEmpty()) {
            Spacer(Modifier.height(14.dp))
            MochiListSection(header = strings.connectInterfacesLabel) {
                interfaces.forEach { info ->
                    MochiListRow(
                        title = info.name,
                        value = info.ipv4 ?: "-",
                        leading = { MochiLucideIcon("wifi", size = 20.dp) },
                    )
                }
            }
        }

        Spacer(Modifier.height(14.dp))
        Text(
            text = strings.connectSkipHint,
            style = MochiTheme.textStyles.footnote,
            color = colors.onSurfaceVariant,
        )
    }
}
