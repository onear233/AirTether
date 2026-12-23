package com.bthotspot.android.notification

/**
 * Extracts 4~8 digit verification codes (OTP) from SMS and app notifications
 * in both Chinese and English, with keyword proximity scoring and deduplication.
 */
object OtpExtractor {

    private val KEYWORDS = listOf(
        "验证码", "校验码", "动态码", "动态密码", "登录码", "确认码", "安全码", "一次性密码", "随机码",
        "verification code", "verify code", "passcode", "security code", "auth code", "login code",
        "one-time password", "one-time code", "otp", "pin code"
    )

    // Matches 4..8 digit codes not embedded inside a longer number (e.g. phone number / order ID)
    private val DIGIT_CODE_REGEX = Regex("""(?<![0-9A-Za-z])(\d{4,8})(?![0-9A-Za-z])""")

    @Volatile
    private var lastCode: String = ""

    @Volatile
    private var lastSentAtMs: Long = 0L

    fun extract(title: String, text: String): String? {
        val combined = "$title $text".trim()
        if (combined.length < 4) return null

        val lower = combined.lowercase()
        val keywordPos = KEYWORDS
            .map { lower.indexOf(it) }
            .filter { it >= 0 }
            .minOrNull() ?: return null

        val candidates = DIGIT_CODE_REGEX.findAll(combined)
            .map { it.range.first to it.groupValues[1] }
            .filter { (_, code) -> !isLikelyYearOrInvalid(code) }
            .toList()

        if (candidates.isEmpty()) return null

        // Prefer the candidate closest to the verification keyword (bias slightly toward codes appearing after keyword)
        val best = candidates.minByOrNull { (pos, _) ->
            val dist = kotlin.math.abs(pos - keywordPos)
            if (pos >= keywordPos) dist else dist + 15
        }?.second ?: return null

        val now = System.currentTimeMillis()
        if (best == lastCode && now - lastSentAtMs < 30_000L) {
            return null
        }
        lastCode = best
        lastSentAtMs = now
        return best
    }

    private fun isLikelyYearOrInvalid(code: String): Boolean {
        if (code.length == 4) {
            val v = code.toIntOrNull() ?: return false
            if (v in 2020..2035) return true
        }
        return false
    }
}
