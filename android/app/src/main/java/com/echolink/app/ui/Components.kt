package com.echolink.app.ui

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.echolink.app.i18n.Tr
import ui.feice.mochi.basic.MochiSurface
import ui.feice.mochi.basic.MochiSwitch
import ui.feice.mochi.basic.Text
import ui.feice.mochi.list.MochiListDefaults
import ui.feice.mochi.list.mochiListDivider
import ui.feice.mochi.theme.MochiTheme

/**
 * 指标行：标签 + 可选说明在左，数值（等宽字体）在右。
 * 行高密度较大，用自定义信息行承载（Mochi 文本 / 配色 + 列表分隔线），
 * 避免 MochiListRow 的标题单行限制把英文、日文长标签截断。
 */
@Composable
fun MetricRow(
    label: String,
    value: String,
    valueColor: Color = Color.Unspecified,
    hint: String? = null,
) {
    val colors = MochiTheme.colorScheme
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .mochiListDivider(MochiListDefaults.RowPadding)
            .padding(horizontal = 16.dp, vertical = 11.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Column(Modifier.weight(1f)) {
            Text(
                text = Tr.t(label),
                style = MochiTheme.textStyles.body,
                color = colors.onSurface,
            )
            if (hint != null) {
                Spacer(Modifier.height(2.dp))
                Text(
                    text = Tr.t(hint),
                    style = MochiTheme.textStyles.subhead,
                    color = colors.onSurfaceVariant,
                )
            }
        }
        Spacer(Modifier.width(12.dp))
        Text(
            text = value,
            style = MochiTheme.textStyles.body.copy(fontFamily = FontFamily.Monospace),
            color = if (valueColor == Color.Unspecified) colors.onSurface else valueColor,
        )
    }
}

@Composable
fun StatusPill(text: String, color: Color) {
    MochiSurface(
        shape = MochiTheme.shapes.full,
        color = color.copy(alpha = 0.18f),
        contentColor = color,
    ) {
        Text(
            text = text,
            modifier = Modifier.padding(horizontal = 12.dp, vertical = 5.dp),
            style = MochiTheme.textStyles.labelLarge,
            color = color,
        )
    }
}

/**
 * 水位曲线：把最近约 20 秒的水位画成折线，并用虚线标出目标水位。
 * 浸泡测试时看这条线是否“贴着目标、不单向漂移”比看数字快得多。
 */
@Composable
fun WaterSparkline(
    history: List<Float>,
    targetMs: Float,
    modifier: Modifier = Modifier,
) {
    val colors = MochiTheme.colorScheme
    val lineColor = colors.primary
    val targetColor = colors.tertiary
    val gridColor = colors.outline.copy(alpha = 0.35f)

    val maxValue = maxOf(
        targetMs * 2f,
        history.maxOrNull() ?: 0f,
        10f,
    )

    Canvas(modifier.fillMaxWidth().height(96.dp)) {
        val w = size.width
        val h = size.height

        // 网格：0 / 目标 / 上限
        drawLine(gridColor, Offset(0f, h), Offset(w, h), strokeWidth = 1f)
        val targetY = h - (targetMs / maxValue) * h
        drawLine(
            targetColor.copy(alpha = 0.7f),
            Offset(0f, targetY),
            Offset(w, targetY),
            strokeWidth = 1.5f,
            pathEffect = androidx.compose.ui.graphics.PathEffect.dashPathEffect(floatArrayOf(8f, 8f)),
        )

        if (history.size < 2) {
            return@Canvas
        }

        val path = Path()
        val stepX = w / (history.size - 1).coerceAtLeast(1)
        history.forEachIndexed { index, value ->
            val x = index * stepX
            val y = h - ((value / maxValue).coerceIn(0f, 1f) * h)
            if (index == 0) path.moveTo(x, y) else path.lineTo(x, y)
        }

        drawPath(path, lineColor, style = Stroke(width = 2.2f))
    }

    Row(
        Modifier.fillMaxWidth().padding(top = 4.dp),
        horizontalArrangement = Arrangement.SpaceBetween,
    ) {
        Text(
            text = "0 ms",
            style = MochiTheme.textStyles.labelSmall.copy(fontSize = 10.sp),
            color = colors.outline,
        )
        Text(
            text = "满量程 ${"%.0f".format(maxValue)} ms",
            style = MochiTheme.textStyles.labelSmall.copy(fontSize = 10.sp),
            color = colors.outline,
        )
    }
}

/**
 * 带说明文字的开关行。
 *
 * 设置页里那些“改了会发生什么”的选项都用它：标题 + 一行解释 + 开关。
 * 解释文字比标题重要得多——比如「关闭后就没有回声消除了」这种后果，
 * 只写标题用户根本不知道自己关掉的是什么。
 */
@Composable
fun ToggleRow(
    label: String,
    hint: String,
    checked: Boolean,
    enabled: Boolean,
    onChange: (Boolean) -> Unit,
) {
    val colors = MochiTheme.colorScheme
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .mochiListDivider(MochiListDefaults.RowPadding)
            .padding(horizontal = 16.dp, vertical = 12.dp)
            .alpha(if (enabled) 1f else 0.45f),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Column(Modifier.weight(1f)) {
            Text(
                text = Tr.t(label),
                style = MochiTheme.textStyles.body,
                color = colors.onSurface,
            )
            Spacer(Modifier.height(2.dp))
            Text(
                text = Tr.t(hint),
                style = MochiTheme.textStyles.subhead,
                color = colors.onSurfaceVariant,
            )
        }
        Spacer(Modifier.width(12.dp))
        MochiSwitch(
            checked = checked,
            onCheckedChange = onChange,
            enabled = enabled,
        )
    }
}
