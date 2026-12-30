package com.omni.downloader.ui.design

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class BackHandoffTest {
    @Test fun releaseAndReversalStayOnTheGestureTrackOnBothEdges() {
        for (edge in listOf(-1, 1)) {
            for (release in listOf(0.01f, 0.3f, 0.6f, 0.99f)) {
                val motion = BackHandoff(release, edge)
                assertEquals(edge * 0.36f * release, motion.translation(release), 0.0001f)
                assertEquals(release, motion.gestureFraction(release), 0.0001f)
                assertEquals(edge.toFloat(), motion.translation(1f), 0.0001f)
                assertEquals(0f, motion.gestureFraction(1f), 0.0001f)
                assertEquals(0f, motion.translation(0f), 0.0001f)
                var last = 0f
                for (frame in 0..100) {
                    val p = frame / 100f
                    val x = edge * motion.translation(p)
                    assertTrue(x in last..1f)
                    assertTrue(motion.gestureFraction(p) in 0f..release)
                    last = x
                }
            }
        }
    }
}
