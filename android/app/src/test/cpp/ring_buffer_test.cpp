#include "../../main/cpp/src/ring_buffer.h"
#include <cassert>

// Host C++17 test; does not require an Android device or Oboe.
int main() {
    using echolink::StereoRing;
    StereoRing ring;
    ring.clear();
    double pos = 1.0;
    for (int i = 0; i < 100; ++i) {
        pos = StereoRing::interpolationStart(pos, ring.writeFrame());
        ring.publishReadFrame(std::min(ring.writeFrame(), static_cast<uint64_t>(pos)));
    }
    assert(ring.readFrame() == 0 && ring.canAppend(240));
    // With one callback per burst, the old minimum exceeded the drop threshold by 2 frames.
    for (int burst : {240, 256, 480}) {
        const int target = burst + 240;
        const int need = StereoRing::prefillThreshold(target, burst, burst);
        assert(need == target + 2 * burst && need < target + 3 * burst);
    }
    assert(StereoRing::prefillThreshold(288, 96, 960) >= 962);
    const int16_t packet[] = {100, -100, 200, -200, 300, -300, 400, -400};
    ring.writeInterleaved(packet, 4, 3);
    assert(StereoRing::interpolationStart(pos, ring.writeFrame()) == 1.0);
    assert(ring.leftAt(0) == 0 && ring.rightAt(1) == -100 && ring.leftAt(2) == 300);
    ring.writeSilence(8000);
    assert(ring.canAppend(240));
    assert(!ring.canAppend(9600 + 240));
    ring.publishReadFrame(8004);
    assert(ring.canAppend(9600 + 240));
    ring.writeSilence(8380);
    ring.writeInterleaved(packet, 4);
    assert(ring.leftAt(16384) == 100 && ring.rightAt(16387) == -400);
    ring.fadeRange(16384, 4, 1.0f, 0.0f);
    assert(ring.leftAt(16384) == 100 && ring.rightAt(16387) == 0);
}
