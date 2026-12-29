package com.omni.downloader.ui

import android.Manifest
import android.content.ActivityNotFoundException
import android.content.Intent
import android.net.Uri
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.os.SystemClock
import android.animation.Animator
import android.animation.ValueAnimator
import android.util.Log
import android.view.View
import android.view.WindowManager
import androidx.core.splashscreen.SplashScreen.Companion.installSplashScreen
import com.omni.downloader.R
import com.omni.downloader.OmniApp
import com.omni.downloader.ui.theme.LaunchTheme
import androidx.activity.BackEventCompat
import androidx.activity.ComponentActivity
import androidx.activity.compose.PredictiveBackHandler
import androidx.activity.compose.setContent
import androidx.compose.animation.core.Animatable
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.ui.graphics.graphicsLayer
import com.omni.downloader.ui.design.OmniMotion
import com.omni.downloader.ui.design.performLightTabHaptic
import kotlinx.coroutines.CancellationException
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.WindowInsetsSides
import androidx.compose.foundation.layout.asPaddingValues
import androidx.compose.foundation.layout.calculateEndPadding
import androidx.compose.foundation.layout.calculateStartPadding
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.only
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.ui.platform.LocalLayoutDirection
import androidx.compose.material.icons.filled.Home
import androidx.compose.material.icons.filled.Download
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material.icons.automirrored.filled.PlaylistPlay
import com.omni.downloader.ui.design.NavigationFillIcon
import androidx.compose.ui.platform.testTag
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Download
import androidx.compose.material.icons.outlined.Home
import androidx.compose.material.icons.automirrored.outlined.PlaylistPlay
import androidx.compose.material.icons.outlined.Settings
import androidx.compose.material3.Icon
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.LaunchedEffect
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import kotlinx.coroutines.launch
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.core.content.ContextCompat
import androidx.core.view.WindowCompat
import com.omni.downloader.ui.design.LocalTabActive
import com.omni.downloader.ui.design.RetainedTabHost
import com.omni.downloader.engine.UrlSniffer
import com.omni.downloader.engine.AndroidAppUpdates
import com.omni.downloader.ui.localization.AppStrings
import com.omni.downloader.ui.localization.LocalAppStrings
import com.omni.downloader.ui.localization.resolveAppStrings
import com.omni.downloader.ui.screens.HomeScreen
import com.omni.downloader.ui.screens.SettingsScreen
import com.omni.downloader.ui.screens.TasksScreen
import com.omni.downloader.ui.theme.OmniDownloaderTheme
import com.omni.downloader.ui.viewmodel.MainViewModel

class MainActivity : ComponentActivity() {

    private val viewModel: MainViewModel by viewModels()
    private val sharedLinkGeneration = mutableStateOf(0)
    private val sharedTargetTab = mutableStateOf(0)
    private var automaticDouyin: com.omni.downloader.ui.components.AndroidDouyinPageCapture? = null
    private var splashFade: Animator? = null
    private var cancelFirstDrawWork: (() -> Unit)? = null
    private var cancelSplashStart: (() -> Unit)? = null
    private var splashFailsafe: Runnable? = null
    private var splashCommitFallback: Runnable? = null
    private var finishSplash: (() -> Unit)? = null
    private var foreground = false
    private var pendingLaunchTheme: String? = null
    private var appliedLaunchTheme: String? = null
    internal var launchExitFinished = false
        private set

    private fun clearSplashFailsafe() {
        splashFailsafe?.let { findViewById<View>(android.R.id.content)?.removeCallbacks(it) }
        splashFailsafe = null
    }

    private fun clearSplashCommitFallback() {
        splashCommitFallback?.let { findViewById<View>(android.R.id.content)?.removeCallbacks(it) }
        splashCommitFallback = null
    }

