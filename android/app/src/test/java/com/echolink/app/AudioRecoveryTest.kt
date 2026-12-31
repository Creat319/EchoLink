package com.echolink.app

import com.echolink.app.audio.EngineStats
import com.echolink.app.audio.OutputChanges
import com.echolink.app.audio.playbackPhase
import com.echolink.app.net.NetworkSnapshot
import org.junit.Assert.*
import org.junit.Test

class AudioRecoveryTest {
    @Test
    fun duplicateNotificationsAreIgnoredButImmediateUnplugIsNotLost() {
        val routes = OutputChanges()
        assertFalse(routes.accept("1"))
        assertTrue(routes.accept("1,2"))
        repeat(12) { assertFalse(routes.accept("1,2")) }
        assertTrue(routes.accept("1"))
    }

    @Test
    fun reopeningDoesNotClaimStreamingWithoutRecentAudio() {
        val active = EngineStats.EMPTY.copy(running = true)
        val recent = NetworkSnapshot(packetsReceived = 1, lastArrivalAgeMs = 999)
        assertEquals(LinkPhase.LISTENING, playbackPhase(active, NetworkSnapshot()))
        assertEquals(LinkPhase.STREAMING, playbackPhase(active, recent))
        assertEquals(LinkPhase.LISTENING, playbackPhase(active, recent.copy(lastArrivalAgeMs = 1000)))
        assertEquals(LinkPhase.FAULT, playbackPhase(EngineStats.EMPTY, recent))
        assertEquals(LinkPhase.REOPENING, playbackPhase(active.copy(errorPending = true), recent))
    }
}
