package com.echolink.app.ui

import androidx.compose.runtime.Composable
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.remember
import androidx.compose.ui.graphics.Color
import com.echolink.app.AppearanceMode
import com.echolink.app.AppearanceMaterial
import com.echolink.app.DefaultThemeColorArgb
import ui.feice.mochi.effect.overscroll.ProvideMochiOverscroll
import ui.feice.mochi.theme.ColorSchemeMode
import ui.feice.mochi.theme.MochiGlass
import ui.feice.mochi.theme.MochiGlassDefaults
import ui.feice.mochi.theme.MochiGlassStyle
import ui.feice.mochi.theme.MochiMaterials
import ui.feice.mochi.theme.MochiTheme
import ui.feice.mochi.theme.ThemeController
import ui.feice.mochi.theme.mochiGlassMaterials

// 配色由 Mochi 的 ThemeController 从种子色生成，界面组件全部读取 MochiTheme 令牌。
// 默认跟随系统，可在设置 → 外观里切换浅色 / 深色。
@Composable
fun EchoLinkTheme(
    appearance: AppearanceMode = AppearanceMode.SYSTEM,
    material: AppearanceMaterial = AppearanceMaterial.SOLID,
    themeColor: Long = DefaultThemeColorArgb,
    content: @Composable () -> Unit,
) {
    val mode = when (appearance) {
        AppearanceMode.SYSTEM -> ColorSchemeMode.System
        AppearanceMode.LIGHT -> ColorSchemeMode.Light
        AppearanceMode.DARK -> ColorSchemeMode.Dark
    }
    val controller = remember {
        ThemeController(
            colorSchemeMode = mode,
            keyColor = Color(themeColor),
        )
    }
    // 属性更新后由 MochiTheme 平滑过渡到新的深浅色与种子色。
    SideEffect {
        if (controller.colorSchemeMode != mode) {
            controller.colorSchemeMode = mode
        }
        val keyColor = Color(themeColor)
        if (controller.keyColor != keyColor) {
            controller.keyColor = keyColor
        }
    }
    val materials = remember(material) {
        when (material) {
            AppearanceMaterial.SOLID -> MochiMaterials()
            AppearanceMaterial.FROSTED -> mochiGlassMaterials(
                glass = MochiGlass(style = MochiGlassStyle.Frosted),
            )
            AppearanceMaterial.LIQUID_GLASS -> mochiGlassMaterials(
                glass = MochiGlassDefaults.Regular,
            )
        }
    }
    MochiTheme(controller = controller, materials = materials) {
        ProvideMochiOverscroll { content() }
    }
}
