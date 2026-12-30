package com.local.voicetranscription.audio

import android.annotation.SuppressLint
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaRecorder
import android.os.Process
import android.util.Log
import kotlin.math.log10
import kotlin.math.sqrt

/**
 * Low-latency 16 kHz mono PCM microphone capture optimized for speech recognition.
 * Streams float PCM chunks to tinyasr and computes live normalized dB audio levels
 * for the 60fps reactive waveform indicator.
 */
class AudioCapture(
    private val onAudioChunk: (pcm: FloatArray, count: Int) -> Unit,
    private val onAudioLevel: (level: Float) -> Unit
) {
    companion object {
        private const val TAG = "AudioCapture"
        private const val SAMPLE_RATE = 16_000
        private const val CHUNK_SAMPLES = 640 // 40ms per chunk for responsive UI + smooth streaming
    }

    @Volatile
    private var running = false
    private var recordThread: Thread? = null

    @SuppressLint("MissingPermission")
    fun start(): Boolean {
        if (running) return true

        val minBuf = AudioRecord.getMinBufferSize(
            SAMPLE_RATE,
            AudioFormat.CHANNEL_IN_MONO,
            AudioFormat.ENCODING_PCM_16BIT
        )
        if (minBuf <= 0) {
            Log.e(TAG, "Invalid minBufferSize=$minBuf")
            return false
        }

        val bufferSize = maxOf(minBuf * 2, CHUNK_SAMPLES * 2 * 4)
        val recorder = try {
            AudioRecord(
                MediaRecorder.AudioSource.VOICE_RECOGNITION,
                SAMPLE_RATE,
                AudioFormat.CHANNEL_IN_MONO,
                AudioFormat.ENCODING_PCM_16BIT,
                bufferSize
            )
        } catch (e: Exception) {
            Log.e(TAG, "Failed to create AudioRecord", e)
            return false
        }

        if (recorder.state != AudioRecord.STATE_INITIALIZED) {
            Log.e(TAG, "AudioRecord not initialized")
            recorder.release()
            return false
        }

        running = true
        recordThread = Thread({
            Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO)
            val shortBuf = ShortArray(CHUNK_SAMPLES)
            try {
                recorder.startRecording()
                while (running) {
                    val read = recorder.read(shortBuf, 0, CHUNK_SAMPLES, AudioRecord.READ_BLOCKING)
                    if (read > 0) {
                        val floatBuf = FloatArray(read)
                        var sumSq = 0.0
                        for (i in 0 until read) {
                            val v = shortBuf[i] / 32768.0f
                            floatBuf[i] = v
                            sumSq += (v * v).toDouble()
                        }
                        val rms = sqrt(sumSq / read).toFloat()
                        val db = if (rms > 1e-6f) 20f * log10(rms) else -100f
                        // Map -52 dB (quiet room) .. -12 dB (clear speech) -> 0.0 .. 1.0
                        val normalized = ((db + 52f) / 40f).coerceIn(0f, 1f)
                        onAudioLevel(normalized)
                        onAudioChunk(floatBuf, read)
                    } else if (read < 0) {
                        Log.w(TAG, "AudioRecord.read error: $read")
                        break
                    }
                }
            } catch (e: Exception) {
                Log.e(TAG, "Audio capture loop error", e)
            } finally {
                try {
                    if (recorder.recordingState == AudioRecord.RECORDSTATE_RECORDING) {
                        recorder.stop()
                    }
                } catch (_: Exception) {
                }
                recorder.release()
                onAudioLevel(0f)
            }
        }, "VoiceCapture-16k").apply { start() }

        return true
    }

    fun stop() {
        running = false
        try {
            recordThread?.join(400)
        } catch (_: InterruptedException) {
        }
        recordThread = null
    }
}
