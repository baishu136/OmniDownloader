package com.omni.downloader.ui.design

import androidx.compose.foundation.background
import androidx.compose.ui.graphics.toPixelMap
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Home
import androidx.compose.material.icons.outlined.Home
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.layout.LayoutCoordinates
import androidx.compose.ui.layout.layout
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.test.*
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.launch
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.collect
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import java.util.concurrent.atomic.AtomicInteger

class RetainedTabHostTest {
    @get:Rule val compose = createComposeRule()

    @Test fun mainTabReleaseKeepsOldPositionAndDoesNotMoveHome() {
        val motion = RootTabBackMotion()
        val state = HierarchyTransitionState(2)
        lateinit var child: LayoutCoordinates
        lateinit var scope: kotlinx.coroutines.CoroutineScope
        fun center() = child.localToRoot(Offset(child.size.width / 2f, 0f)).x
        compose.mainClock.autoAdvance = false
        try {
            compose.setContent {
                scope = rememberCoroutineScope()
                androidx.compose.foundation.layout.Box(Modifier.fillMaxSize().then(motion.layer(state, false))) {
                    androidx.compose.foundation.layout.Box(Modifier.fillMaxSize().onGloballyPositioned { child = it })
                }
            }
            compose.mainClock.advanceTimeBy(48)
            val original = compose.runOnIdle { center() }
            for (edge in listOf(-1, 1)) {
                compose.runOnIdle {
                    state.displayedTab = 2
                    scope.launch { motion.drag(2, edge, 0.7f) }
                }
                compose.mainClock.advanceTimeBy(32)
                val dragged = compose.runOnIdle { center() }
                assertTrue((dragged - original) * edge > 4f)
                compose.runOnIdle { scope.launch { motion.settle(committed = true) } }
                compose.mainClock.advanceTimeBy(32)
                compose.runOnIdle {
                    assertEquals(dragged, center(), 2f)
                    state.displayedTab = 0
                }
                compose.mainClock.advanceTimeBy(32)
                compose.runOnIdle { assertEquals(original, center(), 1f) }
                compose.mainClock.advanceTimeBy(280)
            }
            compose.runOnIdle {
                state.displayedTab = 2
                scope.launch { motion.drag(2, -1, 0.7f); motion.settle(committed = false) }
            }
            compose.mainClock.advanceTimeBy(900)
            compose.runOnIdle { assertEquals(original, center(), 1f) }
        } finally {
            compose.mainClock.autoAdvance = true
        }
    }

    @OptIn(ExperimentalComposeApi::class)
    @Test fun iconFillDoesNotRecomposeOnEveryFrame() {
        var selected by mutableStateOf(false)
        compose.mainClock.autoAdvance = false
        try {
            compose.setContent {
                NavigationFillIcon(Icons.Outlined.Home, Icons.Filled.Home, "Home", selected)
            }
            compose.runOnIdle { selected = true }
            compose.mainClock.advanceTimeBy(64)
            val recomposers = Recomposer.runningRecomposers.value
            fun changes() = recomposers.sumOf { it.changeCount }
            val before = changes()
            compose.mainClock.advanceTimeBy(144)
            val changed = changes() - before
            android.util.Log.i("OmniNavPerf", "Icon changes during 9 animation frames: $changed")
            assertTrue("Icon changes during 9 animation frames: $changed", changed <= 1)
        } finally {
            compose.mainClock.autoAdvance = true
        }
    }

