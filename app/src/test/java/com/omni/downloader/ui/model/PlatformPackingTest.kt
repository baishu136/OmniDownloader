package com.omni.downloader.ui.model

import org.junit.Assert.*
import org.junit.Test

class PlatformPackingTest {
    @Test fun collapsedLayoutStopsMeasuringAtOverflow() {
        var measured = 0
        val widths = generateSequence { 70 }.take(100).onEach { measured++ }
        assertEquals(5, collapsedPlatformCount(240, widths, 10, 30))
        assertEquals(6, measured)
    }

    @Test fun reservesToggleOnSecondRowInsteadOfOverflowingToThird() {
        assertEquals(5, collapsedPlatformCount(240, List(8) { 70 }, 10, 30))
        assertEquals(6, collapsedPlatformCount(300, List(8) { 70 }, 10, 30))
    }
    @Test fun wideScreensShowEverythingAndLargeTextUsesFewerItems() {
        assertEquals(8, collapsedPlatformCount(640, List(8) { 70 }, 10, 30))
        assertEquals(1, collapsedPlatformCount(100, List(8) { 70 }, 10, 30))
        assertEquals(0, collapsedPlatformCount(0, List(8) { 70 }, 10, 30))
    }

    @Test fun reservesCatalogToggleEvenWhenEveryChipWouldFitWithoutIt() {
        assertEquals(7, collapsedPlatformCount(310, List(8) { 70 }, 10, 48))
    }
}
