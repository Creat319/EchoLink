package com.echolink.app.audio

/**
 * Oboe 缓冲扩容档位的计算。
 *
 * 单独抽出来是因为它是纯算术、又很容易悄悄算错（历史上这个项目在"水位 vs 缓冲"
 * 的换算上翻过车）。规则：
 *
 * - 目标是**一次跳到够用的档位**，不是每次 +1。逐级 +1 会让用户先听几秒断续，
 *   日志里表现为 2→3→4 burst 连着欠载两轮。
 * - 「够用」的判据：缓冲要覆盖 `目标水位 + 半个 burst`。目标水位管的是数据到达侧的
 *   抖动余量，缓冲管的是回调迟到；两者串联，缓冲明显小于水位时会周期性欠载。
 * - 至少比当前大 1（否则调用方会以为扩了容，其实原地踏步）。
 */
internal object BufferSizing {

    /**
     * @param targetWaterMs 当前目标水位（毫秒）
     * @param burstMs 一个 burst 的时长（毫秒）；<= 0 表示设备没报 burst，只能保守 +1
     * @param currentBursts 当前缓冲 burst 数
     * @param maxBursts 允许的上限
     */
    fun nextBursts(targetWaterMs: Double, burstMs: Double, currentBursts: Int, maxBursts: Int): Int {
        if (currentBursts >= maxBursts) {
            return maxBursts
        }

        if (burstMs <= 0.0 || targetWaterMs <= 0.0) {
            return (currentBursts + 1).coerceAtMost(maxBursts)
        }

        val wanted = kotlin.math.ceil((targetWaterMs + burstMs * 0.5) / burstMs).toInt()
        return wanted.coerceIn(currentBursts + 1, maxBursts)
    }

    /**
     * 环形缓冲能容纳的水位上限（毫秒）。
     *
     * ⚠️ 历史教训：v0.7.1 曾经写成「水位上限 = **Oboe 缓冲** − 一个 burst」，
     * 那是**概念性错误**。水位（water）指的是应用侧环形缓冲的填充量
     * （`StereoRing`，16384 帧 ≈ 341 ms），而 Oboe 缓冲是设备侧的另一层
     * （该平板只有 8 ms）。拿 8 ms 去限制 341 ms 的容器，直接把用户手动设的
     * 45 ms 目标压成 6 ms，制造出「丢帧 ↔ 饥饿」的振荡和持续电流声。
     *
     * 正确的约束来自环形缓冲自身容量。还要给积压保护留空间：
     * 丢帧阈值是 `target + 3 burst`，所以上限要再留出 4 个 burst。
     */
    fun maxWaterForRing(ringCapacityFrames: Int, burstFrames: Int, sampleRate: Int, minWaterMs: Double): Double {
        if (ringCapacityFrames <= 0 || sampleRate <= 0) {
            return Double.MAX_VALUE
        }

        val capacityMs = ringCapacityFrames * 1000.0 / sampleRate
        val reserveMs = if (burstFrames > 0) 4.0 * burstFrames * 1000.0 / sampleRate else 0.0
        return (capacityMs - reserveMs).coerceAtLeast(minWaterMs)
    }
}
