package com.local.voicetranscription.polish

import java.util.Locale

/**
 * Fast (<1 ms), zero-memory deterministic post-processor used when Enhanced Intelligent Processing
 * is enabled without an imported GGUF neural model (or as a safe fallback if neural inference is
 * cancelled or rejected by output guardrails).
 *
 * Handles:
 * 1. Hesitation filler removal ("um", "uh", "erm", "er", "ah", "hmm") + capitalization repair
 * 2. Immediate stutter deduplication ("I I think" -> "I think") while keeping valid doubles ("had had")
 * 3. Clear spoken numbered lists ("one green, two yellow, three blue" -> multi-line 1/2/3 list)
 */
object RuleBasedCleaner {

    private val FILLER_REGEX = Regex(
        """(?i)(?:^|(?<=[ \t\n,.!?;:]))(?:u+m+|u+h+|e+r+m*|a+h+|h+m+)(?=$|[ \t\n,.!?;:])[,]?[ \t]*"""
    )

    private val ALLOWED_DOUBLES = setOf("had", "that", "very", "really", "bye", "no", "so", "ha")

    private val STUTTER_REGEX = Regex("""(?i)\b([a-z']+)\s+\1\b""")

    private val SPOKEN_NUM_MAP = mapOf(
        "one" to 1, "1" to 1, "1." to 1,
        "two" to 2, "2" to 2, "2." to 2,
        "three" to 3, "3" to 3, "3." to 3,
        "four" to 4, "4" to 4, "4." to 4,
        "five" to 5, "5" to 5, "5." to 5,
        "six" to 6, "6" to 6, "6." to 6,
        "seven" to 7, "7" to 7, "7." to 7,
        "eight" to 8, "8" to 8, "8." to 8,
        "nine" to 9, "9" to 9, "9." to 9,
        "ten" to 10, "10" to 10, "10." to 10
    )

    fun clean(raw: String, allowMultiLineLists: Boolean = true): String {
        if (raw.isBlank()) return raw

        // 1. Strip standalone hesitation fillers
        var text = FILLER_REGEX.replace(raw, " ")

        // Clean orphaned leading/double punctuation left behind by removed fillers (preserving \n / \n\n paragraphs)
        text = text.replace(Regex("""[ \t]+([,.!?;:])"""), "$1")
        text = text.replace(Regex("""([.!?])[ \t]*,+[ \t]*"""), "$1 ")
        text = text.replace(Regex("""^[,;:]+[ \t]*"""), "")
        text = text.replace(Regex("""[ \t]{2,}"""), " ")
        text = text.replace(Regex("""[ \t]*\r?\n[ \t]*"""), "\n")
        text = text.replace(Regex("""\n{3,}"""), "\n\n").trim()

        // 2. Deduplicate immediate accidental word stutters
        text = STUTTER_REGEX.replace(text) { match ->
            val word = match.groupValues[1]
            if (word.lowercase(Locale.ROOT) in ALLOWED_DOUBLES) match.value else word
        }

        // 3. Spoken sequential list formatting (1..N where N >= 3) on multi-line inputs
        if (allowMultiLineLists) {
            text = tryFormatSpokenList(text)
        }

        // 4. Repair sentence-start capitalization after leading filler removal
        text = repairSentenceCapitalization(text)

        return text.trim()
    }

    fun hasListCues(raw: String): Boolean {
        val lower = raw.lowercase(Locale.ROOT)
        val has123 = (Regex("""\b(one|1)\b""").containsMatchIn(lower) &&
            Regex("""\b(two|2)\b""").containsMatchIn(lower) &&
            Regex("""\b(three|3)\b""").containsMatchIn(lower))
        val hasOrdinals = (Regex("""\bfirst\b""").containsMatchIn(lower) &&
            Regex("""\bsecond\b""").containsMatchIn(lower) &&
            Regex("""\bthird\b""").containsMatchIn(lower))
        val hasKeyword = Regex("""\b(bullet points?|numbered list|make a list)\b""").containsMatchIn(lower)
        return has123 || hasOrdinals || hasKeyword
    }

    private fun tryFormatSpokenList(input: String): String {
        // Match sequential markers "one/1 <item>, two/2 <item>, three/3 <item>..."
        val tokenRegex = Regex("""(?i)(?:^|[,;.]\s+|\s+)\b(one|two|three|four|five|six|seven|eight|nine|ten|[1-9]|10)\.?(?=\s+[a-z0-9])""")
        val matches = tokenRegex.findAll(input).toList()
        if (matches.size < 3) return input

        // Find a contiguous run starting at 1 -> 2 -> 3 ...
        var startIdx = -1
        for (i in 0..matches.size - 3) {
            val n1 = SPOKEN_NUM_MAP[matches[i].groupValues[1].lowercase(Locale.ROOT)] ?: continue
            val n2 = SPOKEN_NUM_MAP[matches[i + 1].groupValues[1].lowercase(Locale.ROOT)] ?: continue
            val n3 = SPOKEN_NUM_MAP[matches[i + 2].groupValues[1].lowercase(Locale.ROOT)] ?: continue
            if (n1 == 1 && n2 == 2 && n3 == 3) {
                startIdx = i
                break
            }
        }
        if (startIdx < 0) return input

        val seqMatches = mutableListOf<MatchResult>()
        var expected = 1
        for (i in startIdx until matches.size) {
            val num = SPOKEN_NUM_MAP[matches[i].groupValues[1].lowercase(Locale.ROOT)] ?: break
            if (num == expected) {
                seqMatches.add(matches[i])
                expected++
            } else if (num > expected) {
                break
            }
        }
        if (seqMatches.size < 3) return input

        val prefix = input.substring(0, seqMatches.first().range.first).trim().trimEnd(',', ':', ';', '.')
        val sb = StringBuilder()
        if (prefix.isNotEmpty()) {
            sb.append(prefix).append(":\n")
        }

        for (i in seqMatches.indices) {
            val itemStart = seqMatches[i].range.last + 1
            val itemEnd = if (i + 1 < seqMatches.size) seqMatches[i + 1].range.first else input.length
            var item = input.substring(itemStart, itemEnd).trim().trim(',', ';')
            if (i + 1 < seqMatches.size) {
                item = item.trimEnd('.')
                item = item.replace(Regex("""(?i)\s+\band\s*$"""), "")
            }
            if (item.isNotEmpty()) {
                item = item.replaceFirstChar { ch -> if (ch.isLowerCase()) ch.titlecase(Locale.ROOT) else ch.toString() }
                if (i > 0) sb.append('\n')
                sb.append("${i + 1}. ").append(item)
            }
        }
        return sb.toString()
    }

    private fun repairSentenceCapitalization(text: String): String {
        if (text.isEmpty()) return text
        val chars = text.toCharArray()
        var capNext = true
        for (i in chars.indices) {
            val c = chars[i]
            if (capNext && c.isLetter()) {
                chars[i] = c.uppercaseChar()
                capNext = false
            } else if (c == '.' || c == '!' || c == '?') {
                capNext = true
            } else if (!c.isWhitespace() && c != '"' && c != '\'' && c != '(') {
                capNext = false
            }
        }
        return String(chars)
    }
}
