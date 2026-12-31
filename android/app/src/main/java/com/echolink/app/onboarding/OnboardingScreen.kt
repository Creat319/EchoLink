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
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import ui.feice.mochi.basic.MochiButton
import ui.feice.mochi.basic.MochiButtonStyle
import ui.feice.mochi.basic.MochiSurface
import ui.feice.mochi.basic.Text
import ui.feice.mochi.icons.MochiLucideIcon
import ui.feice.mochi.list.MochiListDefaults
import ui.feice.mochi.list.MochiListSection
import ui.feice.mochi.list.mochiListDivider
import ui.feice.mochi.theme.MochiTheme

/**
 * 精简引导：
 * 1. 先问电脑端装没装；
 * 2. 没装就给 3 步安装方法和下载入口；
 * 3. 最后只留 3 步使用教程。
 *
 * 不再展示原理、卖点或大段说明——用户基本不看。
 */
private const val StepAsk = 0
private const val StepInstall = 1
private const val StepGuide = 2

@Composable
fun OnboardingScreen(
    initialLanguage: AppLanguage,
    onLanguageChange: (AppLanguage) -> Unit,
    onOpenInstallUrl: () -> Unit,
    onFinish: () -> Unit,
) {
    var language by remember { mutableStateOf(initialLanguage) }
    val strings = remember(language) { stringsFor(language) }
    var step by remember { mutableStateOf(StepAsk) }
    val colors = MochiTheme.colorScheme

    Column(
        Modifier
            .fillMaxSize()
            .background(colors.background)
            .systemBarsPadding(),
    ) {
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
            MochiButton(
                onClick = onFinish,
                style = MochiButtonStyle.Text,
                minHeight = 36.dp,
                contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp),
            ) {
                Text(strings.skip)
            }
        }

        when (step) {
            StepAsk -> AskPage(
                strings = strings,
                language = language,
                onLanguageChange = { picked ->
                    language = picked
                    onLanguageChange(picked)
                },
                onInstalled = { step = StepGuide },
                onNotInstalled = { step = StepInstall },
            )

            StepInstall -> InstallPage(
                strings = strings,
                onDownload = onOpenInstallUrl,
                onInstalled = { step = StepGuide },
                onBack = { step = StepAsk },
            )

            else -> GuidePage(
                strings = strings,
                onStart = onFinish,
            )
        }
    }
}

@Composable
private fun ScrollPage(content: @Composable () -> Unit) {
    Column(
        Modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(horizontal = 20.dp)
            .padding(top = 12.dp, bottom = 24.dp),
    ) {
        content()
    }
}

@Composable
private fun AskPage(
    strings: Strings,
    language: AppLanguage,
    onLanguageChange: (AppLanguage) -> Unit,
    onInstalled: () -> Unit,
    onNotInstalled: () -> Unit,
) {
    val colors = MochiTheme.colorScheme

    ScrollPage {
        Text(
            text = strings.askOtherTitle,
            style = MochiTheme.textStyles.headlineSmall,
            color = colors.onSurface,
        )
        Spacer(Modifier.height(8.dp))
        Text(
            text = strings.askOtherBody,
            style = MochiTheme.textStyles.body,
            color = colors.onSurfaceVariant,
        )

        Spacer(Modifier.height(24.dp))

        // 语言选择保留，但压缩成两行按钮，不再单独占一页。
        Text(
            text = strings.languageTitle,
            style = MochiTheme.textStyles.subhead,
            color = colors.onSurfaceVariant,
        )
        Spacer(Modifier.height(8.dp))
        AppLanguage.entries.chunked(2).forEach { rowLanguages ->
            Row(
                Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                rowLanguages.forEach { item ->
                    MochiButton(
                        onClick = { onLanguageChange(item) },
                        style = if (item == language) {
                            MochiButtonStyle.Tonal
                        } else {
                            MochiButtonStyle.Outlined
                        },
                        modifier = Modifier.weight(1f),
                        minHeight = 44.dp,
                        contentPadding = PaddingValues(horizontal = 8.dp, vertical = 8.dp),
                    ) {
                        Text(item.nativeName, maxLines = 1)
                    }
                }
            }
            Spacer(Modifier.height(8.dp))
        }

        Spacer(Modifier.height(12.dp))

        MochiButton(
            onClick = onInstalled,
            modifier = Modifier.fillMaxWidth(),
            minHeight = 48.dp,
        ) {
            Text(strings.askInstalled)
        }
        Spacer(Modifier.height(8.dp))
        MochiButton(
            onClick = onNotInstalled,
            style = MochiButtonStyle.Outlined,
            modifier = Modifier.fillMaxWidth(),
            minHeight = 48.dp,
        ) {
            Text(strings.askNotInstalled)
        }
    }
}

@Composable
private fun InstallPage(
    strings: Strings,
    onDownload: () -> Unit,
    onInstalled: () -> Unit,
    onBack: () -> Unit,
) {
    val colors = MochiTheme.colorScheme

    ScrollPage {
        Text(
            text = strings.installTitle,
            style = MochiTheme.textStyles.headlineSmall,
            color = colors.onSurface,
        )
        Spacer(Modifier.height(8.dp))
        Text(
            text = strings.installBody,
            style = MochiTheme.textStyles.body,
            color = colors.onSurfaceVariant,
        )

        Spacer(Modifier.height(18.dp))
        NumberedSteps(strings.installSteps)

        Spacer(Modifier.height(22.dp))
        MochiButton(
            onClick = onDownload,
            modifier = Modifier.fillMaxWidth(),
            minHeight = 48.dp,
        ) {
            Text(strings.installDownload)
        }
        Spacer(Modifier.height(8.dp))
        MochiButton(
            onClick = onInstalled,
            style = MochiButtonStyle.Outlined,
            modifier = Modifier.fillMaxWidth(),
            minHeight = 48.dp,
        ) {
            Text(strings.installDone)
        }
        Spacer(Modifier.height(4.dp))
        MochiButton(
            onClick = onBack,
            style = MochiButtonStyle.Text,
            minHeight = 36.dp,
        ) {
            Text(strings.back)
        }
    }
}

@Composable
private fun GuidePage(strings: Strings, onStart: () -> Unit) {
    val colors = MochiTheme.colorScheme

    ScrollPage {
        Text(
            text = strings.guideTitle,
            style = MochiTheme.textStyles.headlineSmall,
            color = colors.onSurface,
        )

        Spacer(Modifier.height(18.dp))
        NumberedSteps(strings.guideSteps)

        Spacer(Modifier.height(22.dp))
        MochiButton(
            onClick = onStart,
            modifier = Modifier.fillMaxWidth(),
            minHeight = 48.dp,
        ) {
            Text(strings.start)
        }
    }
}

@Composable
private fun NumberedSteps(steps: List<String>) {
    val colors = MochiTheme.colorScheme

    MochiListSection {
        steps.forEachIndexed { index, step ->
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .mochiListDivider(MochiListDefaults.RowPadding)
                    .padding(horizontal = 16.dp, vertical = 13.dp),
                verticalAlignment = Alignment.Top,
            ) {
                MochiSurface(
                    shape = MochiTheme.shapes.medium,
                    color = colors.primary,
                    contentColor = colors.onPrimary,
                    modifier = Modifier.size(28.dp),
                ) {
                    Box(Modifier.align(Alignment.Center)) {
                        Text(
                            text = "${index + 1}",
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
}
