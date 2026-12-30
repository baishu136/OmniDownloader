package com.omni.downloader.ui.design

import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.staticCompositionLocalOf
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.collectLatest

internal val LocalTabReselection = staticCompositionLocalOf<SharedFlow<Unit>?> { null }

@Composable
internal fun ScrollToTopOnReselect(list: LazyListState?) {
    val events = LocalTabReselection.current ?: return
    if (list == null || !LocalTabActive.current) return
    val reducedMotion = OmniMotion.rememberReducedMotion()
    LaunchedEffect(list, events, reducedMotion) {
        events.collectLatest { list.scrollToTop(reducedMotion) }
    }
}

internal suspend fun LazyListState.scrollToTop(reducedMotion: Boolean) {
    if (!canScrollBackward && !isScrollInProgress) return
    // 长列表逐项滚过会触发大量不必要的图片加载。
    if (reducedMotion || firstVisibleItemIndex > 30) scrollToItem(0)
    else animateScrollToItem(0)
}