    private fun scheduleSplashFailsafe(content: View) {
        if (launchExitFinished || splashFailsafe != null) return
        val task = Runnable {
            splashFailsafe = null
            if (isFinishing || isDestroyed || launchExitFinished) return@Runnable
            clearSplashCommitFallback()
            cancelSplashStart?.invoke()
            cancelSplashStart = null
            val pendingFinish = finishSplash
            if (pendingFinish != null) {
                // Stop the animator before restoring the page. Its next tick must
                // not overwrite the final scale/alpha after the gate is released.
                splashFade?.cancel()
                pendingFinish()
            } else {
                content.alpha = 1f
                content.scaleX = 1f
                content.scaleY = 1f
                content.setLayerType(View.LAYER_TYPE_NONE, null)
                launchExitFinished = true
                Log.w("OmniStartup", "Splash exit listener not invoked; released via failsafe")
                schedulePostExitWork()
            }
        }
        splashFailsafe = task
        content.postDelayed(task, SPLASH_FAILSAFE_MS)
    }

    private fun schedulePostExitWork() {
        if (!foreground || !launchExitFinished) return
        val app = application as OmniApp
        if (app.hasStartedWarmup && pendingLaunchTheme == appliedLaunchTheme) return
        cancelFirstDrawWork?.invoke()
        cancelFirstDrawWork = afterFirstDraw(window.decorView) {
            cancelFirstDrawWork = null
            if (foreground && launchExitFinished) {
                Log.d("OmniStartup", "Post-exit frame t=${SystemClock.uptimeMillis()}")
                val prefs = getSharedPreferences("omni_downloader_prefs", MODE_PRIVATE)
                if (!prefs.getBoolean(KEY_LEGACY_SPLASH_CLEARED, false)) {
                    LaunchTheme.persistForNextLaunch(this, pendingLaunchTheme ?: "system")
                    prefs.edit().putBoolean(KEY_LEGACY_SPLASH_CLEARED, true).apply()
                }
                appliedLaunchTheme = pendingLaunchTheme
                app.warmDownloadEngine()
            }
        }
    }

    private fun attachAutomaticCapture() {
        if (automaticDouyin != null) return
        automaticDouyin = com.omni.downloader.ui.components.AndroidDouyinPageCapture(this).also {
            com.omni.downloader.engine.DouyinPageCapture.attach(it)
        }
    }

    override fun onResume() {
        super.onResume()
        foreground = true
        if (!launchExitFinished) {
            findViewById<View>(android.R.id.content)?.let { content ->
                content.alpha = 1f
                scheduleSplashFailsafe(content)
            }
        }
        attachAutomaticCapture()
        schedulePostExitWork()
    }
    override fun onPause() {
        foreground = false
        cancelFirstDrawWork?.invoke()
        cancelFirstDrawWork = null
        automaticDouyin?.let { com.omni.downloader.engine.DouyinPageCapture.detach(it); it.close() }
        automaticDouyin = null
        super.onPause()
    }

    override fun onDestroy() {
        foreground = false
        clearSplashFailsafe()
        clearSplashCommitFallback()
        cancelSplashStart?.invoke()
        cancelSplashStart = null
        cancelFirstDrawWork?.invoke()
        cancelFirstDrawWork = null
        splashFade?.cancel()
        splashFade = null
        finishSplash?.invoke()
        automaticDouyin?.let { com.omni.downloader.engine.DouyinPageCapture.detach(it); it.close() }
        automaticDouyin = null
        super.onDestroy()
    }

    override fun onStop() {
        foreground = false
        clearSplashFailsafe()
        clearSplashCommitFallback()
        cancelSplashStart?.invoke()
        cancelSplashStart = null
        cancelFirstDrawWork?.invoke()
        cancelFirstDrawWork = null
        splashFade?.end()
        splashFade = null
        finishSplash?.invoke()
        super.onStop()
    }

