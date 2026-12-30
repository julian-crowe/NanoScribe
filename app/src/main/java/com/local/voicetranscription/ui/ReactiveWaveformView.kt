package com.local.voicetranscription.ui

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.RectF
import android.util.AttributeSet
import android.view.View
import kotlin.math.PI
import kotlin.math.sin

/**
 * Lightweight 60fps reactive voice waveform indicator.
 * Renders 11 sleek rounded dots/bars that smoothly expand vertically with live mic RMS volume.
 */
class ReactiveWaveformView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null,
    defStyleAttr: Int = 0
) : View(context, attrs, defStyleAttr) {

    private val barCount = 11
    private val currentHeights = FloatArray(barCount) { 0f }
    private val envelope = FloatArray(barCount) { i ->
        // Bell-curve weighting: center bars taller, outer bars taper gracefully
        val norm = i.toFloat() / (barCount - 1).toFloat() // 0..1
        0.38f + 0.62f * sin(norm * PI).toFloat()
    }

    @Volatile
    private var targetLevel = 0f
    private var phase = 0f
    private var animating = false

    private val activePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = 0xFF1EE3FF.toInt() // NanoScribe electric cyan
        style = Paint.Style.FILL
    }

    private val idlePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = 0xFF6B8499.toInt() // Soft cool dot color when silent
        style = Paint.Style.FILL
    }

    private val barRect = RectF()

    private val frameRunnable = object : Runnable {
        override fun run() {
            if (!animating) return
            phase += 0.24f
            val lvl = targetLevel
            for (i in 0 until barCount) {
                // Organic per-bar shimmer modulated by live speech volume
                val ripple = 0.72f + 0.28f * sin(phase + i * 0.75f).toFloat()
                val desired = (lvl * envelope[i] * ripple).coerceIn(0f, 1f)
                val cur = currentHeights[i]
                // Fast attack, smooth decay
                val alpha = if (desired > cur) 0.42f else 0.18f
                currentHeights[i] = cur + (desired - cur) * alpha
            }
            invalidate()
            postOnAnimation(this)
        }
    }

    fun setAudioLevel(level: Float) {
        targetLevel = level.coerceIn(0f, 1f)
    }

    fun startAnimating() {
        if (animating) return
        animating = true
        postOnAnimation(frameRunnable)
    }

    fun stopAnimating() {
        animating = false
        removeCallbacks(frameRunnable)
        targetLevel = 0f
        for (i in 0 until barCount) currentHeights[i] = 0f
        invalidate()
    }

    override fun onDetachedFromWindow() {
        super.onDetachedFromWindow()
        stopAnimating()
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        val w = width - paddingLeft - paddingRight
        val h = height - paddingTop - paddingBottom
        if (w <= 0 || h <= 0) return

        val density = resources.displayMetrics.density
        val barWidth = 3.2f * density
        val minBarHeight = barWidth // Resting state looks like crisp circular dots
        val maxBarHeight = h * 0.86f
        val totalBarsWidth = barWidth * barCount
        val gap = if (barCount > 1) (w - totalBarsWidth) / (barCount - 1) else 0f
        val centerY = paddingTop + h / 2f
        val cornerRadius = barWidth / 2f

        for (i in 0 until barCount) {
            val amplitude = currentHeights[i]
            val barH = minBarHeight + (maxBarHeight - minBarHeight) * amplitude
            val left = paddingLeft + i * (barWidth + gap)
            val top = centerY - barH / 2f
            barRect.set(left, top, left + barWidth, top + barH)

            val paint = if (amplitude > 0.06f) activePaint else idlePaint
            canvas.drawRoundRect(barRect, cornerRadius, cornerRadius, paint)
        }
    }
}
