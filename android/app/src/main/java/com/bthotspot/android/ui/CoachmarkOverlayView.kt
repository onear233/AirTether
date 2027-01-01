package com.bthotspot.android.ui

import android.content.Context
import android.content.res.ColorStateList
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RectF
import android.graphics.Typeface
import android.util.AttributeSet
import android.view.Gravity
import android.view.View
import android.view.animation.OvershootInterpolator
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import androidx.core.content.ContextCompat
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import com.bthotspot.android.R
import com.google.android.material.button.MaterialButton
import com.google.android.material.card.MaterialCardView
import kotlin.math.min
import kotlin.math.roundToInt

class CoachmarkOverlayView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null,
    defStyleAttr: Int = 0
) : FrameLayout(context, attrs, defStyleAttr) {

    private val density = resources.displayMetrics.density
    private val spotlightPad = 6f * density
    private val spotlightRadius = 22f * density
    private val arrowHeight = 11f * density
    private val arrowHalfWidth = 10f * density
    private val arrowGap = 6f * density

    private val backdropPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.argb(176, 10, 14, 24)
        style = Paint.Style.FILL
    }
    private val highlightStrokePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = ContextCompat.getColor(context, R.color.accent_blue)
        style = Paint.Style.STROKE
        strokeWidth = 2.5f * density
    }
    private val arrowFillPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = ContextCompat.getColor(context, R.color.card_bg)
        style = Paint.Style.FILL
    }
    private val arrowStrokePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = ContextCompat.getColor(context, R.color.accent_blue)
        style = Paint.Style.STROKE
        strokeWidth = 1.5f * density
        strokeJoin = Paint.Join.ROUND
    }

    private val backdropPath = Path().apply { fillType = Path.FillType.EVEN_ODD }
    private val spotlightRect = RectF()
    private val arrowPath = Path()
    private var rawTargetRect: RectF? = null
    private var showArrow = false
    private var arrowPointUp = true
    private var arrowTipX = 0f
    private var arrowBaseY = 0f

    private var topInsetPx = 0
    private var bottomInsetPx = 0

    private val tooltipCard: MaterialCardView
    private val completionEmblem: FrameLayout
    private val headerRow: LinearLayout
    private val tvStepBadge: TextView
    private val btnSkip: MaterialButton
    private val tvTitle: TextView
    private val tvBody: TextView
    private val btnNext: MaterialButton

    private var onNextListener: (() -> Unit)? = null
    private var onSkipListener: (() -> Unit)? = null

    init {
        setWillNotDraw(false)
        isClickable = true
        isFocusable = true
        alpha = 0f

        val cardBg = ContextCompat.getColor(context, R.color.card_bg)
        val accentBlue = ContextCompat.getColor(context, R.color.accent_blue)
        val textPrimary = ContextCompat.getColor(context, R.color.text_primary)
        val textSecondary = ContextCompat.getColor(context, R.color.text_secondary)

        tooltipCard = MaterialCardView(context).apply {
            radius = 22f * density
            cardElevation = 10f * density
            setCardBackgroundColor(cardBg)
            strokeColor = accentBlue
            strokeWidth = (1.5f * density).roundToInt().coerceAtLeast(1)
        }

        val inner = LinearLayout(context).apply {
            orientation = LinearLayout.VERTICAL
            val padH = (20 * density).roundToInt()
            val padV = (18 * density).roundToInt()
            setPadding(padH, padV, padH, padV)
        }

        // Completion emblem (only visible when targetRect == null)
        completionEmblem = FrameLayout(context).apply {
            visibility = View.GONE
            background = ContextCompat.getDrawable(context, R.drawable.bg_circle_green)
            val size = (54 * density).roundToInt()
            layoutParams = LinearLayout.LayoutParams(size, size).apply {
                gravity = Gravity.CENTER_HORIZONTAL
                bottomMargin = (14 * density).roundToInt()
            }
            addView(ImageView(context).apply {
                setImageResource(R.drawable.ic_feat_check)
                imageTintList = ColorStateList.valueOf(ContextCompat.getColor(context, R.color.status_green))
                val iconSize = (28 * density).roundToInt()
                layoutParams = LayoutParams(iconSize, iconSize, Gravity.CENTER)
            })
        }
        inner.addView(completionEmblem)

        // Header row: Step badge + Skip button
        headerRow = LinearLayout(context).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply {
                bottomMargin = (8 * density).roundToInt()
            }
        }

        tvStepBadge = TextView(context).apply {
            background = ContextCompat.getDrawable(context, R.drawable.bg_pill_blue)
            setTextColor(accentBlue)
            textSize = 11.5f
            setTypeface(null, Typeface.BOLD)
            val pH = (10 * density).roundToInt()
            val pV = (4 * density).roundToInt()
            setPadding(pH, pV, pH, pV)
        }
        headerRow.addView(tvStepBadge)

        val spacer = View(context).apply {
            layoutParams = LinearLayout.LayoutParams(0, 1, 1f)
        }
        headerRow.addView(spacer)

        btnSkip = MaterialButton(
            context,
            null,
            com.google.android.material.R.attr.borderlessButtonStyle
        ).apply {
            text = "跳过"
            textSize = 13f
            setTextColor(textSecondary)
            minWidth = 0
            minHeight = 0
            insetTop = 0
            insetBottom = 0
            val pH = (10 * density).roundToInt()
            val pV = (4 * density).roundToInt()
            setPadding(pH, pV, pH, pV)
            setOnClickListener { onSkipListener?.invoke() }
        }
        headerRow.addView(btnSkip)
        inner.addView(headerRow)

        tvTitle = TextView(context).apply {
            setTextColor(textPrimary)
            textSize = 17f
            setTypeface(null, Typeface.BOLD)
        }
        inner.addView(tvTitle)

        tvBody = TextView(context).apply {
            setTextColor(textSecondary)
            textSize = 14f
            setLineSpacing(4f * density, 1f)
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply {
                topMargin = (8 * density).roundToInt()
            }
        }
        inner.addView(tvBody)

        btnNext = MaterialButton(context).apply {
            text = "下一步"
            textSize = 14f
            cornerRadius = (14 * density).roundToInt()
            insetTop = 0
            insetBottom = 0
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                (46 * density).roundToInt()
            ).apply {
                topMargin = (16 * density).roundToInt()
            }
            setOnClickListener { onNextListener?.invoke() }
        }
        inner.addView(btnNext)

        tooltipCard.addView(inner)
        addView(tooltipCard, LayoutParams(LayoutParams.WRAP_CONTENT, LayoutParams.WRAP_CONTENT))

        ViewCompat.setOnApplyWindowInsetsListener(this) { _, insets ->
            val bars = insets.getInsets(WindowInsetsCompat.Type.systemBars())
            topInsetPx = bars.top
            bottomInsetPx = bars.bottom
            if (width > 0 && height > 0) {
                positionCard()
                invalidate()
            }
            insets
        }
    }

    fun showStep(
        targetRect: RectF?,
        stepBadge: String?,
        title: String,
        body: String,
        actionLabel: String,
        isCompletion: Boolean = false,
        onNext: () -> Unit,
        onSkip: () -> Unit
    ) {
        onNextListener = onNext
        onSkipListener = onSkip

        rawTargetRect = targetRect?.let { RectF(it) }
        if (targetRect != null) {
            spotlightRect.set(
                (targetRect.left - spotlightPad).coerceAtLeast(4f * density),
                (targetRect.top - spotlightPad).coerceAtLeast(4f * density),
                (targetRect.right + spotlightPad).coerceAtMost(if (width > 0) width - 4f * density else targetRect.right + spotlightPad),
                (targetRect.bottom + spotlightPad).coerceAtMost(if (height > 0) height - 4f * density else targetRect.bottom + spotlightPad)
            )
        } else {
            spotlightRect.setEmpty()
        }

        completionEmblem.visibility = if (isCompletion) View.VISIBLE else View.GONE
        headerRow.visibility = if (isCompletion) View.GONE else View.VISIBLE
        if (!stepBadge.isNullOrBlank()) {
            tvStepBadge.text = stepBadge
            tvStepBadge.visibility = View.VISIBLE
        } else {
            tvStepBadge.visibility = View.GONE
        }
        tvTitle.text = title
        tvTitle.gravity = if (isCompletion) Gravity.CENTER_HORIZONTAL else Gravity.START
        tvBody.text = body
        tvBody.gravity = if (isCompletion) Gravity.CENTER_HORIZONTAL else Gravity.START
        btnNext.text = actionLabel

        if (width == 0 || height == 0) {
            post {
                positionCard()
                animateIn()
                invalidate()
            }
        } else {
            positionCard()
            animateIn()
            invalidate()
        }
    }

    private fun animateIn() {
        if (alpha < 0.99f) {
            animate().cancel()
            animate().alpha(1f).setDuration(200L).start()
        }
        tooltipCard.animate().cancel()
        tooltipCard.scaleX = 0.94f
        tooltipCard.scaleY = 0.94f
        tooltipCard.alpha = 0f
        tooltipCard.animate()
            .scaleX(1f)
            .scaleY(1f)
            .alpha(1f)
            .setDuration(240L)
            .setInterpolator(OvershootInterpolator(1.05f))
            .start()
    }

    fun dismiss(onEnd: (() -> Unit)? = null) {
        animate().cancel()
        animate()
            .alpha(0f)
            .setDuration(180L)
            .withEndAction {
                onEnd?.invoke()
            }
            .start()
    }

    private fun positionCard() {
        if (width == 0 || height == 0) return

        val sideMargin = (18 * density).roundToInt()
        val maxCardW = min(width - sideMargin * 2, (380 * density).roundToInt()).coerceAtLeast(100)
        tooltipCard.measure(
            MeasureSpec.makeMeasureSpec(maxCardW, MeasureSpec.EXACTLY),
            MeasureSpec.makeMeasureSpec(0, MeasureSpec.UNSPECIFIED)
        )
        val cardW = tooltipCard.measuredWidth
        val cardH = tooltipCard.measuredHeight

        val cardLeft = ((width - cardW) / 2f).roundToInt()
        val minTop = topInsetPx + (12 * density).roundToInt()
        val maxTop = (height - bottomInsetPx - cardH - (12 * density).roundToInt()).coerceAtLeast(minTop)

        val target = rawTargetRect
        if (target == null || spotlightRect.isEmpty) {
            showArrow = false
            val centeredTop = ((height - cardH) / 2f).roundToInt().coerceIn(minTop, maxTop)
            tooltipCard.layoutParams = LayoutParams(cardW, cardH).apply {
                leftMargin = cardLeft
                topMargin = centeredTop
            }
            return
        }

        val spaceBelow = (height - bottomInsetPx) - spotlightRect.bottom
        val spaceAbove = spotlightRect.top - topInsetPx
        val neededWithArrow = cardH + arrowHeight + arrowGap

        val placeBelow = when {
            spaceBelow >= neededWithArrow -> true
            spaceAbove >= neededWithArrow -> false
            else -> spaceBelow >= spaceAbove
        }

        val desiredTop = if (placeBelow) {
            (spotlightRect.bottom + arrowGap + arrowHeight).roundToInt()
        } else {
            (spotlightRect.top - arrowGap - arrowHeight - cardH).roundToInt()
        }
        val finalTop = desiredTop.coerceIn(minTop, maxTop)

        tooltipCard.layoutParams = LayoutParams(cardW, cardH).apply {
            leftMargin = cardLeft
            topMargin = finalTop
        }

        // Only draw the speech pointer if the card actually sits outside the spotlight without overlapping it
        if (placeBelow && finalTop >= spotlightRect.bottom + arrowHeight * 0.6f) {
            showArrow = true
            arrowPointUp = true
            arrowBaseY = finalTop.toFloat() + 1f
            arrowTipX = target.centerX().coerceIn(
                cardLeft + 26f * density,
                cardLeft + cardW - 26f * density
            )
        } else if (!placeBelow && finalTop + cardH <= spotlightRect.top - arrowHeight * 0.6f) {
            showArrow = true
            arrowPointUp = false
            arrowBaseY = (finalTop + cardH).toFloat() - 1f
            arrowTipX = target.centerX().coerceIn(
                cardLeft + 26f * density,
                cardLeft + cardW - 26f * density
            )
        } else {
            showArrow = false
        }
    }

    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
        super.onSizeChanged(w, h, oldw, oldh)
        if (w > 0 && h > 0) {
            positionCard()
        }
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        val w = width.toFloat()
        val h = height.toFloat()
        if (w <= 0f || h <= 0f) return

        backdropPath.reset()
        backdropPath.addRect(0f, 0f, w, h, Path.Direction.CW)
        if (!spotlightRect.isEmpty) {
            backdropPath.addRoundRect(spotlightRect, spotlightRadius, spotlightRadius, Path.Direction.CW)
        }
        canvas.drawPath(backdropPath, backdropPaint)

        if (!spotlightRect.isEmpty) {
            canvas.drawRoundRect(spotlightRect, spotlightRadius, spotlightRadius, highlightStrokePaint)
        }

        if (showArrow) {
            arrowPath.reset()
            if (arrowPointUp) {
                arrowPath.moveTo(arrowTipX - arrowHalfWidth, arrowBaseY)
                arrowPath.lineTo(arrowTipX, arrowBaseY - arrowHeight)
                arrowPath.lineTo(arrowTipX + arrowHalfWidth, arrowBaseY)
            } else {
                arrowPath.moveTo(arrowTipX - arrowHalfWidth, arrowBaseY)
                arrowPath.lineTo(arrowTipX, arrowBaseY + arrowHeight)
                arrowPath.lineTo(arrowTipX + arrowHalfWidth, arrowBaseY)
            }
            canvas.drawPath(arrowPath, arrowFillPaint)
            canvas.drawPath(arrowPath, arrowStrokePaint)
        }
    }
}