    @Test fun hiddenPageStopsCollectionAndMeasurementWhileInputsAndScrollSurvive() {
        var selected by mutableIntStateOf(0)
        val collectors = AtomicInteger()
        val updates = MutableStateFlow(1)
        val measures = IntArray(3)
        val tokens = arrayOfNulls<Any>(3)
        compose.setContent {
            MaterialTheme {
                RetainedTabHost(selected, 3, Modifier.fillMaxSize()) { tab ->
                    tokens[tab] = remember { Any() }
                    val source = remember { flow {
                        collectors.incrementAndGet()
                        try { updates.collect { emit(it) } }
                        finally { collectors.decrementAndGet() }
                    } }
                    val number by source.collectAsStateWithLifecycle(0)
                    var input by rememberSaveable { mutableStateOf("") }
                    val scroll = rememberLazyListState()
                    Column(Modifier.testTag("page" + tab).layout { measurable, constraints ->
                        measures[tab]++
                        val p = measurable.measure(constraints)
                        layout(p.width, p.height) { p.place(0, 0) }
                    }) {
                        Text(number.toString())
                        BasicTextField(input, { input = it }, Modifier.testTag("input" + tab))
                        LazyColumn(state = scroll, modifier = Modifier.testTag("list" + tab)) {
                            items((0 until 200).toList(), key = { it }) { Text("row" + it, Modifier.height(48.dp)) }
                        }
                    }
                }
            }
        }
        compose.onNodeWithTag("input0").performTextInput("retained")
        compose.onNodeWithTag("list0").performScrollToIndex(100)
        val firstToken = tokens[0]
        compose.runOnIdle { selected = 1 }
        compose.waitForIdle()
        compose.onNodeWithTag("page0").assertIsNotDisplayed()
        val hiddenMeasures = measures[0]
        repeat(12) { n ->
            compose.runOnIdle { updates.value = n + 2 }
            compose.waitForIdle()
        }
        compose.runOnIdle { assertEquals("Hidden page must not remeasure for progress emissions", hiddenMeasures, measures[0]) }
        compose.runOnIdle { assertEquals(1, collectors.get()) }
        repeat(6) {
            compose.runOnIdle { selected = if (it % 2 == 0) 2 else 1 }
            compose.waitForIdle()
        }
        compose.runOnIdle {
            assertEquals(1, collectors.get())
            selected = 0
        }
        compose.onNodeWithTag("input0").assertTextContains("retained")
        compose.onNodeWithText("row100").assertIsDisplayed()
        compose.runOnIdle { assertSame(firstToken, tokens[0]); assertEquals(1, collectors.get()) }
    }
    @Test fun rightEdgeCommitContinuesFromTheDraggedPage() {
        var selected by mutableIntStateOf(1)
        var active by mutableStateOf(true)
        var handoff by mutableFloatStateOf(0f)
        val gesture = mutableFloatStateOf(0.6f)
        val state = HierarchyTransitionState(1)
        lateinit var child: LayoutCoordinates
        fun centerX(): Float {
            val width = child.size.width.toFloat()
            return child.localToRoot(Offset(width / 2, 0f)).x / width
        }
        compose.mainClock.autoAdvance = false
        try {
            compose.setContent {
                RetainedTabHost(
                    selected, 2, Modifier.fillMaxSize(), TabTransitionStyle.PAGE_HIERARCHY,
                    predictiveBackActive = active, predictiveBackProgress = gesture,
                    predictiveBackHandoffProgress = handoff, predictiveBackEdgeSign = -1,
                    onPredictiveBackHandoffConsumed = { handoff = 0f }, hierarchyState = state
                ) { tab ->
                    androidx.compose.foundation.layout.Box(
                        Modifier.fillMaxSize().onGloballyPositioned { if (tab == 1) child = it }
                    )
                }
            }
            compose.mainClock.advanceTimeBy(64)
            var dragged = 0f
            compose.runOnIdle {
                dragged = centerX()
                assertTrue("Right-edge drag should move left: $dragged", dragged < 0.45f)
                selected = 0
                active = false
                handoff = gesture.floatValue
                gesture.floatValue = 0f
            }
            compose.mainClock.advanceTimeBy(32)
            compose.runOnIdle {
                assertTrue(state.isTransitioning)
                assertEquals(0f, handoff, 0.001f)
                val released = centerX()
                assertTrue("Page jumped on release: $dragged -> $released", released <= dragged + 0.02f)
            }
            compose.mainClock.advanceTimeBy(480)
            compose.runOnIdle {
                assertEquals(0, state.displayedTab)
                assertFalse(state.isTransitioning)
                assertNull(state.outgoingTab)
            }
        } finally {
            compose.mainClock.autoAdvance = true
        }
    }

    @Test fun earlyReversalReleasesTheVisibleTabBeforeAFullFadeIn() {
        var selected by mutableIntStateOf(0)
        val state = HierarchyTransitionState(0)
        compose.mainClock.autoAdvance = false
        try {
            compose.setContent {
                RetainedTabHost(selected, 2, Modifier.fillMaxSize(), hierarchyState = state) { tab ->
                    Text("tab $tab")
                }
            }
            compose.runOnUiThread { selected = 1 }
            compose.mainClock.advanceTimeBy(48)
            compose.runOnUiThread {
                assertEquals(0, state.displayedTab)
                assertTrue(state.isTransitioning)
                selected = 0
            }
            compose.mainClock.advanceTimeBy(128)
            compose.runOnUiThread {
                assertFalse(state.isTransitioning)
                assertEquals(0, state.displayedTab)
                assertEquals(1f, state.progress.value, 0.001f)
            }
        } finally {
            compose.mainClock.autoAdvance = true
        }
    }

    @Test fun rapidTabRetargetRestoresContentAndRetainsIdentity() {
        var selected by mutableIntStateOf(0)
        val tokens = arrayOfNulls<Any>(3)
        compose.mainClock.autoAdvance = false
        compose.setContent {
            RetainedTabHost(selected, 3, Modifier.fillMaxSize()) { tab ->
                tokens[tab] = remember { Any() }
                androidx.compose.foundation.layout.Box(Modifier.fillMaxSize()
                    .testTag("rapid" + tab)
                    .then(Modifier.background(if (tab == 0) androidx.compose.ui.graphics.Color.Red else androidx.compose.ui.graphics.Color.Blue)))
            }
        }
        val original = tokens[0]
        compose.runOnUiThread { selected = 1 }
        compose.mainClock.advanceTimeBy(32)
        compose.runOnUiThread { selected = 2 }
        compose.mainClock.advanceTimeBy(32)
        compose.runOnUiThread { selected = 0 }
        compose.mainClock.advanceTimeBy(500)
        compose.mainClock.autoAdvance = true
        compose.onNodeWithTag("rapid0").assertIsDisplayed()
        compose.runOnIdle { assertSame(original, tokens[0]) }
        val bitmap = compose.onRoot().captureToImage().toPixelMap()
        assertEquals(androidx.compose.ui.graphics.Color.Red, bitmap[bitmap.width / 2, bitmap.height / 2])
    }

}
