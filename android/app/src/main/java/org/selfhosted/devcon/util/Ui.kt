package org.selfhosted.devcon.util

import android.content.Context
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.text.InputType
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import androidx.core.content.ContextCompat
import org.selfhosted.devcon.R

/** Tiny helpers for programmatic native screens (setup, pairing, share). */
object Ui {
    fun dp(ctx: Context, v: Int): Int = (v * ctx.resources.displayMetrics.density).toInt()

    fun column(ctx: Context, padDp: Int = 16): LinearLayout = LinearLayout(ctx).apply {
        orientation = LinearLayout.VERTICAL
        val p = dp(ctx, padDp)
        setPadding(p, p, p, p)
    }

    fun row(ctx: Context): LinearLayout = LinearLayout(ctx).apply {
        orientation = LinearLayout.HORIZONTAL
        gravity = Gravity.CENTER_VERTICAL
    }

    fun text(ctx: Context, s: CharSequence, sizeSp: Float = 15f, bold: Boolean = false, muted: Boolean = false): TextView =
        TextView(ctx).apply {
            text = s
            textSize = sizeSp
            setTextColor(ContextCompat.getColor(ctx, if (muted) R.color.muted else R.color.fg))
            if (bold) setTypeface(typeface, Typeface.BOLD)
            setPadding(0, dp(ctx, 4), 0, dp(ctx, 4))
            setTextIsSelectable(false)
        }

    fun button(ctx: Context, label: String, danger: Boolean = false, onClick: () -> Unit): Button = Button(ctx).apply {
        text = label
        isAllCaps = false
        setTextColor(ContextCompat.getColor(ctx, android.R.color.white))
        background = GradientDrawable().apply {
            cornerRadius = dp(ctx, 10).toFloat()
            setColor(ContextCompat.getColor(ctx, if (danger) R.color.danger else R.color.brand))
        }
        setOnClickListener { onClick() }
    }

    fun input(ctx: Context, hint: String, password: Boolean = false, number: Boolean = false): EditText = EditText(ctx).apply {
        this.hint = hint
        setTextColor(ContextCompat.getColor(ctx, R.color.fg))
        setHintTextColor(ContextCompat.getColor(ctx, R.color.muted))
        inputType = when {
            password -> InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD
            number -> InputType.TYPE_CLASS_NUMBER
            else -> InputType.TYPE_CLASS_TEXT
        }
        isSingleLine = true
    }

    fun card(ctx: Context): LinearLayout = column(ctx, 14).apply {
        background = GradientDrawable().apply {
            cornerRadius = dp(ctx, 14).toFloat()
            setColor(ContextCompat.getColor(ctx, R.color.card))
        }
    }

    fun lp(ctx: Context, topDp: Int = 8, weight: Float = 0f, width: Int = ViewGroup.LayoutParams.MATCH_PARENT): LinearLayout.LayoutParams =
        LinearLayout.LayoutParams(if (weight > 0f) 0 else width, ViewGroup.LayoutParams.WRAP_CONTENT, weight).apply {
            topMargin = dp(ctx, topDp)
        }

    fun ViewGroup.addAll(vararg views: View, topDp: Int = 8) {
        for (v in views) addView(v, lp(context, topDp))
    }
}