    private val requestPermissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) { _ -> }

    override fun onCreate(savedInstanceState: Bundle?) {
        val launchTime = SystemClock.uptimeMillis()
        val mode = LaunchTheme.readMode(this)
        setTheme(if (savedInstanceState == null) LaunchTheme.startingStyle(mode) else LaunchTheme.contentStyle(mode))
        val launchSplash = if (savedInstanceState == null) installSplashScreen() else {
            null
        }
        super.onCreate(savedInstanceState)
        // 不再将 content alpha 置为 0f：部分 Android 12+ 定制系统在二次启动时可能跳过
        // SplashScreen 退出回调，保持内容始终可见可彻底杜绝永久白屏。
        val launchContent = findViewById<View>(android.R.id.content)
        attachAutomaticCapture()
        val coldLaunch = (application as OmniApp).launchSession.claimColdLaunch(savedInstanceState != null)
        launchExitFinished = launchSplash == null
        if (launchSplash != null) scheduleSplashFailsafe(launchContent)
        val holdSplash = coldLaunch && ValueAnimator.areAnimatorsEnabled()
        launchSplash?.setKeepOnScreenCondition { holdSplash && SystemClock.uptimeMillis() - launchTime < SPLASH_HOLD_MS }
        // Own the exit on every OS, including Android 12's window-shift animation.
        launchSplash?.setOnExitAnimationListener { provider ->
            // On slow launches the framework can deliver this after the failsafe.
            // The page is already interactive, so never scale or fade it again.
            if (launchExitFinished) {
                runCatching { provider.remove() }
                return@setOnExitAnimationListener
            }
            var removed = false
            var transitionStarted = false
            // A native warm-launch splash may have no icon; page scaling still works.
            val icon = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                (provider.view as? android.window.SplashScreenView)?.iconView
            } else provider.iconView
            val contentLayer = launchContent.layerType
            val finish = {
                if (!removed) {
                    removed = true
                    clearSplashFailsafe()
                    clearSplashCommitFallback()
                    launchContent.alpha = 1f
                    launchContent.scaleX = 1f
                    launchContent.scaleY = 1f
                    icon?.scaleX = 1f
                    icon?.scaleY = 1f
                    launchContent.setLayerType(contentLayer, null)
                    runCatching { provider.remove() }
                    splashFade = null
                    finishSplash = null
                    launchExitFinished = true
                    Log.d("OmniStartup", "Fade end t=${SystemClock.uptimeMillis()}")
                    schedulePostExitWork()
                }
            }
            finishSplash = finish
            launchContent.alpha = 1f
            if (!foreground || isFinishing || isDestroyed) {
                finish()
                return@setOnExitAnimationListener
            }
            val animate = ValueAnimator.areAnimatorsEnabled()
            if (!animate) {
                finish()
                return@setOnExitAnimationListener
            }
            prepareSplashTransition(launchContent, icon)
            // Let the committed frame below populate the layer. buildLayer() would
            // synchronously wait for RenderThread on the splash exit path.
            if (launchContent.isHardwareAccelerated && launchContent.width > 0 && launchContent.height > 0) {
                launchContent.setLayerType(View.LAYER_TYPE_HARDWARE, null)
            }
            val beginTransition = {
                if (!transitionStarted && !removed) {
                    transitionStarted = true
                    clearSplashCommitFallback()
                    cancelSplashStart?.invoke()
                    cancelSplashStart = null
                    Log.d("OmniStartup", "Fade start t=${SystemClock.uptimeMillis()}")
                    splashFade = startSplashTransition(
                        content = launchContent,
                        splash = provider.view,
                        icon = icon,
                        animationsEnabled = ValueAnimator.areAnimatorsEnabled() && foreground && !isFinishing && !isDestroyed,
                        removeSplash = finish
                    )
                }
            }
            // Render the initial scale beneath the opaque overlay before starting;
            // if frame-commit callback is stalled by a ROM/GPU driver, start after 250ms.
            cancelSplashStart = afterCommittedFrame(window.decorView, beginTransition)
            val fallback = Runnable {
                splashCommitFallback = null
                beginTransition()
            }
            splashCommitFallback = fallback
            launchContent.postDelayed(fallback, SPLASH_COMMIT_FALLBACK_MS)
        }

        // 内容延伸到系统状态栏、底部导航栏与刘海/挖孔区域之下（保持系统栏可见，非全屏）
        WindowCompat.setDecorFitsSystemWindows(window, false)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            window.attributes = window.attributes.apply {
                layoutInDisplayCutoutMode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_ALWAYS
                } else {
                    WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
                }
            }
        }

        checkAndRequestPermissions()
        handleIntent(intent)

        setContent {
            val currentLanguage by viewModel.appLanguage.collectAsStateWithLifecycle()
            val themeMode by viewModel.themeMode.collectAsStateWithLifecycle()
            val accentColor by viewModel.accentColor.collectAsStateWithLifecycle()
            val amoledEnabled by viewModel.amoledEnabled.collectAsStateWithLifecycle()
            val dynamicColorEnabled by viewModel.dynamicColorEnabled.collectAsStateWithLifecycle()
            LaunchedEffect(themeMode) {
                pendingLaunchTheme = themeMode
                schedulePostExitWork()
            }
            val darkTheme = when (themeMode) {
                "light" -> false
                "dark" -> true
                else -> androidx.compose.foundation.isSystemInDarkTheme()
            }
            val appStrings = remember(currentLanguage) { resolveAppStrings(currentLanguage) }
            // ViewModel 产生的提示文案在发出时就按当前语言本地化。
            LaunchedEffect(appStrings) { viewModel.updateStrings(appStrings) }

            CompositionLocalProvider(LocalAppStrings provides appStrings) {
                OmniDownloaderTheme(
                    darkTheme = darkTheme,
                    amoled = amoledEnabled,
                    dynamicColor = dynamicColorEnabled,
                    accentColor = accentColor
                ) {
                    val snackbarHostState = remember { SnackbarHostState() }
                    val settingsRepo = remember { com.omni.downloader.data.repository.SettingsRepository.getInstance(applicationContext) }
                    val agreementDoc = remember { com.omni.downloader.data.repository.UserAgreement.current(applicationContext) }
                    val acceptedAgreementVersion by settingsRepo.acceptedUserAgreementVersion.collectAsStateWithLifecycle()
                    val acceptedAgreementHash by settingsRepo.acceptedUserAgreementHash.collectAsStateWithLifecycle()
                    val agreementStatus = com.omni.downloader.data.repository.UserAgreement.evaluateStatus(
                        acceptedAgreementVersion,
                        acceptedAgreementHash,
                        agreementDoc
                    )
                    if (agreementStatus != com.omni.downloader.data.repository.UserAgreementStatus.ACCEPTED) {
                        com.omni.downloader.ui.components.UserAgreementDialog(
                            document = agreementDoc,
                            requireConsent = true,
                            isUpdate = agreementStatus == com.omni.downloader.data.repository.UserAgreementStatus.NEEDS_UPDATE_ACCEPTANCE,
                            onAccept = { settingsRepo.acceptUserAgreement(agreementDoc.version, agreementDoc.sha256) },
                            onDeclineOrClose = { finishAffinity() }
                        )
                    } else {
                        AndroidUpdateNotice(appStrings)
                    }
                    val message by viewModel.message.collectAsStateWithLifecycle()
                    var currentTab by rememberSaveable { mutableStateOf(0) }
                    LaunchedEffect(Unit) { if (currentTab !in 0..3) currentTab = 0 }
                    val mediaNavigation by viewModel.mediaNavigation.collectAsStateWithLifecycle()
                    LaunchedEffect(sharedLinkGeneration.value) {
                        if (sharedLinkGeneration.value > 0) currentTab = sharedTargetTab.value
                    }
                    LaunchedEffect(mediaNavigation) {
                        mediaNavigation?.let { request ->
                            // An explicit visit to Tasks/Settings is not stolen by
                            // a slower parse finishing in a retained content tab.
                            if (viewModel.consumeMediaNavigation(request) && currentTab == 0) {
                                currentTab = 0
                            }
                        }
                    }
                    val reducedMotion = OmniMotion.rememberReducedMotion()
                    val tabBackDrag = remember { Animatable(0f) }
                    val tabBackScope = rememberCoroutineScope()
                    var tabBackReboundJob by remember { mutableStateOf<kotlinx.coroutines.Job?>(null) }
                    var tabBackEdgeSign by remember { mutableIntStateOf(1) }
                    PredictiveBackHandler(enabled = currentTab != 0) { events ->
                        tabBackReboundJob?.cancel()
                        try {
                            events.collect { event ->
                                tabBackEdgeSign = if (event.swipeEdge == BackEventCompat.EDGE_RIGHT) -1 else 1
                                tabBackDrag.snapTo(event.progress.coerceIn(0f, 1f))
                            }
                            currentTab = 0
                            tabBackDrag.snapTo(0f)
                        } catch (_: CancellationException) {
                            tabBackReboundJob = tabBackScope.launch {
                                tabBackDrag.animateTo(0f, OmniMotion.settledFloatSpring())
                            }
                        }
                    }
                    val protection by com.omni.downloader.engine.RequestProtectionNotices.warnings.collectAsStateWithLifecycle()
                    val noticeScope=rememberCoroutineScope()
                    protection.firstOrNull()?.let{warning->
                        com.omni.downloader.ui.components.RequestProtectionDialog(warning,
                            onAcknowledge={noticeScope.launch{com.omni.downloader.engine.RequestProtectionNotices.acknowledge(warning)}},
                            onAccount={noticeScope.launch{
                                com.omni.downloader.engine.RequestProtectionNotices.acknowledge(warning)
                                viewModel.requestedSessionPlatform.value=if(warning.platform=="pixiv")"Pixiv" else "X (Twitter)"
                                currentTab=2
                            }})
                    }

                    LaunchedEffect(message) {
                        message?.let {
                            snackbarHostState.showSnackbar(it)
                            viewModel.clearMessage()
                        }
                    }

                    val layoutDirection = LocalLayoutDirection.current
                    val safeTopAndSide = WindowInsets.safeDrawing
                        .only(WindowInsetsSides.Top + WindowInsetsSides.Horizontal)
                        .asPaddingValues()
                    Scaffold(
                        modifier = Modifier
                            .fillMaxSize()
                            .imePadding(),
                        containerColor = MaterialTheme.colorScheme.background,
                        contentWindowInsets = WindowInsets(0, 0, 0, 0),
                        snackbarHost = {
                            SnackbarHost(
                                hostState = snackbarHostState,
                                modifier = Modifier.padding(horizontal = 16.dp, vertical = 8.dp)
                            )
                        },
                        bottomBar = {
                            OmniNavigationBar(
                                currentTab = currentTab,
                                onTabSelected = { currentTab = it },
                                appStrings = appStrings
                            )
                        }
                    ) { innerPadding ->
                        val edgePadding = PaddingValues(
                            start = safeTopAndSide.calculateStartPadding(layoutDirection),
                            top = safeTopAndSide.calculateTopPadding(),
                            end = safeTopAndSide.calculateEndPadding(layoutDirection),
                            bottom = innerPadding.calculateBottomPadding()
                        )
                        MainTabContent(
                            currentTab = currentTab,
                            onSelectTab = { currentTab = it },
                            viewModel = viewModel,
                            contentPadding = edgePadding,
                            modifier = Modifier.graphicsLayer {
                                val p = tabBackDrag.value.coerceIn(0f, 1f)
                                if (p <= 0f) {
                                    scaleX = 1f
                                    scaleY = 1f
                                    translationX = 0f
                                    alpha = 1f
                                } else if (reducedMotion) {
                                    scaleX = 1f
                                    scaleY = 1f
                                    translationX = 0f
                                    alpha = 1f - 0.25f * p
                                } else {
                                    val s = 1f - 0.04f * p
                                    scaleX = s
                                    scaleY = s
                                    translationX = tabBackEdgeSign * 28.dp.toPx() * p
                                    alpha = 1f - 0.12f * p
                                }
                            }
                        )
                    }
                }
            }
        }
    }

    @Composable
    private fun AndroidUpdateNotice(strings: AppStrings) {
        val updateState by AndroidAppUpdates.state.collectAsStateWithLifecycle()
        val autoCheckEnabled by viewModel.autoCheckAppUpdate.collectAsStateWithLifecycle()
        val autoDownloadEnabled by viewModel.autoDownloadAppUpdate.collectAsStateWithLifecycle()
        var dismissedVersion by rememberSaveable { mutableStateOf<String?>(null) }
        var browserUnavailable by rememberSaveable { mutableStateOf(false) }

        LaunchedEffect(autoCheckEnabled) {
            if (!autoCheckEnabled) return@LaunchedEffect
            kotlinx.coroutines.delay(2500)
            try {
                AndroidAppUpdates.checkAndMaybeDownload(
                    context = applicationContext,
                    force = false,
                    autoDownload = autoDownloadEnabled
                )
            } catch (_: java.io.IOException) {
                // 离线启动保持安静，下次启动再检测
            } catch (_: org.json.JSONException) {
                // 无效发布响应不提示更新
            }
        }

        val readyState = updateState as? com.omni.downloader.engine.AppUpdateState.ReadyToInstall
        val availableState = updateState as? com.omni.downloader.engine.AppUpdateState.Available
        val targetUpdate = readyState?.update ?: availableState?.update ?: return
        if (dismissedVersion == targetUpdate.version) return

        val dismiss = {
            dismissedVersion = targetUpdate.version
            browserUnavailable = false
        }
        AlertDialog(
            onDismissRequest = dismiss,
            title = { Text(strings.androidUpdateTitle.format(targetUpdate.version)) },
            text = {
                Text(
                    when {
                        browserUnavailable -> strings.browserUnavailable
                        readyState != null -> strings.updateReadyBody.format(targetUpdate.version)
                        else -> strings.androidUpdateBody
                    }
                )
            },
            confirmButton = {
                TextButton(onClick = {
                    when {
                        readyState != null -> {
                            val result = viewModel.installAppUpdate(this@MainActivity, readyState.apkFile)
                            if (result == com.omni.downloader.engine.InstallLaunchResult.LAUNCHED) {
                                dismiss()
                            } else if (result == com.omni.downloader.engine.InstallLaunchResult.FAILED) {
                                try {
                                    startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(targetUpdate.releaseUrl)))
                                    dismiss()
                                } catch (_: ActivityNotFoundException) {
                                    browserUnavailable = true
                                }
                            }
                        }
                        targetUpdate.downloadUrl.isNotBlank() -> {
                            viewModel.downloadAppUpdate(targetUpdate)
                            dismiss()
                        }
                        else -> {
                            try {
                                startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(targetUpdate.releaseUrl)))
                                dismiss()
                            } catch (_: ActivityNotFoundException) {
                                browserUnavailable = true
                            }
                        }
                    }
                }) {
                    Text(
                        when {
                            readyState != null -> strings.installUpdateNow.format(targetUpdate.version)
                            targetUpdate.downloadUrl.isNotBlank() -> strings.downloadUpdateNow
                            else -> strings.androidUpdateRelease
                        }
                    )
                }
            },
            dismissButton = { TextButton(onClick = dismiss) { Text(strings.close) } },
        )
    }

    /**
     * 底栏直接使用 M3 NavigationBar / NavigationBarItem（与 Mihon 手机端一致）：
     * 指示器、涟漪和标签保留 M3 动效；图标额外使用与切页同步的填充过渡。
     */
    @Composable
    private fun OmniNavigationBar(
        currentTab: Int,
        onTabSelected: (Int) -> Unit,
        appStrings: AppStrings
    ) {
        val navItems = remember(appStrings) {
            listOf(
                NavItem(0, Icons.Outlined.Home, Icons.Filled.Home, appStrings.navHome),
                NavItem(3, Icons.AutoMirrored.Outlined.PlaylistPlay, Icons.AutoMirrored.Filled.PlaylistPlay, appStrings.navBatch),
                NavItem(1, Icons.Outlined.Download, Icons.Filled.Download, appStrings.navTasks),
                NavItem(2, Icons.Outlined.Settings, Icons.Filled.Settings, appStrings.navSettings)
            )
        }

        val surface = MaterialTheme.colorScheme.surface
        val hairline = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.45f)
        Box(
            modifier = Modifier
                .fillMaxWidth()
                .background(surface)
        ) {
            Box(
                modifier = Modifier
                    .fillMaxWidth()
                    .height(0.5.dp)
                    .background(hairline)
            )
            val view = androidx.compose.ui.platform.LocalView.current
            NavigationBar(
                containerColor = surface,
                tonalElevation = 0.dp
            ) {
            navItems.forEach { item ->
                val selected = currentTab == item.index
                NavigationBarItem(
                    modifier = Modifier.testTag("nav_tab_${item.index}"),
                    selected = selected,
                    onClick = {
                        if (currentTab != item.index) {
                            view.performLightTabHaptic()
                            onTabSelected(item.index)
                        }
                    },
                    icon = {
                        NavigationFillIcon(item.icon, item.selectedIcon, item.label, selected,
                            Modifier.testTag("nav_icon_${item.index}"))
                    },
                    label = {
                        Text(
                            text = item.label,
                            style = MaterialTheme.typography.labelMedium,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis
                        )
                    },
                    alwaysShowLabel = true
                )
            }
        }
        }
    }

    @Composable
    private fun MainTabContent(
        currentTab: Int,
        onSelectTab: (Int) -> Unit,
        viewModel: MainViewModel,
        contentPadding: PaddingValues = PaddingValues(0.dp),
        modifier: Modifier = Modifier
    ) {
        val onNavTasks = remember(onSelectTab) { { onSelectTab(1) } }
        val onNavSettings = remember(onSelectTab) { { onSelectTab(2) } }
        RetainedTabHost(
            selectedTab = if (currentTab in 0..3) currentTab else 0,
            tabCount = 4,
            modifier = modifier.fillMaxSize(),
            orderOf = { tab -> when (tab) { 0 -> 0; 3 -> 1; 1 -> 2; 2 -> 3; else -> tab } }
        ) { tab ->
            when (tab) {
                0 -> HomeScreen(viewModel, onNavTasks, onNavSettings, isActive = LocalTabActive.current, contentPadding = contentPadding)
                1 -> TasksScreen(viewModel, contentPadding = contentPadding)
                2 -> SettingsScreen(viewModel, contentPadding = contentPadding)
                3 -> com.omni.downloader.ui.screens.BatchDownloadScreen(viewModel, onNavTasks, onSingle = { onSelectTab(0) }, contentPadding = contentPadding)
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        handleIntent(intent)
    }

    private fun handleIntent(intent: Intent?) {
        if (intent?.action == Intent.ACTION_SEND && intent.type == "text/plain") {
            val sharedText = intent.getStringExtra(Intent.EXTRA_TEXT) ?: ""
            val sharedLinks = runCatching { com.omni.downloader.engine.BatchInput.links(sharedText) }.getOrDefault(emptyList())
            if (intent.getStringExtra("com.omni.downloader.TARGET") != "images" && sharedLinks.size > 1) {
                viewModel.inputDrafts.update { it.copy(batchText = sharedText.take(100_000), batchManual = false) }
                sharedTargetTab.value = 3; sharedLinkGeneration.value += 1
                return
            }
            val url = UrlSniffer.extractUrl(sharedText) ?: sharedText
            if (url.isNotBlank()) {
                // Explicit share integrations may choose the photo-post workflow without typing
                // the URL through an IME; ordinary shared links retain the video workflow.
                if (intent.getStringExtra("com.omni.downloader.TARGET") == "images") {
                    sharedTargetTab.value = 0
                    viewModel.updateImageInput(url)
                    viewModel.analyzeImages()
                    sharedLinkGeneration.value += 1
                    return
                }
                sharedTargetTab.value = 0
                viewModel.updateInputUrl(url)
                sharedLinkGeneration.value += 1
                viewModel.startAnalyze(url)
            }
        }
    }

    private fun checkAndRequestPermissions() {
        val permissions = mutableListOf<String>()
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            if (ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
                permissions.add(Manifest.permission.POST_NOTIFICATIONS)
            }
        }
        if (Build.VERSION.SDK_INT <= Build.VERSION_CODES.P) {
            if (ContextCompat.checkSelfPermission(this, Manifest.permission.WRITE_EXTERNAL_STORAGE) != PackageManager.PERMISSION_GRANTED) {
                permissions.add(Manifest.permission.WRITE_EXTERNAL_STORAGE)
            }
        }
        if (permissions.isNotEmpty()) {
            requestPermissionLauncher.launch(permissions.toTypedArray())
        }
    }

    private data class NavItem(
        val index: Int,
        val icon: ImageVector,
        val selectedIcon: ImageVector,
        val label: String
    )

    companion object {
        private const val SPLASH_COMMIT_FALLBACK_MS = 250L
        private const val SPLASH_FAILSAFE_MS = 1200L
        private const val KEY_LEGACY_SPLASH_CLEARED = "key_legacy_splash_theme_cleared_v1"
    }
}
