package com.echolink.app

import com.echolink.app.audio.Protocol
import com.echolink.app.net.UdpReceiver
import java.net.InetSocketAddress
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.channels.DatagramChannel
import org.junit.Assert.*
import org.junit.Test

class UdpReceiverTest {
    private val pc = InetSocketAddress("127.0.0.1", 47811)
    private val other = InetSocketAddress("127.0.0.1", 47812)
    private val reports = mutableListOf<Long>()
    private var consumed = 0
    private val rx = UdpReceiver(0, { _, _, _, _ -> consumed++ }, {}, {
        reports += it.packetsReceived
        byteArrayOf(0)
    }, deviceNameProvider = { "test" })

    private fun packet(seq: Int, stream: Int = 0, value: Int = 0): ByteBuffer =
        ByteBuffer.allocateDirect(28).order(ByteOrder.LITTLE_ENDIAN)
            .putInt(seq).putLong(seq * 2L).putInt(seq * 42).putInt(stream)
            .putInt(1).putInt(value)

    @Test
    fun feedbackIsThrottledAndUsesCurrentCounters() {
        DatagramChannel.open().use { channel ->
            for (i in 0..200) rx.acceptDatagram(channel, pc, packet(i), 1L + i * 5_000_000L)
        }
        assertEquals(201, consumed)
        assertEquals(listOf(1L, 101L, 201L), reports)
    }

    @Test
    fun onlyDownlinkAudioCanEstablishOrRefreshTheEndpoint() {
        DatagramChannel.open().use { channel ->
            rx.acceptDatagram(channel, other, packet(0, Protocol.STREAM_DISCOVERY), 1)
            assertNull(rx.serverEndpoint())
            assertEquals(Long.MAX_VALUE, rx.snapshotAt(2).lastArrivalAgeMs)
            rx.acceptDatagram(channel, pc, packet(0), 3)
            listOf(1, 2, 3, 100).forEachIndexed { i, stream ->
                rx.acceptDatagram(channel, other, packet(0, stream), (i + 1) * 250_000_000L)
            }
            rx.acceptDatagram(channel, other, packet(1).apply { position(8) }, 1_200_000_000L)
        }
        assertEquals(pc, rx.serverEndpoint())
        assertEquals(1, consumed)
        val state = rx.snapshotAt(1_500_000_003L)
        assertEquals(1500L, state.lastArrivalAgeMs)
        assertEquals(0.0, state.packetsPerSecond, 0.0)
        assertEquals(3L, state.packetsMalformed)
        assertEquals(1, reports.size)
    }

    @Test
    fun rightChannelPeakExpiresOnSilenceAndWhenBlockedInReceive() {
        DatagramChannel.open().use { channel ->
            val loud = packet(0).putShort(22, Short.MIN_VALUE)
            rx.acceptDatagram(channel, pc, loud, 1)
            assertEquals(1.0, rx.snapshotAt(2).downlinkPeak, 0.0)
            assertEquals(0.0, rx.snapshotAt(100_000_001).downlinkPeak, 0.0)
            rx.acceptDatagram(channel, pc, packet(1).putInt(20, 0), 100_000_002)
            assertEquals(0.0, rx.snapshotAt(100_000_003).downlinkPeak, 0.0)
        }
    }

    @Test
    fun latePacketDoesNotRollBackTheLossOrJitterBaseline() {
        DatagramChannel.open().use { channel ->
            rx.acceptDatagram(channel, pc, packet(0), 1)
            rx.acceptDatagram(channel, pc, packet(1), 42_001)
            rx.acceptDatagram(channel, pc, packet(0), 70_001)
            rx.acceptDatagram(channel, pc, packet(2), 84_001)
            rx.acceptDatagram(channel, other, packet(99), 100_000_001)
        }
        val state = rx.snapshotAt(100_000_002)
        assertEquals(1L, state.packetsOutOfOrder)
        assertEquals(0L, state.packetsLost)
        assertEquals(0L, state.sampleCountJumps)
        assertEquals(0L, state.maxJitterUs)
        assertEquals(250L, state.jitterP99Us)
    }

    @Test
    fun nonFiniteCommandsCannotPoisonTheGainRamp() {
        for (gain in listOf(Float.NaN, Float.POSITIVE_INFINITY, Float.NEGATIVE_INFINITY)) {
            assertNull(Protocol.controlGainFrom(packet(0, Protocol.STREAM_CONTROL, gain.toBits())))
        }
    }
}
