package com.local.voicetranscription.service

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.util.Log
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import com.local.voicetranscription.R
import com.local.voicetranscription.asr.TinyAsrEngine
import com.local.voicetranscription.audio.AudioCapture
import java.util.concurrent.Executors

/**
 * Short-lived microphone Foreground Service required by Android 14+ to record audio
 * when triggered from a system overlay. Starts when the user taps the hover button
 * and stops itself immediately upon finish or cancel.
 */
class DictationForegroundService : Service() {

    companion object {
        private const val TAG = "DictationFgService"
        private const val CHANNEL_ID = "voice_dictation_channel"
        private const val NOTIFICATION_ID = 4102

        private const val ACTION_START = "com.local.voicetranscription.ACTION_START"
        private const val ACTION_FINISH = "com.local.voicetranscription.ACTION_FINISH"
        private const val ACTION_CANCEL = "com.local.voicetranscription.ACTION_CANCEL"
        private const val EXTRA_CONTEXT_TITLE = "extra_context_title"
        private const val EXTRA_CONTEXT_BEFORE = "extra_context_before"

        @Volatile
        private var levelCallback: ((Float) -> Unit)? = null

        @Volatile
        private var resultCallback: ((String) -> Unit)? = null

        @Volatile
        private var errorCallback: ((String) -> Unit)? = null

        fun startRecording(
            context: Context,
            contextTitle: String? = null,
            contextBeforeCaret: String? = null,
            onLevel: (Float) -> Unit,
            onError: (String) -> Unit
        ) {
            levelCallback = onLevel
            errorCallback = onError
            val intent = Intent(context, DictationForegroundService::class.java).apply {
                action = ACTION_START
                putExtra(EXTRA_CONTEXT_TITLE, contextTitle)
                putExtra(EXTRA_CONTEXT_BEFORE, contextBeforeCaret)
            }
            ContextCompat.startForegroundService(context, intent)
        }

        fun finishRecording(context: Context, onResult: (String) -> Unit) {
            resultCallback = onResult
            val intent = Intent(context, DictationForegroundService::class.java).apply {
                action = ACTION_FINISH
            }
            context.startService(intent)
        }

        fun cancelRecording(context: Context) {
            val intent = Intent(context, DictationForegroundService::class.java).apply {
                action = ACTION_CANCEL
            }
            context.startService(intent)
        }
    }

    private val mainHandler = Handler(Looper.getMainLooper())
    private val controlExecutor = Executors.newSingleThreadExecutor()
    private var audioCapture: AudioCapture? = null
    private lateinit var engine: TinyAsrEngine

    override fun onCreate() {
        super.onCreate()
        engine = TinyAsrEngine.getInstance(applicationContext)
        ensureNotificationChannel()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_START -> handleStart(
                intent.getStringExtra(EXTRA_CONTEXT_TITLE),
                intent.getStringExtra(EXTRA_CONTEXT_BEFORE)
            )
            ACTION_FINISH -> handleFinish()
            ACTION_CANCEL -> handleCancel()
            else -> stopSelf()
        }
        return START_NOT_STICKY
    }

    private fun handleStart(contextTitle: String?, contextBeforeCaret: String?) {
        try {
            val notification = buildNotification()
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                startForeground(
                    NOTIFICATION_ID,
                    notification,
                    ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE
                )
            } else {
                startForeground(NOTIFICATION_ID, notification)
            }
        } catch (e: Exception) {
            Log.e(TAG, "Failed to enter microphone foreground state", e)
            notifyError("Microphone permission or foreground service blocked")
            stopSelf()
            return
        }

        controlExecutor.execute {
            audioCapture?.stop()
            audioCapture = null

            val sessionOk = engine.startSession(contextTitle, contextBeforeCaret)
            if (!sessionOk) {
                notifyError("Failed to initialize speech engine")
                stopSelfOnMain()
                return@execute
            }

            val capture = AudioCapture(
                onAudioChunk = { pcm, count ->
                    engine.pushAudioAsync(pcm, count)
                },
                onAudioLevel = { level ->
                    levelCallback?.invoke(level)
                }
            )

            if (!capture.start()) {
                engine.cancelSession()
                notifyError("Could not open microphone")
                stopSelfOnMain()
                return@execute
            }

            audioCapture = capture
            Log.i(TAG, "Dictation recording started")
        }
    }

    private fun handleFinish() {
        controlExecutor.execute {
            audioCapture?.stop()
            audioCapture = null

            val transcript = engine.finishSession()
            Log.i(TAG, "Dictation finished (${transcript.length} chars)")

            val cb = resultCallback
            resultCallback = null
            mainHandler.post {
                cb?.invoke(transcript)
                stopForegroundCompat()
                stopSelf()
            }
        }
    }

    private fun handleCancel() {
        controlExecutor.execute {
            audioCapture?.stop()
            audioCapture = null
            engine.cancelSession()
            Log.i(TAG, "Dictation cancelled")
            stopSelfOnMain()
        }
    }

    private fun notifyError(msg: String) {
        val cb = errorCallback
        mainHandler.post { cb?.invoke(msg) }
    }

    private fun stopSelfOnMain() {
        mainHandler.post {
            stopForegroundCompat()
            stopSelf()
        }
    }

    private fun stopForegroundCompat() {
        try {
            stopForeground(STOP_FOREGROUND_REMOVE)
        } catch (_: Exception) {
        }
    }

    override fun onDestroy() {
        audioCapture?.stop()
        audioCapture = null
        levelCallback = null
        errorCallback = null
        super.onDestroy()
    }

    private fun ensureNotificationChannel() {
        val nm = getSystemService(NotificationManager::class.java)
        if (nm.getNotificationChannel(CHANNEL_ID) == null) {
            val channel = NotificationChannel(
                CHANNEL_ID,
                "NanoScribe",
                NotificationManager.IMPORTANCE_LOW
            ).apply {
                description = "Android Speech To Text based on TinyASR"
                setShowBadge(false)
            }
            nm.createNotificationChannel(channel)
        }
    }

    private fun buildNotification(): Notification {
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_nanoscribe_logo)
            .setContentTitle("NanoScribe Listening…")
            .setContentText("Android Speech To Text based on TinyASR")
            .setOngoing(true)
            .setSilent(true)
            .setPriority(NotificationCompat.PRIORITY_LOW)
            .build()
    }
}
