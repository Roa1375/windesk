package moe.n4tsu.dextop

import android.content.Context
import android.hardware.display.DisplayManager
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.os.Build
import android.os.Bundle
import android.view.Surface
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.DataOutputStream
import java.net.Inet4Address
import java.net.NetworkInterface
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.math.roundToInt

/**
 * WinDesk fork addition: "Windows mode".
 *
 * Streams the running Dextop desktop display to the WinDesk Windows client so
 * the PC becomes the desktop's second monitor, and routes the PC's mouse,
 * keyboard and gamepad back into the desktop display.
 *
 * Low latency is the point of this implementation (the previous standalone
 * WinDesk app sent JPEG stills and felt slow):
 *  - the desktop display is mirrored straight into a hardware H.264 encoder
 *    input surface (no bitmap copy, no JPEG), the same mirror path the Cast
 *    compatibility streamer uses;
 *  - the encoder is configured for realtime: no B-frames, KEY_LATENCY 0,
 *    realtime priority, 60 fps, SPS/PPS prepended to sync frames;
 *  - frames travel as raw Annex-B access units over one TCP socket with
 *    TCP_NODELAY and a small send buffer;
 *  - a bounded send queue drops stale P-frames instead of letting delay
 *    accumulate, then asks the encoder for a fresh sync frame.
 *
 * Wire protocol (server -> client): repeated [type:1][length:4 BE][payload]
 *   type 1: config, payload = width:4 BE, height:4 BE
 *   type 2: H.264 access unit (Annex-B, SPS/PPS included on sync frames)
 * Wire protocol (client -> server): newline-terminated ASCII lines
 *   HELLO <maxLongEdge>          first line, picks the encode size
 *   M <x> <y> <buttons> <wheel>  mouse, x/y normalized 0..1, buttons bitmask
 *                                (1=left 2=right 4=middle), wheel notches
 *   K <androidKeyCode> <down> <metaState>
 *   G <androidKeyCode> <down>    gamepad button
 *   PING                         keepalive, ignored
 */
