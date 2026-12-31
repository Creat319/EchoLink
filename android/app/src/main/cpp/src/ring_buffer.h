#pragma once

#include <atomic>
#include <cstdint>
#include <algorithm>

namespace echolink {

// 单生产者单消费者（SPSC）无锁环形缓冲：
//   写端 = UDP 接收线程（每个包写 240 帧）
//   读端 = Oboe 数据回调（只读，不分配、不加锁、不做 IO）
// 绝对帧号寻址：帧 n 的槽位 = n & kMask，这样“缺失区间补静音”只要推进写指针即可保持时间线连续。
class StereoRing {
public:
    static constexpr uint32_t kCapacityFrames = 16384;  // 341 ms @48k
    static constexpr uint64_t kMask = kCapacityFrames - 1;
    static_assert(std::atomic<int16_t>::is_always_lock_free, "PCM access must be lock-free");

    void clear() {
        // 仅在数据回调已停止时调用。发布写头前，所有可读槽位都会先被写满。
        _writeFrame.store(0, std::memory_order_release);
        _readFrame.store(0, std::memory_order_release);
    }

    uint64_t writeFrame() const { return _writeFrame.load(std::memory_order_acquire); }

    uint64_t readFrame() const { return _readFrame.load(std::memory_order_acquire); }

    // 读端发布自己的读位置，供写端做溢出保护
    void publishReadFrame(uint64_t frame) { _readFrame.store(frame, std::memory_order_release); }

    // 三次插值要求 index-1 可读。空环不能把下一次起读位置永久锁在第 0 帧。
    static double interpolationStart(double pos, uint64_t head) {
        return std::max(1.0, std::min(pos, static_cast<double>(head)));
    }

    // 水位是在回调入口测量的。一次回调（含插值前视）是最低可读条件，
    // 并非要在目标与批次余量之外再垫一次，否则 3 burst + 2 会立即触发丢帧。
    static int32_t prefillThreshold(int32_t target, int32_t burst, int32_t callbackFrames) {
        const int32_t reserve = burst > 0 ? 2 * burst : 480;
        return std::max(target + reserve, callbackFrames + 2);
    }

    bool canAppend(uint64_t frames) const {
        const uint64_t used = writeFrame() - readFrame();
        return used <= kCapacityFrames - 1024 && frames <= kCapacityFrames - 1024 - used;
    }

    // ---- 生产端 ----
    void writeSilence(int32_t frames) {
        uint64_t w = _writeFrame.load(std::memory_order_relaxed);
        for (int32_t i = 0; i < frames; ++i) {
            const uint64_t idx = (w + i) & kMask;
            _left[idx].store(0, std::memory_order_relaxed);
            _right[idx].store(0, std::memory_order_relaxed);
        }
        _writeFrame.store(w + frames, std::memory_order_release);
    }

    void writeInterleaved(const int16_t* src, int32_t frames, int32_t fadeIn = 0) {
        uint64_t w = _writeFrame.load(std::memory_order_relaxed);
        for (int32_t i = 0; i < frames; ++i) {
            const uint64_t idx = (w + i) & kMask;
            _left[idx].store(src[i * 2], std::memory_order_relaxed);
            _right[idx].store(src[i * 2 + 1], std::memory_order_relaxed);
        }
        if (fadeIn > 0) fadeRange(w, std::min(frames, fadeIn), 0.0f, 1.0f);
        _writeFrame.store(w + frames, std::memory_order_release);
    }

    // ---- 消费端 ----
    inline int16_t leftAt(uint64_t index) const { return _left[index & kMask].load(std::memory_order_relaxed); }
    inline int16_t rightAt(uint64_t index) const { return _right[index & kMask].load(std::memory_order_relaxed); }

    /// 对已写入的区间施加线性增益斜坡（缺包静音洞两端的淡出/淡入用）。
    /// 只能由写端调用，且区间必须落在“已写、未被读走”的范围内。
    void fadeRange(uint64_t startFrame, int32_t frames, float startGain, float endGain) {
        if (frames <= 0) {
            return;
        }

        const float span = frames > 1 ? static_cast<float>(frames - 1) : 1.0f;
        for (int32_t i = 0; i < frames; ++i) {
            const float gain = startGain + ((endGain - startGain) * (static_cast<float>(i) / span));
            const uint64_t idx = (startFrame + static_cast<uint64_t>(i)) & kMask;
            _left[idx].store(static_cast<int16_t>(leftAt(idx) * gain), std::memory_order_relaxed);
            _right[idx].store(static_cast<int16_t>(rightAt(idx) * gain), std::memory_order_relaxed);
        }
    }

private:
    // 生产者发现缺包时，回调可能正在读上一包的尾部。淡出覆盖必须是原子访问。
    std::atomic<int16_t> _left[kCapacityFrames];
    std::atomic<int16_t> _right[kCapacityFrames];
    std::atomic<uint64_t> _writeFrame{0};
    std::atomic<uint64_t> _readFrame{0};
};

}  // namespace echolink
