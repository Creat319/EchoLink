package com.echolink.app.ui

import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.graphics.Color
import com.echolink.app.AppearanceMode
import ui.feice.mochi.effect.overscroll.ProvideMochiOverscroll
import ui.feice.mochi.theme.ColorSchemeMode
import ui.feice.mochi.theme.MochiTheme
import ui.feice.mochi.theme.ThemeController

// 配色由 Mochi 的 ThemeController 从种子色生成，界面组件全部读取 MochiTheme 令牌。
// 默认跟随系统，可在设置 → 外观里切换浅色 / 深色。
@Composable
fun EchoLinkTheme(
    appearance: AppearanceMode = AppearanceMode.SYSTEM,
    content: @Composable () -> Unit,
) {
    val mode = when (appearance) {
        AppearanceMode.SYSTEM -> ColorSchemeMode.System
        AppearanceMode.LIGHT -> ColorSchemeMode.Light
        AppearanceMode.DARK -> ColorSchemeMode.Dark
    }
    val controller = remember(appearance) {
        ThemeController(
            colorSchemeMode = mode,
            keyColor = Color(0xFF64D2FF),
        )
    }
    MochiTheme(controller = controller) {
        ProvideMochiOverscroll { content() }
    }
}