internal class WindowsModeStreamer(
    private val context: Context,
    private val privilegedAccess: PrivilegedAccess,
    private val sourceDisplayId: Int,
    private val sourceWidth: Int,
    private val sourceHeight: Int,
    private val density: Int,
    private val input: Input
) {
    interface Input {
        fun onMouse(x: Float, y: Float, buttons: Int, wheel: Float)
        fun onKey(keyCode: Int, down: Boolean, metaState: Int)
        fun onGamepadButton(keyCode: Int, down: Boolean)
    }

    private val running = AtomicBoolean(false)
    private val executor = Executors.newCachedThreadPool { task ->
        Thread(task, "WinDesk-windows-mode").apply { isDaemon = true }
    }
    @Volatile private var server: ServerSocket? = null
    @Volatile private var client: Socket? = null

    val isRunning: Boolean get() = running.get()

    /** Starts listening; returns "ip:port" for the Windows client, or null. */
    fun start(): String? {
        if (!running.compareAndSet(false, true)) return address()
        val socket = runCatching {
            ServerSocket(PORT).apply { reuseAddress = true }
        }.getOrElse { error ->
            running.set(false)
            OperationLog.e(context, "WinDesk", "windows mode listen failed", error)
            return null
        }
        server = socket
        executor.execute { acceptLoop(socket) }
        OperationLog.i(context, "WinDesk", "windows mode listening on ${address()}")
        return address()
    }

    fun address(): String? {
        val ip = localIpv4Address() ?: return null
        return "$ip:$PORT"
    }

    fun stop() {
        if (!running.compareAndSet(true, false)) return
        runCatching { client?.close() }
        runCatching { server?.close() }
        client = null
        server = null
        executor.shutdownNow()
        OperationLog.i(context, "WinDesk", "windows mode stopped")
    }

    private fun acceptLoop(socket: ServerSocket) {
        while (running.get()) {
            val accepted = runCatching { socket.accept() }.getOrNull() ?: break
            // One viewer at a time: a fresh connection replaces the old one
            // immediately instead of queueing behind a half-open socket.
            runCatching { client?.close() }
            client = accepted
            executor.execute { serve(accepted) }
        }
    }

    private fun serve(socket: Socket) {
        var backend: DisplayMirrorBackend? = null
        var codec: MediaCodec? = null
        var codecSurface: Surface? = null
        val alive = AtomicBoolean(true)
        try {
            socket.tcpNoDelay = true
            socket.sendBufferSize = 64 * 1024
            socket.receiveBufferSize = 16 * 1024
            val reader = BufferedInputStream(socket.getInputStream())
            val hello = readLine(reader) ?: return
            val maxLong = hello.removePrefix("HELLO").trim().toIntOrNull()
                ?.coerceIn(640, 2560) ?: 1280
            val scale = (maxLong.toFloat() / maxOf(sourceWidth, sourceHeight).coerceAtLeast(1))
                .coerceAtMost(1f)
            val width = even((sourceWidth * scale).roundToInt()).coerceAtLeast(320)
            val height = even((sourceHeight * scale).roundToInt()).coerceAtLeast(240)

            val out = DataOutputStream(BufferedOutputStream(socket.getOutputStream(), 64 * 1024))
            // Config first so the client can size its decoder/window.
            val config = ByteArray(8)
            putInt(config, 0, width)
            putInt(config, 4, height)
            writeFrame(out, TYPE_CONFIG, config, config.size)
            out.flush()

            val format = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, width, height).apply {
                setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
                // ~0.09 bit/pixel/frame at 60fps, capped for home Wi-Fi.
                setInteger(
                    MediaFormat.KEY_BIT_RATE,
                    (width.toLong() * height * 60 * 9 / 100).toInt().coerceIn(2_000_000, 16_000_000)
                )
                setInteger(MediaFormat.KEY_FRAME_RATE, 60)
                setFloat(MediaFormat.KEY_I_FRAME_INTERVAL, 1f)
                setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_VBR)
                setInteger(MediaFormat.KEY_PRIORITY, 0) // realtime
                setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0)
                if (Build.VERSION.SDK_INT >= 29) {
                    setInteger(MediaFormat.KEY_PREPEND_HEADER_TO_SYNC_FRAMES, 1)
                }
                if (Build.VERSION.SDK_INT >= 30) {
                    setInteger(MediaFormat.KEY_LATENCY, 0)
                }
                if (Build.VERSION.SDK_INT >= 31) {
                    setInteger(MediaFormat.KEY_MAX_FPS_TO_ENCODER, 60)
                }
            }
            val encoder = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
            codec = encoder
            encoder.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            val inputSurface = encoder.createInputSurface()
            codecSurface = inputSurface
            encoder.start()

            val mirror = DisplayMirrorBackend(
                context,
                context.contentResolver,
                context.getSystemService(DisplayManager::class.java),
                privilegedAccess,
                DesktopEnvironmentRegistry.current()
            )
            backend = mirror
            mirror.attachSurface(
                sourceDisplayId, inputSurface, width, height, width, height,
                density.coerceAtLeast(1)
            )
            OperationLog.i(
                context, "WinDesk",
                "windows mode client connected ${socket.inetAddress?.hostAddress} encode=${width}x$height"
            )

            // Bounded queue: if the network stalls we drop frames here rather
            // than building up seconds of delay in socket buffers.
            val queue = ArrayBlockingQueue<ByteArray>(4)
            val writer = Thread({
                try {
                    while (alive.get() && running.get()) {
                        val frame = queue.poll(200, TimeUnit.MILLISECONDS) ?: continue
                        writeFrame(out, TYPE_VIDEO, frame, frame.size)
                        out.flush()
                    }
                } catch (error: Throwable) {
                    if (alive.get()) OperationLog.w(context, "WinDesk", "windows mode writer ended", error)
                } finally {
                    alive.set(false)
                    runCatching { socket.close() }
                }
            }, "WinDesk-windows-writer").apply { isDaemon = true; start() }

            val inputThread = Thread({
                try {
                    while (alive.get() && running.get()) {
                        val line = readLine(reader) ?: break
                        handleInputLine(line)
                    }
                } catch (_: Throwable) {
                    // Client went away; the writer/encoder loops notice via alive.
                } finally {
                    alive.set(false)
                    runCatching { socket.close() }
                }
            }, "WinDesk-windows-input").apply { isDaemon = true; start() }

            drainEncoder(encoder, queue, alive)
            writer.join(500)
            inputThread.join(500)
        } catch (error: Throwable) {
            if (running.get()) OperationLog.e(context, "WinDesk", "windows mode session failed", error)
        } finally {
            alive.set(false)
            runCatching { backend?.releaseLayer() }
            runCatching { codec?.stop() }
            runCatching { codec?.release() }
            runCatching { codecSurface?.release() }
            runCatching { socket.close() }
            if (client === socket) client = null
        }
    }

    private fun drainEncoder(
        encoder: MediaCodec,
        queue: ArrayBlockingQueue<ByteArray>,
        alive: AtomicBoolean
    ) {
        val info = MediaCodec.BufferInfo()
        var droppedSinceSync = 0
        while (alive.get() && running.get()) {
            val index = try {
                encoder.dequeueOutputBuffer(info, 10_000)
            } catch (_: Throwable) {
                break
            }
            when {
                index == MediaCodec.INFO_TRY_AGAIN_LATER -> Unit
                index == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED -> Unit
                index >= 0 -> {
                    val buffer = encoder.getOutputBuffer(index)
                    if (buffer != null && info.size > 0 &&
                        info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG == 0
                    ) {
                        buffer.position(info.offset)
                        buffer.limit(info.offset + info.size)
                        val frame = ByteArray(info.size)
                        buffer.get(frame)
                        val keyFrame = info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME != 0
                        if (!queue.offer(frame)) {
                            // Stale frame: drop it (and anything queued that
                            // is older than this sync point) instead of
                            // letting latency grow.
                            droppedSinceSync++
                            if (keyFrame) {
                                queue.clear()
                                queue.offer(frame)
                                droppedSinceSync = 0
                            } else if (droppedSinceSync == 8) {
                                runCatching {
                                    encoder.setParameters(Bundle().apply {
                                        putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0)
                                    })
                                }
                            }
                        } else if (keyFrame) {
                            droppedSinceSync = 0
                        }
                    }
                    runCatching { encoder.releaseOutputBuffer(index, false) }
                }
            }
        }
    }

    private fun handleInputLine(line: String) {
        val parts = line.split(' ')
        when (parts.firstOrNull()) {
            "M" -> {
                if (parts.size < 5) return
                val x = parts[1].toFloatOrNull() ?: return
                val y = parts[2].toFloatOrNull() ?: return
                val buttons = parts[3].toIntOrNull() ?: 0
                val wheel = parts[4].toFloatOrNull() ?: 0f
                input.onMouse(x.coerceIn(0f, 1f), y.coerceIn(0f, 1f), buttons, wheel)
            }
            "K" -> {
                if (parts.size < 4) return
                val code = parts[1].toIntOrNull() ?: return
                input.onKey(code, parts[2] == "1", parts[3].toIntOrNull() ?: 0)
            }
            "G" -> {
                if (parts.size < 3) return
                val code = parts[1].toIntOrNull() ?: return
                input.onGamepadButton(code, parts[2] == "1")
            }
            // PING and anything unknown: ignore.
        }
    }

    /** Reads one ASCII line without buffering past it (input must stay live). */
    private fun readLine(input: BufferedInputStream): String? {
        val builder = StringBuilder()
        while (true) {
            val next = input.read()
            if (next < 0) return if (builder.isEmpty()) null else builder.toString()
            if (next == '\n'.code) return builder.toString().trimEnd('\r')
            if (builder.length < 256) builder.append(next.toChar())
        }
    }

    private fun writeFrame(out: DataOutputStream, type: Int, payload: ByteArray, length: Int) {
        out.writeByte(type)
        out.writeInt(length)
        out.write(payload, 0, length)
    }

    private fun putInt(bytes: ByteArray, offset: Int, value: Int) {
        bytes[offset] = (value ushr 24).toByte()
        bytes[offset + 1] = (value ushr 16).toByte()
        bytes[offset + 2] = (value ushr 8).toByte()
        bytes[offset + 3] = value.toByte()
    }

    private fun localIpv4Address(): String? = NetworkInterface.getNetworkInterfaces().toList()
        .asSequence()
        .filter { it.isUp && !it.isLoopback }
        .flatMap { it.inetAddresses.toList().asSequence() }
        .filterIsInstance<Inet4Address>()
        .firstOrNull { !it.isLoopbackAddress && it.isSiteLocalAddress }
        ?.hostAddress

    private fun even(value: Int): Int = value and 1.inv()

    companion object {
        const val PORT = 8765
        private const val TYPE_CONFIG = 1
        private const val TYPE_VIDEO = 2
    }
}
