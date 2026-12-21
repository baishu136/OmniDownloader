package com.omni.downloader.ui.model

/** Keep the catalog toggle within the first two rows, including on wide screens. */
internal fun collapsedPlatformCount(width: Int, chipWidths: List<Int>, gap: Int, toggleWidth: Int): Int =
    collapsedPlatformCount(width, chipWidths.asSequence(), gap, toggleWidth)

internal fun collapsedPlatformCount(width: Int, chipWidths: Sequence<Int>, gap: Int, toggleWidth: Int): Int {
    if (width <= 0) return 0
    var secondRow = false
    var used = 0
    var count = 0
    for (natural in chipWidths) {
        val item = natural.coerceIn(0, width)
        if (used > 0 && used + gap + item > width) {
            if (secondRow) break
            secondRow = true
            used = 0
        }
        used += (if (used > 0) gap else 0) + item
        if (secondRow && used + gap + toggleWidth.coerceIn(0, width) > width) break
        count++
    }
    return count
}
