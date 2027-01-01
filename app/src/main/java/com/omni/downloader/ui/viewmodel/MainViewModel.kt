package com.omni.downloader.ui.viewmodel

import android.app.Application
import android.content.ClipboardManager
import android.content.Context
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.omni.downloader.data.model.AudioFormat
import com.omni.downloader.data.model.DownloadTask
import com.omni.downloader.data.model.DownloadType
import com.omni.downloader.data.model.FormatOption
import com.omni.downloader.data.model.QualityMode
import com.omni.downloader.data.model.QualitySelection
import com.omni.downloader.data.model.RelaySite
import com.omni.downloader.data.model.TaskStatus
import com.omni.downloader.data.model.VideoMetadata
import com.omni.downloader.data.repository.DownloadRulesRepository
import com.omni.downloader.data.repository.NamingRulesRepository
import com.omni.downloader.data.repository.SessionPlatforms
import com.omni.downloader.data.repository.SessionRepository
import com.omni.downloader.data.repository.SettingsRepository
import com.omni.downloader.data.repository.TaskRepository
import com.omni.downloader.engine.DownloadEngine
import com.omni.downloader.engine.DownloadRuleEngine
import com.omni.downloader.engine.RuleMatchContext
import com.omni.downloader.engine.MediaErrorCode
import com.omni.downloader.engine.MediaAnalysisRouter
import com.omni.downloader.engine.MediaNavigationRequest
import com.omni.downloader.engine.MediaPage
import com.omni.downloader.engine.ParsedContent
import com.omni.downloader.engine.DomesticMediaSource
import com.omni.downloader.data.repository.InputDraft
import com.omni.downloader.engine.LinkNormalizer
import com.omni.downloader.engine.BatchInput
import com.omni.downloader.engine.ParsedResultRetention
import kotlinx.coroutines.CoroutineScope
import com.omni.downloader.engine.UrlSniffer
import com.omni.downloader.service.DownloadService
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.flowOn
import com.omni.downloader.ui.model.TaskListState
import com.omni.downloader.ui.model.buildTaskListState
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import com.omni.downloader.ui.model.hasSourceQualityChoices
import java.io.File
import java.util.UUID

class MainViewModel(application: Application) : AndroidViewModel(application) {
    /** 界面语言由 MainActivity 注入；提示文案在产生时就按当前语言本地化。 */
    @Volatile
    private var strings: com.omni.downloader.ui.localization.AppStrings =
        com.omni.downloader.ui.localization.ZhHansStrings

    fun updateStrings(value: com.omni.downloader.ui.localization.AppStrings) { strings = value }

    private val _analysisStage = MutableStateFlow("")
    val analysisStage: StateFlow<String> = _analysisStage.asStateFlow()

    private val repository = TaskRepository.getInstance(application)
    private val settingsRepository = SettingsRepository.getInstance(application)
    private val rulesRepository = DownloadRulesRepository.getInstance(application)
    private val namingRepository = NamingRulesRepository.getInstance(application)
    private val _matchedRuleSaveCover = MutableStateFlow(false)
    val matchedRuleSaveCover: StateFlow<Boolean> = _matchedRuleSaveCover.asStateFlow()
    private var matchedRuleDuplicatePolicy = ""
    val inputDrafts = com.omni.downloader.data.repository.InputDraftRepository.getInstance(application)

    init {
        // 启动即按已保存的语言初始化，避免首个提示文案回落为中文。
        strings = com.omni.downloader.ui.localization.resolveAppStrings(settingsRepository.appLanguage.value)
    }

    val tasks: StateFlow<List<DownloadTask>> = repository.tasks
    val taskStructure: StateFlow<List<DownloadTask>> = repository.taskStructure
    internal val taskListState = repository.taskStructure
        .map(::buildTaskListState)
        .flowOn(Dispatchers.Default)
        .stateIn(viewModelScope, SharingStarted.Eagerly, TaskListState())
    fun getTaskProgress(taskId: String) = repository.getTaskProgressFlow(taskId)

    val activeTasks: StateFlow<List<DownloadTask>> = repository.taskStructure
        .map { list ->
            list.filter {
                it.status == TaskStatus.DOWNLOADING || it.status == TaskStatus.PROCESSING || it.status == TaskStatus.PENDING
            }
        }
        .flowOn(Dispatchers.Default)
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5000), emptyList())

    val proxyUrl: StateFlow<String> = settingsRepository.proxyUrl
    val requestedSessionPlatform = MutableStateFlow<String?>(null)
    val imageInput = MutableStateFlow("")
    val imagePost = MutableStateFlow<com.omni.downloader.data.model.ImagePost?>(null)
    val imageBusy = MutableStateFlow(false)
    private val imageSavePreparing=MutableStateFlow(false)
    private fun savingImages(task: DownloadTask): Boolean {
        return when (task.status) {
            TaskStatus.PENDING, TaskStatus.DOWNLOADING, TaskStatus.PROCESSING ->
                task.downloadType == DownloadType.IMAGE || task.downloadType == DownloadType.IMAGE_ZIP ||
                    task.selectedVideoFormatId.startsWith("ugoira_")
            else -> false
        }
    }

    val imageSaving: StateFlow<Boolean> = combine(imageSavePreparing, repository.taskStructure) { preparing, list ->
        preparing || list.any(::savingImages)
    }.flowOn(Dispatchers.Default).stateIn(viewModelScope, SharingStarted.Eagerly, false)
    val artistAnimationFormat = MutableStateFlow("ugoira_gif")
    val imageError = MutableStateFlow("")
    val imageBrowserUrl = MutableStateFlow("")
    private var analysisJob: Job? = null
    private var analysisGeneration = 0L
    private var analysisProcessId: String? = null
    private var activeAnalysisInput = ""
    private var activeAnalysisOrigin = MediaPage.VIDEO
    private var profileScope = ""
    private var retainedVideo: ParsedResultRetention.Entry<VideoMetadata>? = null
    private var retainedImages: ParsedResultRetention.Entry<com.omni.downloader.data.model.ImagePost>? = null
    private val _mediaNavigation = MutableStateFlow<MediaNavigationRequest?>(null)
    val mediaNavigation = _mediaNavigation.asStateFlow()

    private suspend fun resultScope(url: String, proxy: String): String = withContext(Dispatchers.IO) {
        val site = UrlSniffer.identifySite(url)
        val sessionGen = SessionRepository.getInstance(getApplication()).requestGeneration(site)
        "$proxy|$site|$sessionGen"
    }

    private suspend fun douyinSession(proxy: String) = withContext(Dispatchers.IO) {
        com.omni.downloader.engine.DouyinAutoResolver.scope(getApplication(), proxy)
    }

    /** 定期清理已过期的保留解析结果，避免长期停留后仍复用失效直链。 */
    private fun pruneExpiredResults(nowMs: Long = System.currentTimeMillis()) {
        retainedVideo?.let { entry ->
            if (nowMs >= entry.expiresAtMs) {
                retainedVideo = null
                if (_metadata.value === entry.value) {
                    _metadata.value = null
                    _showFormatSheet.value = false
                }
            }
        }
        retainedImages?.let { entry ->
            if (nowMs >= entry.expiresAtMs) {
                retainedImages = null
                if (imagePost.value === entry.value) {
                    imagePost.value = null
                }
            }
        }
    }

    private fun clearRetainedResults() {
        retainedVideo = null
        retainedImages = null
        _metadata.value = null
        _showFormatSheet.value = false
        _errorDialogDetail.value = null
        _matchedRuleSaveCover.value = false
        matchedRuleDuplicatePolicy = ""
        imagePost.value = null
        imageError.value = ""
        imageBrowserUrl.value = ""
    }

    fun consumeMediaNavigation(request: MediaNavigationRequest): Boolean {
        if (_mediaNavigation.value != request || request.generation != analysisGeneration) return false
        _mediaNavigation.value = null
        return true
    }

    internal data class SharedInput(
        val id: Long, val text: String, val batch: Boolean, val images: Boolean,
        private val initial: InputDraft
    ) {
        fun stillCurrent(draft: InputDraft) = initial.batchText == draft.batchText &&
            initial.batchEntry == draft.batchEntry && initial.batchManual == draft.batchManual
    }

    private companion object {
        // 不同分享可能各自打开一个 Activity，但两者写入同一份草稿。仅主线程更新序号。
        var latestShareId = 0L
    }

    private var shareJob: Job? = null
    private var clipboardJob: Job? = null
    private val _pendingShare = MutableStateFlow<SharedInput?>(null)
    internal val pendingShare = _pendingShare.asStateFlow()

    internal fun receiveShare(text: String, images: Boolean) {
        clipboardJob?.cancel()
        val id = ++latestShareId
        shareJob?.cancel()
        _pendingShare.value = null
        if (text.length > 100_000) {
            _message.value = strings.batchTextTooLong
            return
        }
        shareJob = viewModelScope.launch {
            inputDrafts.awaitLoaded()
            val before = inputDrafts.draft.value
            val result = withContext(Dispatchers.Default) {
                val batch = !images && BatchInput.isBatchShare(text)
                val input = if (batch) text else UrlSniffer.extractUrl(text) ?: text
                if (input.isBlank()) null else SharedInput(id, input, batch, images, before)
            } ?: return@launch
            if (id != latestShareId || !result.stillCurrent(inputDrafts.draft.value)) return@launch
            _pendingShare.value = result
        }
    }

    internal fun consumeShare(request: SharedInput): Boolean {
        if (!_pendingShare.compareAndSet(request, null) || request.id != latestShareId) return false
        if (request.batch) {
            // 分享可能在界面暂停时解析完成，恢复后不得覆盖等待期间的新输入。
            var applied = false
            inputDrafts.update {
                if (request.stillCurrent(it)) {
                    applied = true
                    it.copy(batchText = request.text, batchManual = false)
                } else it
            }
            return applied
        } else {
            updateInputUrl(request.text)
            if (request.images) analyzeImages() else startAnalyze(request.text)
        }
        return true
    }

    fun updateImageInput(value: String) = updateInputUrl(value)

    fun pasteImageLink(context: Context) {
        checkClipboardAndPaste(context)
    }

    fun analyzeImages() = startRoutedAnalysis(imageInput.value, MediaPage.IMAGES)

    private fun cancelMediaAnalysis() {
        val oldJob=analysisJob;val oldProcess=analysisProcessId
        analysisGeneration++
        _analysisStage.value = ""
        analysisJob = null
        activeAnalysisInput = ""
        analysisProcessId = null
        _isAnalyzing.value = false
        imageBusy.value = false
        _mediaNavigation.value = null
        oldJob?.cancel()
        oldProcess?.let(DownloadEngine::cancelMetadata)
    }

    private fun startRoutedAnalysis(input: String, origin: MediaPage, autoDownload: Boolean = false, context: Context? = null) {
        if (analysisJob?.isActive == true && activeAnalysisInput == input && activeAnalysisOrigin == origin) return
        pruneExpiredResults()
        cancelMediaAnalysis()
        val generation = analysisGeneration
        var previewShown = false
        val processId = "metadata-${UUID.randomUUID()}"
        activeAnalysisInput = input
        activeAnalysisOrigin = origin
        var destination = origin
        var resolvedUrl = input
        fun showDestination(page: MediaPage) {
            if (generation != analysisGeneration) return
            _isAnalyzing.value = page == MediaPage.VIDEO
            imageBusy.value = page == MediaPage.IMAGES
            setHomeInput(resolvedUrl)
            if (page != destination) _mediaNavigation.value = MediaNavigationRequest(generation, page)
            destination = page
        }
        _isAnalyzing.value = origin == MediaPage.VIDEO
        imageBusy.value = origin == MediaPage.IMAGES
        analysisJob = viewModelScope.launch(Dispatchers.Main) launch@{
            var loginRevision: Long? = null
            try {
                val (target, relayAddress) = withContext(Dispatchers.Default) {
                    val url = ParsedResultRetention.keyOf(input)
                    url to (origin == MediaPage.VIDEO && isRelayAddress(url))
                }
                if (target.isEmpty()) {
                    _message.value = if (origin == MediaPage.VIDEO) strings.vmEnterVideoUrl else strings.vmEnterLink
                    return@launch
                }
                if (relayAddress) {
                    _message.value = strings.vmRelayAddressHint
                    _errorDialogDetail.value = strings.vmRelayAddressDetail.format(target)
                    return@launch
                }
                resolvedUrl = target
                activeAnalysisInput = target
                if (!autoDownload && restoreResult(target, origin)) return@launch
                val douyinBudget = if (LinkNormalizer.platformOf(target) == LinkNormalizer.PLATFORM_DOUYIN)
                    com.omni.downloader.engine.DouyinResolutionBudget() else null
                analysisProcessId = processId
                holdAnalysisLease()
                val profileHandle = com.omni.downloader.engine.XProfileInput.handle(target)
                val artistId = com.omni.downloader.engine.PixivArtistInput.userId(target)
                val bilibiliUid = com.omni.downloader.engine.BilibiliProfileInput.userId(target)
                val currentProfileScope = if (artistId == null && bilibiliUid == null && profileHandle == null) {
                    ""
                } else withContext(Dispatchers.IO) {
                    when {
                        artistId != null -> com.omni.downloader.engine.PixivArtistExtractor.scope(getApplication(), proxyUrl.value)
                        bilibiliUid != null -> com.omni.downloader.engine.BilibiliProfileExtractor.scope(getApplication(), proxyUrl.value)
                        else -> com.omni.downloader.engine.XProfileImages.scope(getApplication(), proxyUrl.value)
                    }
                }
                val previousProfile = imagePost.value?.takeIf { currentProfileScope.isNotEmpty() && profileScope == currentProfileScope && when(it.route) {
                    "x_profile" -> !it.profileComplete && com.omni.downloader.engine.XProfileInput.handle(it.url)?.lowercase() == profileHandle?.lowercase()
                    "pixiv_artist" -> !it.artistComplete && it.artistUserId==artistId
                    "bilibili_profile" -> !it.profileComplete && it.profileUserId == bilibiliUid
                    else -> false
                } }
                retainedVideo = null
                retainedImages = null
                _metadata.value = null; imagePost.value = previousProfile
                profileScope = currentProfileScope
                _showFormatSheet.value = false; _errorDialogDetail.value = null
                imageError.value = ""; imageBrowserUrl.value = ""
                showDestination(origin)
                resolvedUrl = UrlSniffer.sanitizeAndResolveUrl(target)
                currentCoroutineContext().ensureActive()
                // Browser assistance must receive the resolved target even when
                // metadata parsing fails (short shares do not contain an ID).
                showDestination(destination)
                val site = com.omni.downloader.engine.LinkNormalizer.platformOf(resolvedUrl)
                if (site in SessionPlatforms.all) {
                    loginRevision = withContext(Dispatchers.IO) {
                        SessionRepository.getInstance(getApplication()).activeRevision(site)
                    }
                }
                val proxy = proxyUrl.value
                val douyinScope = if (site == com.omni.downloader.engine.LinkNormalizer.PLATFORM_DOUYIN)
                    douyinSession(proxy) else null
                if (site == com.omni.downloader.engine.LinkNormalizer.PLATFORM_DOUYIN) imageBrowserUrl.value = resolvedUrl
                // 结果只复用于请求开始时的账号和代理。
                val requestScope = resultScope(resolvedUrl, proxy)
                val router = MediaAnalysisRouter(
                    video = { url: String -> DownloadEngine.fetchVideoMetadata(getApplication(), url, proxy, processId,
                        onPhase = { if (generation == analysisGeneration) _analysisStage.value = it },
                        resolutionDeadlineNanos = douyinBudget?.deadlineNanos,
                        onPreview = { candidate ->
                            // Auto-download and rules must evaluate the final list of formats exactly once.
                            if (!autoDownload && rulesRepository.rules.value.none { it.enabled } && douyinScope != null) {
                                withContext(Dispatchers.Main.immediate) {
                                    if (generation == analysisGeneration &&
                                        douyinScope == douyinSession(proxy)) {
                                        if (!previewShown) {
                                            showDestination(MediaPage.VIDEO)
                                            applyVideoMetadata(candidate, target, false, null)
                                            previewShown = true
                                        } else updateProgressiveMetadata(candidate)
                                    }
                                }
                            }
                        }).getOrThrow() },
                    images = images@{ url: String ->
                        val imageUrl = MediaAnalysisRouter.imageInput(target, url)
                        val resolvedBiliUid = com.omni.downloader.engine.BilibiliProfileInput.userId(url)
                            ?: com.omni.downloader.engine.BilibiliProfileInput.userId(imageUrl)
                        val json = if (com.omni.downloader.engine.PixivArtistInput.userId(imageUrl)!=null) {
                            val collection=com.omni.downloader.engine.PixivArtistExtractor.fetch(getApplication(),imageUrl,proxy,previousProfile) { page ->
                                withContext(Dispatchers.Main.immediate) { if(generation==analysisGeneration) {
                                    imagePost.value=page
                                    _analysisStage.value = strings.vmArtistProgress.format(page.artistOffset, page.artistArtworkIds.size)
                                } }
                            }
                            com.omni.downloader.engine.XProfileImages.manifest(collection)
                        } else if (resolvedBiliUid != null) {
                            val biliUrl = com.omni.downloader.engine.BilibiliProfileInput.canonicalUrl(resolvedBiliUid)
                            val biliScope = withContext(Dispatchers.IO) {
                                com.omni.downloader.engine.BilibiliProfileExtractor.scope(getApplication(), proxy)
                            }
                            val resumeBili = previousProfile?.takeIf {
                                profileScope == biliScope && it.route == "bilibili_profile" && !it.profileComplete && it.profileUserId == resolvedBiliUid
                            }
                            profileScope = biliScope
                            return@images com.omni.downloader.engine.BilibiliProfileExtractor.fetch(getApplication(), biliUrl, proxy, resumeBili) { page ->
                                withContext(Dispatchers.Main.immediate) {
                                    if (generation == analysisGeneration) {
                                        imagePost.value = page
                                        _analysisStage.value = strings.vmImagesFound.format(page.resources.size)
                                    }
                                }
                            }
                        } else if (com.omni.downloader.engine.XProfileInput.handle(imageUrl) != null) {
                            val collection = com.omni.downloader.engine.XProfileImages.fetch(getApplication(), imageUrl, proxy, processId, previousProfile) { page ->
                                withContext(Dispatchers.Main.immediate) {
                                    if (generation == analysisGeneration) {
                                        imagePost.value = page
                                        _analysisStage.value = strings.vmImagesFound.format(page.resources.size)
                                    }
                                }
                            }
                            com.omni.downloader.engine.XProfileImages.manifest(collection)
                        } else {
                            val cancelTok = com.omni.downloader.core.network.PluginCancelToken()
                            val jobHandle = currentCoroutineContext()[kotlinx.coroutines.Job]?.invokeOnCompletion {
                                cancelTok.cancel("图文解析已取消")
                            }
                            val pluginPost = try {
                                com.omni.downloader.core.OmniCoreService.getInstance(getApplication())
                                    .tryPluginImages(getApplication(), imageUrl, site, proxy, cancelToken = cancelTok)
                            } catch (ce: CancellationException) {
                                throw ce
                            } catch (pce: com.omni.downloader.core.network.PluginCancelledException) {
                                throw CancellationException(pce.message)
                            } catch (_: Exception) {
                                null
                            } finally {
                                jobHandle?.dispose()
                            }
                            if (pluginPost != null) {
                                currentCoroutineContext().ensureActive()
                                com.omni.downloader.engine.ImagePostSnapshots.put(
                                    getApplication(),
                                    com.omni.downloader.engine.XProfileImages.manifest(pluginPost),
                                )
                                return@images pluginPost
                            }
                            com.omni.downloader.engine.SharedPython.run(getApplication(), "images", imageUrl, site, proxy, taskId = processId)
                        }
                        val post = kotlinx.serialization.json.Json { ignoreUnknownKeys = true }
                            .decodeFromString<com.omni.downloader.data.model.ImagePost>(json.toString())
                        check(post.route in setOf("x_profile","pixiv_artist","bilibili_profile") || post.resources.isNotEmpty()) { "[NO_MEDIA] ${strings.vmNoMediaResources}" }
                        currentCoroutineContext().ensureActive()
                        if (post.route !in setOf("x_profile","pixiv_artist","bilibili_profile")) com.omni.downloader.engine.ImagePostSnapshots.put(getApplication(), json)
                        post
                    },
                    supportsCustomImages = { link ->
                        runCatching {
                            val linkSite = UrlSniffer.identifySite(link)
                            com.omni.downloader.core.OmniCoreService.getInstance(getApplication())
                                .hasMatchingPlugin(link, linkSite, "extractImages")
                        }.getOrDefault(false)
                    },
                )
                val content = router.analyze(resolvedUrl, origin, ::showDestination)
                currentCoroutineContext().ensureActive()
                if (douyinScope != null && douyinScope != douyinSession(proxy))
                    throw CancellationException(strings.vmAnalysisCancelled)
                if (generation != analysisGeneration) return@launch
                when (content) {
                    is ParsedContent.Video -> {
                        showDestination(MediaPage.VIDEO)
                        if (previewShown) updateProgressiveMetadata(content.metadata)
                        else applyVideoMetadata(content.metadata, target, autoDownload && origin == MediaPage.VIDEO, context)
                        val settled = _metadata.value ?: content.metadata
                        retainedVideo = ParsedResultRetention.prepare(
                            _inputUrl.value, requestScope, settled, ParsedResultRetention::videoExpiresAt
                        )
                    }
                    is ParsedContent.Images -> {
                        showDestination(MediaPage.IMAGES)
                        imagePost.value = content.post
                        retainedImages = ParsedResultRetention.prepare(
                            _inputUrl.value, requestScope, content.post, ParsedResultRetention::imageExpiresAt
                        )
                        val isDirectPost = content.post.route !in setOf("x_profile", "pixiv_artist", "bilibili_profile")
                        if (autoDownload && isDirectPost && content.post.resources.isNotEmpty()) {
                            val policy = settingsRepository.quickDownloadMultiPolicy.value
                            if (content.post.resources.size <= 1) {
                                downloadImages(setOf(content.post.resources.first().id), archive = false)
                            } else when (policy) {
                                SettingsRepository.QUICK_MULTI_SINGLE -> downloadImages(setOf(content.post.resources.first().id), archive = false)
                                SettingsRepository.QUICK_MULTI_ALL -> downloadImages(content.post.resources.map { it.id }.toSet(), archive = false)
                                else -> Unit // 每次询问：保留解析结果页由用户勾选
                            }
                        }
                    }
                }
            } catch (cancelled: CancellationException) {
                if (generation == analysisGeneration && previewShown) {
                    _showFormatSheet.value = false
                    _metadata.value = null
                }
                throw cancelled
            }
            catch (error: Exception) {
                if (generation != analysisGeneration) return@launch
                val detail = com.omni.downloader.engine.LogSanitizer.sanitize(error.message.orEmpty())
                if (destination == MediaPage.IMAGES) imageError.value = detail
                else { _errorDialogDetail.value = detail; _message.value = strings.vmAnalysisFailedDetail }
                if (com.omni.downloader.engine.MediaErrors.codeOf(error) in setOf(MediaErrorCode.AUTH_REQUIRED, MediaErrorCode.CHALLENGE_REQUIRED)) {
                    // 本地保护守卫尚未确认旧警告而拦截的请求并未发往远端，不应把刚保存的新会话误标为“需重新验证”
                    val isLocalGuardBlock = detail.contains("请查看应用内警告") || detail.contains("平台要求等待")
                    if (!isLocalGuardBlock) {
                        val platform = UrlSniffer.identifySite(resolvedUrl)
                        loginRevision?.let { revision ->
                            withContext(Dispatchers.IO) {
                                SessionRepository.getInstance(getApplication()).markNeedsAuthIfCurrent(platform, revision)
                            }
                        }
                    }
                }
            } finally {
                if (generation == analysisGeneration) {
                    activeAnalysisInput = ""
                    _isAnalyzing.value = false
                    imageBusy.value = false
                    analysisProcessId = null
                    _analysisStage.value = ""
                }
            }
        }
    }

    private suspend fun restoreResult(requestKey: String, origin: MediaPage): Boolean {
        if (retainedVideo?.key != requestKey && retainedImages?.key != requestKey) return false
        val proxy = proxyUrl.value
        val requestScope = resultScope(requestKey, proxy)
        if (proxy != proxyUrl.value) return false
        val nowMs = System.currentTimeMillis()
        retainedVideo?.takeIf { it.isValid(requestKey, requestScope, nowMs) }?.let { cached ->
            _metadata.value = cached.value
            _showFormatSheet.value = true
            _errorDialogDetail.value = null
            if (origin != MediaPage.VIDEO) _mediaNavigation.value = MediaNavigationRequest(analysisGeneration, MediaPage.VIDEO)
            return true
        }
        retainedImages?.takeIf { it.isValid(requestKey, requestScope, nowMs) }?.let { cached ->
            imagePost.value = cached.value
            imageError.value = ""
            if (origin != MediaPage.IMAGES) _mediaNavigation.value = MediaNavigationRequest(analysisGeneration, MediaPage.IMAGES)
            return true
        }
        return false
    }

    private fun CoroutineScope.holdAnalysisLease() {
        val token = UUID.randomUUID().toString()
        val context = getApplication<Application>()
        val job = checkNotNull(coroutineContext[Job])
        if (runCatching { DownloadService.analysisLease(context, token, true) }.isSuccess) {
            job.invokeOnCompletion { runCatching { DownloadService.analysisLease(context, token, false) } }
        }
    }

    private val batchOwner = lazy { com.omni.downloader.engine.BatchDownloads(getApplication(), viewModelScope, inputDrafts) }
    val batchDownloads get() = batchOwner.value

    override fun onCleared() { if (batchOwner.isInitialized()) batchOwner.value.close(); cancelMediaAnalysis(); super.onCleared() }
    fun acceptBrowserVideo(item: String, url: String) {
        com.omni.downloader.engine.DouyinAutoResolver.invalidate(url)
        cancelMediaAnalysis()
        val generation = analysisGeneration
        setHomeInput(url)
        _metadata.value = null; _showFormatSheet.value = false; _errorDialogDetail.value = null
        _isAnalyzing.value = true
        analysisJob = viewModelScope.launch launch@{
            holdAnalysisLease()
            try {
                val parsed = withContext(Dispatchers.Default) {
                    com.omni.downloader.engine.DouyinVideoParser.parseItem(item, url)
                }
                val metadata = withContext(Dispatchers.IO) {
                    com.omni.downloader.engine.DomesticDirectExtractor.confirmDouyinMetadata(parsed, verifyHighest = true, budgetMillis = 12_000)
                }
                currentCoroutineContext().ensureActive()
                if (generation == analysisGeneration) applyVideoMetadata(metadata, url, false, null)
            } catch (cancelled: CancellationException) { throw cancelled }
            catch (error: Exception) {
                if (generation == analysisGeneration) _errorDialogDetail.value = com.omni.downloader.engine.LogSanitizer.sanitize(error.message.orEmpty())
            } finally { if (generation == analysisGeneration) _isAnalyzing.value = false }
        }
    }

    fun acceptBrowserImages(item: String, url: String) {
        if (imageBusy.value) return
        cancelMediaAnalysis()
        val generation = analysisGeneration
        val processId = "metadata-${UUID.randomUUID()}"
        analysisProcessId = processId
        imageBusy.value = true
        analysisJob = viewModelScope.launch launch@{
            holdAnalysisLease()
            var file: File? = null
            try {
                file = com.omni.downloader.engine.SafeFiles.createTempFile(
                    com.omni.downloader.engine.SafeFiles.ensureCacheDir(getApplication()),
                    "browser-image-item-",
                    ".json"
                )
                file.writeText(item)
                val json = com.omni.downloader.engine.SharedPython.run(getApplication(), "images-state", url, "抖音", proxyUrl.value,
                    taskId = processId, extra = listOf("--state-file", file.path))
                currentCoroutineContext().ensureActive()
                if (generation != analysisGeneration) return@launch
                com.omni.downloader.engine.ImagePostSnapshots.put(getApplication(), json)
                imagePost.value = kotlinx.serialization.json.Json { ignoreUnknownKeys = true }.decodeFromString<com.omni.downloader.data.model.ImagePost>(json.toString())
                imageError.value = ""
            } catch (cancelled: CancellationException) { throw cancelled }
            catch (e: Exception) { if (generation == analysisGeneration) imageError.value = com.omni.downloader.engine.LogSanitizer.sanitize(e.message.orEmpty()) }
            finally {
                file?.delete()
                if (generation == analysisGeneration) { imageBusy.value = false; analysisProcessId = null }
            }
        }
    }
    fun downloadImages(ids: Set<String>, archive: Boolean) {
        val post = imagePost.value ?: return
        if(ids.isEmpty())return
        if(repository.taskStructure.value.any(::savingImages) || !imageSavePreparing.compareAndSet(false,true)){
            _message.value=strings.vmSaveInProgress;return
        }
        val selectedIds=ids.toSet();val animationFormat=artistAnimationFormat.value
        viewModelScope.launch {
          try{withContext(Dispatchers.IO){enqueueImages(post,selectedIds,archive,animationFormat)}}
          catch(cancelled:CancellationException){throw cancelled}
          catch(error:Exception){_message.value=com.omni.downloader.engine.LogSanitizer.sanitize(error.message.orEmpty())}
          finally{imageSavePreparing.value=false}
        }
    }
    private fun enqueueImages(post:com.omni.downloader.data.model.ImagePost,ids:Set<String>,archive:Boolean,animationFormat:String) {
        if(post.route=="pixiv_artist") {
            val jobs=com.omni.downloader.engine.PixivArtistInput.tasks(post,ids,archive,animationFormat)
            com.omni.downloader.engine.PixivArtistInput.posts(post,ids).forEach { source ->
                com.omni.downloader.engine.ImagePostSnapshots.put(getApplication(),com.omni.downloader.engine.XProfileImages.manifest(source))
            }
            repository.addTasks(jobs);startImageTasks(jobs)
            return
        }
        val selected = post.resources.filter { it.id in ids }
        if (selected.isEmpty()) return
        val group = UUID.randomUUID().toString()
        val posts = when (post.route) {
            "x_profile" -> com.omni.downloader.engine.XProfileInput.posts(post.copy(resources = selected))
            "bilibili_profile" -> com.omni.downloader.engine.BilibiliProfileInput.posts(post.copy(resources = selected))
            else -> listOf(post.copy(resources = selected))
        }
        val plans = posts.flatMap { source ->
            val batches = if (archive) listOf(source.resources.map { it.id }) else source.resources.map { listOf(it.id) }
            batches.map { source to it }
        }
        if (plans.size > 500) { _message.value = strings.vmImageTaskLimit; return }
        if (post.route in setOf("x_profile", "bilibili_profile")) posts.forEach { source ->
            com.omni.downloader.engine.ImagePostSnapshots.put(getApplication(), com.omni.downloader.engine.XProfileImages.manifest(source))
        }
        val jobs = plans.mapIndexed { index, (source, batch) -> namingRepository.applyToTask(
            DownloadTask(
                id = UUID.randomUUID().toString(), url = source.url, title = "${source.title.take(70)} (${if (archive) strings.vmImageArchiveTitle else "${index + 1}/${selected.size}"})",
                author = source.author, thumbnailUrl = source.resources.firstOrNull { it.id == batch.first() }?.url.orEmpty(),
                downloadType = if (archive) DownloadType.IMAGE_ZIP else DownloadType.IMAGE,
                imagePlatform = source.platform, selectedImageIds = batch, mediaId = source.contentId, schemaVersion = 4,
                collectionId = if (plans.size > 1) group else null, collectionTitle = post.title,
                episodeIndex = index + 1, episodeTotal = plans.size
            ),
            platform = source.platform
        ) }
        repository.addTasks(jobs)
        startImageTasks(jobs)
    }
    private fun startImageTasks(jobs:List<DownloadTask>) {
        jobs.forEachIndexed{index,task->
            try{DownloadService.startDownload(getApplication(),task.id)}
            catch(error:Exception){jobs.drop(index).forEach{repository.markFailed(it.id,strings.vmImageSaveStartFailed)};throw error}
        }
    }

    fun stopAnalysis() {
        if (!_isAnalyzing.value && !imageBusy.value) return
        val partialProfile = imageBusy.value && when (imagePost.value?.route) {
            "x_profile", "pixiv_artist", "bilibili_profile" -> true
            else -> false
        }
        cancelMediaAnalysis()
        imageBrowserUrl.value = ""
        if (partialProfile) imageError.value = strings.vmAnalysisStopped
    }

    val downloadPath: StateFlow<String> = settingsRepository.downloadPath
    val followDefaultDownloadDir: StateFlow<Boolean> = settingsRepository.followDefaultDownloadDir
    val videoDownloadPath: StateFlow<String> = settingsRepository.videoDownloadPath
    val imageDownloadPath: StateFlow<String> = settingsRepository.imageDownloadPath
    val audioDownloadPath: StateFlow<String> = settingsRepository.audioDownloadPath
    val defaultVideoContainer: StateFlow<String> = settingsRepository.defaultVideoContainer
    val duplicatePolicy: StateFlow<String> = settingsRepository.duplicatePolicy
    val autoCheckAppUpdate: StateFlow<Boolean> = settingsRepository.autoCheckAppUpdate
    val autoDownloadAppUpdate: StateFlow<Boolean> = settingsRepository.autoDownloadAppUpdate
    val autoUpdateEngine: StateFlow<Boolean> = settingsRepository.autoUpdateEngine
    internal val appUpdateState = com.omni.downloader.engine.AndroidAppUpdates.state
    val engineUpdateMeta = DownloadEngine.engineUpdateMeta
    val accentColor: StateFlow<String> = settingsRepository.accentColor
    val amoledEnabled: StateFlow<Boolean> = settingsRepository.amoledEnabled
    val dynamicColorEnabled: StateFlow<Boolean> = settingsRepository.dynamicColorEnabled
    val appLanguage: StateFlow<String> = settingsRepository.appLanguage
    val themeMode: StateFlow<String> = settingsRepository.themeMode

    fun setThemeMode(mode: String) = settingsRepository.setThemeMode(mode)
    fun setAccentColor(accent: String) = settingsRepository.setAccentColor(accent)
    fun setAmoledEnabled(enabled: Boolean) = settingsRepository.setAmoledEnabled(enabled)
    fun setDynamicColorEnabled(enabled: Boolean) = settingsRepository.setDynamicColorEnabled(enabled)
    fun setFollowDefaultDownloadDir(follow: Boolean) = settingsRepository.setFollowDefaultDownloadDir(follow)
    fun setVideoDownloadPath(path: String) = settingsRepository.setVideoDownloadPath(path)
    fun setImageDownloadPath(path: String) = settingsRepository.setImageDownloadPath(path)
    fun setAudioDownloadPath(path: String) = settingsRepository.setAudioDownloadPath(path)
    fun setDefaultVideoContainer(container: String) {
        settingsRepository.setDefaultVideoContainer(container)
        _selectedVideoContainer.value = settingsRepository.defaultVideoContainer.value
    }
    fun setDuplicatePolicy(policy: String) = settingsRepository.setDuplicatePolicy(policy)
    fun setAutoCheckAppUpdate(enabled: Boolean) = settingsRepository.setAutoCheckAppUpdate(enabled)
    fun setAutoDownloadAppUpdate(enabled: Boolean) = settingsRepository.setAutoDownloadAppUpdate(enabled)
    fun setAutoUpdateEngine(enabled: Boolean) = settingsRepository.setAutoUpdateEngine(enabled)

    fun checkAppUpdate(force: Boolean = true) {
        viewModelScope.launch {
            runCatching {
                com.omni.downloader.engine.AndroidAppUpdates.checkAndMaybeDownload(
                    context = getApplication(),
                    force = force,
                    autoDownload = settingsRepository.autoDownloadAppUpdate.value
                )
            }
        }
    }

    internal fun downloadAppUpdate(update: com.omni.downloader.engine.AndroidAppUpdate) {
        viewModelScope.launch {
            com.omni.downloader.engine.AndroidAppUpdates.downloadUpdate(getApplication(), update)
        }
    }

    internal fun installAppUpdate(context: Context, apkFile: java.io.File): com.omni.downloader.engine.InstallLaunchResult {
        val result = com.omni.downloader.engine.AndroidAppUpdates.launchInstaller(context, apkFile)
        if (result == com.omni.downloader.engine.InstallLaunchResult.NEEDS_PERMISSION) {
            _message.value = strings.updateInstallPermissionHint
        }
        return result
    }
    val bilibiliCookie: StateFlow<String> = settingsRepository.bilibiliCookie
    val hasPromptedBilibiliLogin: StateFlow<Boolean> = settingsRepository.hasPromptedBilibiliLogin
    val hasShownRelayCompatTip: StateFlow<Boolean> = settingsRepository.hasShownRelayCompatTip
    val relaySites: StateFlow<List<RelaySite>> = settingsRepository.relaySites

    fun addRelaySite(site: RelaySite) {
        settingsRepository.addRelaySite(site)
    }

    fun removeRelaySite(siteId: String) {
        settingsRepository.removeRelaySite(siteId)
    }

    fun markRelayCompatTipShown() {
        settingsRepository.setHasShownRelayCompatTip(true)
    }

    fun markBilibiliLoginPrompted() {
        settingsRepository.setHasPromptedBilibiliLogin(true)
    }

    fun setAppLanguage(language: String) {
        settingsRepository.setAppLanguage(language)
    }

    fun updateBilibiliCookie(cookie: String) {
        val clean = cookie.trim()
        settingsRepository.setBilibiliCookie(clean)
        val sessions = com.omni.downloader.data.repository.SessionRepository.getInstance(getApplication())
        if (clean.isEmpty()) {
            sessions.clear("哔哩哔哩")
        } else {
            val header = if (!clean.contains("=") && !clean.contains(";")) "SESSDATA=$clean" else clean
            viewModelScope.launch {
                sessions.importCookieHeader("哔哩哔哩", header)
            }
        }
    }

    fun clearBilibiliCookie() {
        settingsRepository.clearBilibiliCookie()
        viewModelScope.launch {
            com.omni.downloader.data.repository.SessionRepository.getInstance(getApplication())
                .clearPlatformCompletely("哔哩哔哩")
        }
    }

    private val _inputUrl = MutableStateFlow("")
    val inputUrl: StateFlow<String> = _inputUrl.asStateFlow()

    private val _isAnalyzing = MutableStateFlow(false)
    val isAnalyzing: StateFlow<Boolean> = _isAnalyzing.asStateFlow()

    private val _metadata = MutableStateFlow<VideoMetadata?>(null)
    val metadata: StateFlow<VideoMetadata?> = _metadata.asStateFlow()

    private val _selectedMultiMediaIndex = MutableStateFlow(0)
    val selectedMultiMediaIndex: StateFlow<Int> = _selectedMultiMediaIndex.asStateFlow()

    private val _showFormatSheet = MutableStateFlow(false)
    val showFormatSheet: StateFlow<Boolean> = _showFormatSheet.asStateFlow()

    private val _errorDialogDetail = MutableStateFlow<String?>(null)
    val errorDialogDetail: StateFlow<String?> = _errorDialogDetail.asStateFlow()

    private val _selectedDownloadType = MutableStateFlow(DownloadType.VIDEO_WITH_AUDIO)
    val selectedDownloadType: StateFlow<DownloadType> = _selectedDownloadType.asStateFlow()

    private val _qualityPolicy = MutableStateFlow<QualitySelection?>(QualitySelection())
    val qualityPolicy = _qualityPolicy.asStateFlow()
    fun selectQualityPolicy(policy: QualitySelection?) {
        _qualityPolicy.value = policy
        val meta = _metadata.value ?: return
        val active = meta.multiMediaList.getOrElse(_selectedMultiMediaIndex.value) { meta }
        if (policy != null && active.hasSourceQualityChoices()) {
            runCatching { com.omni.downloader.engine.QualitySelector.select(active.availableVideoFormats, policy) }
                .onSuccess { _selectedVideoFormat.value = it }.onFailure { _message.value = it.message }
        }
    }

    private val _selectedVideoFormat = MutableStateFlow<FormatOption?>(null)
    val selectedVideoFormat: StateFlow<FormatOption?> = _selectedVideoFormat.asStateFlow()

    private val _selectedAudioFormat = MutableStateFlow(AudioFormat.MP3)
    val selectedAudioFormat: StateFlow<AudioFormat> = _selectedAudioFormat.asStateFlow()

    private val _selectedVideoContainer = MutableStateFlow(settingsRepository.defaultVideoContainer.value)
    val selectedVideoContainer: StateFlow<String> = _selectedVideoContainer.asStateFlow()
    fun selectVideoContainer(container: String) {
        val clean = container.lowercase().takeIf { it in setOf("mp4", "mkv", "webm", "auto") } ?: "mp4"
        _selectedVideoContainer.value = clean
    }

    private val _isUpdatingEngine = MutableStateFlow(false)
    val isUpdatingEngine: StateFlow<Boolean> = _isUpdatingEngine.asStateFlow()

    private val _message = MutableStateFlow<String?>(null)
    val message: StateFlow<String?> = _message.asStateFlow()

    init {
        viewModelScope.launch {
            inputDrafts.awaitLoaded()
            _inputUrl.value = inputDrafts.draft.value.home.ifBlank { inputDrafts.draft.value.images }
            imageInput.value = _inputUrl.value
            launch {
                while (true) {
                    kotlinx.coroutines.delay(30_000L)
                    pruneExpiredResults()
                }
            }
        }
    }

    private fun setHomeInput(url: String) {
        imageInput.value = url
        _inputUrl.value = url
        // 旧草稿可能只有 images。清空或修改统一输入时，两个字段必须同时更新。
        inputDrafts.update { it.copy(home = url, images = url) }
    }

    fun updateInputUrl(url: String) {
        clipboardJob?.cancel()
        shareJob?.cancel()
        _pendingShare.value = null
        val hasResult = analysisJob?.isActive == true || retainedVideo != null || retainedImages != null ||
            _metadata.value != null || imagePost.value != null || _errorDialogDetail.value != null ||
            imageError.value.isNotEmpty() || imageBrowserUrl.value.isNotEmpty() || _mediaNavigation.value != null
        if (hasResult && (url.isBlank() || (url != _inputUrl.value &&
                ParsedResultRetention.keyOf(url) !=
                ParsedResultRetention.keyOf(_inputUrl.value)))) {
            cancelMediaAnalysis()
            clearRetainedResults()
        }
        setHomeInput(url)
    }

    fun updateProxyUrl(url: String) {
        settingsRepository.setProxyUrl(url)
    }

    fun setDownloadPath(path: String) {
        settingsRepository.setDownloadPath(path)
    }

    fun resetDownloadPath() {
        settingsRepository.resetDownloadPath()
    }

    fun clearMessage() {
        _message.value = null
    }

    fun dismissErrorDialog() {
        _errorDialogDetail.value = null
    }

    fun dismissFormatSheet() {
        _showFormatSheet.value = false
    }

    fun selectMultiMediaIndex(index: Int) {
        val meta = _metadata.value ?: return
        if (index !in meta.multiMediaList.indices) return
        _selectedMultiMediaIndex.value = index
        val sub = meta.multiMediaList[index]
        _selectedVideoFormat.value = sub.availableVideoFormats.firstOrNull()
        if (sub.isGif) {
            _selectedDownloadType.value = DownloadType.GIF
        } else {
            _selectedDownloadType.value = DownloadType.VIDEO_WITH_AUDIO
        }
    }

    fun selectDownloadType(type: DownloadType) {
        _selectedDownloadType.value = type
        val meta = _metadata.value ?: return
        val currentMeta = if (meta.multiMediaList.isNotEmpty()) {
            meta.multiMediaList.getOrElse(_selectedMultiMediaIndex.value) { meta }
        } else meta
        if (type in setOf(DownloadType.VIDEO_WITH_AUDIO, DownloadType.VIDEO_ONLY)) {
            _selectedVideoFormat.value = com.omni.downloader.engine.GifMediaPolicy.resolveFormatForDownload(
                currentMeta, type, _selectedVideoFormat.value
            )
        }
    }

    fun selectVideoFormat(format: FormatOption) {
        _qualityPolicy.value = null
        _selectedVideoFormat.value = format
    }

    fun selectAudioFormat(format: AudioFormat) {
        _selectedAudioFormat.value = format
    }

    fun checkClipboardAndPaste(context: Context, autoDownload: Boolean = false): Job {
        clipboardJob?.cancel()
        shareJob?.cancel()
        _pendingShare.value = null
        // Main.immediate 可能在登记 clipboardJob 前完成短链接识别。同一事件中的手输应能先取消它。
        return viewModelScope.launch(Dispatchers.Main) {
            val extracted = try {
                // 剪贴板须在窗口持有焦点时读取，分享文本的扫描放在后台。
                val clipboard = context.getSystemService(ClipboardManager::class.java)
                val item = clipboard?.primaryClip?.takeIf { it.itemCount > 0 }?.getItemAt(0)
                val raw = item?.text ?: item?.uri?.toString().orEmpty()
                withContext(Dispatchers.Default) {
                    val text = raw.toString()
                    UrlSniffer.extractUrl(text) ?: LinkNormalizer.biliId(text.trim())
                }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (_: Exception) {
                _message.value = strings.vmClipboardUnreadable
                return@launch
            }
            if (extracted.isNullOrEmpty()) {
                _message.value = strings.vmClipboardNoLink
                return@launch
            }
            clipboardJob = null
            updateInputUrl(extracted)
            if (autoDownload) {
                _message.value = strings.vmPastedAnalyzing
                startAnalyze(rawUrl = extracted, autoDownload = true, context = context)
            } else _message.value = strings.vmPastedVideoLink
        }.also { clipboardJob = it }
    }

    fun startAnalyze(rawUrl: String? = null, autoDownload: Boolean = false, context: Context? = null) {
        clipboardJob?.cancel()
        startRoutedAnalysis(rawUrl ?: _inputUrl.value, MediaPage.VIDEO, autoDownload, context)
    }

    private fun isRelayAddress(url: String): Boolean {
        val host = runCatching { android.net.Uri.parse(url).host }.getOrNull() ?: return false
        val relay = UrlSniffer.matchesHost(url, "greenvideo.cc", "x2twitter.com", "snapany.com") ||
            settingsRepository.relaySites.value.any { site ->
                val relayHost = runCatching { android.net.Uri.parse(site.url).host }.getOrNull()
                host.equals(relayHost, ignoreCase = true)
            }
        return relay && !UrlSniffer.isDirectMediaUrl(url)
    }

    /** A late enhancement updates choices, never reopens a dismissed sheet or queues another task. */
    internal fun updateProgressiveMetadata(data: VideoMetadata) {
        val current = _metadata.value ?: return
        if (current.mediaId != data.mediaId || current.siteName != data.siteName) return
        val selected = _selectedVideoFormat.value
        _metadata.value = data
        _selectedVideoFormat.value = when {
            selected != null -> {
                data.availableVideoFormats.firstOrNull {
                    it.sourceUrl == selected.sourceUrl && it.formatId == selected.formatId
                } ?: selected.formatId.takeIf { it.isNotBlank() }?.let { fid ->
                    data.availableVideoFormats.firstOrNull { it.formatId == fid }
                } ?: data.availableVideoFormats.firstOrNull()
            }
            else -> data.availableVideoFormats.firstOrNull()
        }
    }

    private fun applyVideoMetadata(data: VideoMetadata, extracted: String, autoDownload: Boolean, context: Context?) {
                _metadata.value = data
                _matchedRuleSaveCover.value = false
                matchedRuleDuplicatePolicy = ""
                _selectedMultiMediaIndex.value = com.omni.downloader.engine.MediaSelection.initialIndex(
                    extracted, data.url, data.multiMediaList.map { it.url }
                )
                val activeMeta = data.multiMediaList.getOrElse(_selectedMultiMediaIndex.value) { data }
                val isAudioOnlyMedia = !activeMeta.isGif &&
                    activeMeta.availableVideoFormats.isEmpty() &&
                    activeMeta.availableAudioFormats.isNotEmpty()
                _selectedVideoFormat.value = activeMeta.availableVideoFormats.firstOrNull()
                    ?: activeMeta.availableAudioFormats.firstOrNull()
                if (activeMeta.availableVideoFormats.isNotEmpty()) {
                    // 清除上一轮残留策略，防止渐进元数据增强时把用户的首次点选覆盖回首项
                    _qualityPolicy.value = null
                }
                // 已识别动图默认导出 GIF，纯音频默认 AUDIO_ONLY，普通视频保留音画合流。
                _selectedDownloadType.value = when {
                    activeMeta.isGif -> DownloadType.GIF
                    isAudioOnlyMedia -> DownloadType.AUDIO_ONLY
                    else -> DownloadType.VIDEO_WITH_AUDIO
                }
                _selectedAudioFormat.value = AudioFormat.MP3

                val ruleContext = RuleMatchContext(
                    url = activeMeta.url.ifBlank { extracted },
                    originalUrl = extracted,
                    platform = activeMeta.siteName.ifBlank { UrlSniffer.identifySite(extracted) },
                    mediaType = when {
                        activeMeta.isGif -> "gif"
                        isAudioOnlyMedia -> "audio"
                        else -> "video"
                    },
                    title = activeMeta.title,
                    author = activeMeta.author,
                    durationSec = DownloadRuleEngine.parseDurationSeconds(
                        durationText = activeMeta.durationText,
                        expectedDurationMs = activeMeta.expectedDurationMs
                    )
                )
                val ruleCategory = if (data.multiMediaList.size > 1) {
                    com.omni.downloader.engine.RuleCategory.COLLECTION
                } else {
                    com.omni.downloader.engine.RuleCategory.QUICK_PARSE
                }
                val matchedRule = DownloadRuleEngine.match(
                    rules = rulesRepository.rules.value,
                    rulesEnabled = rulesRepository.rulesEnabled.value,
                    activeRuleId = rulesRepository.activeRuleIdFor(ruleCategory),
                    context = ruleContext,
                    category = ruleCategory
                )
                val rulePlan = matchedRule?.let { DownloadRuleEngine.planForVideo(activeMeta, it) }
                if (rulePlan != null) {
                    _selectedDownloadType.value = rulePlan.downloadType
                    _selectedAudioFormat.value = rulePlan.audioFormat
                    if (rulePlan.downloadType in setOf(DownloadType.VIDEO_WITH_AUDIO, DownloadType.VIDEO_ONLY)) {
                        _selectedVideoContainer.value = rulePlan.container
                    }
                    if (rulePlan.selectedFormat != null) {
                        _qualityPolicy.value = null
                        _selectedVideoFormat.value = com.omni.downloader.engine.GifMediaPolicy.resolveFormatForDownload(
                            activeMeta, rulePlan.downloadType, rulePlan.selectedFormat
                        )
                    } else if (rulePlan.downloadType in setOf(DownloadType.VIDEO_WITH_AUDIO, DownloadType.VIDEO_ONLY)) {
                        _selectedVideoFormat.value = com.omni.downloader.engine.GifMediaPolicy.resolveFormatForDownload(
                            activeMeta, rulePlan.downloadType, _selectedVideoFormat.value
                        )
                    }
                    _matchedRuleSaveCover.value = rulePlan.saveCover
                    matchedRuleDuplicatePolicy = rulePlan.duplicatePolicy
                }

                val exactFormatMissing = rulePlan != null &&
                    rulePlan.rule.quality.fallback == "exact_or_fail" &&
                    rulePlan.downloadType in setOf(DownloadType.VIDEO_WITH_AUDIO, DownloadType.VIDEO_ONLY) &&
                    rulePlan.selectedFormat == null

                if (exactFormatMissing) {
                    _message.value = strings.vmRuleExactFormatMissing.format(rulePlan!!.rule.name)
                    _showFormatSheet.value = true
                    return
                }

                if (rulePlan != null) {
                    _message.value = strings.vmRuleMatched.format(rulePlan.rule.name)
                }

                val shouldAutoDownload = (autoDownload || rulePlan?.autoDownload == true) && context != null
                if (shouldAutoDownload) {
                    if (data.multiMediaList.size > 1) {
                        when (settingsRepository.quickDownloadMultiPolicy.value) {
                            SettingsRepository.QUICK_MULTI_SINGLE -> startDownload(context!!, saveCover = rulePlan?.saveCover ?: false)
                            SettingsRepository.QUICK_MULTI_ALL -> startDownloadAllMultiMedia(context!!)
                            else -> {
                                // 每次询问（默认）：识别到多视频/合集时弹出解析结果由用户决定
                                _message.value = strings.vmCollectionDetected.format(data.multiMediaList.size)
                                _showFormatSheet.value = true
                            }
                        }
                    } else {
                        startDownload(context!!, saveCover = rulePlan?.saveCover ?: false)
                    }
                } else {
                    _showFormatSheet.value = true
                }
    }

    /**
     * 创建任务并启动后台服务下载当前选中的视频
     */
    fun startDownload(context: Context, saveCover: Boolean = false) {
        val meta = _metadata.value ?: return
        val currentMeta = if (meta.multiMediaList.isNotEmpty()) {
            meta.multiMediaList.getOrElse(_selectedMultiMediaIndex.value) { meta }
        } else meta

        val type = _selectedDownloadType.value
        val rawFormat = if (_qualityPolicy.value != null && currentMeta.hasSourceQualityChoices()) {
            runCatching { com.omni.downloader.engine.QualitySelector.select(currentMeta.availableVideoFormats, _qualityPolicy.value!!) }
                .getOrElse { _message.value = it.message; return }
        } else _selectedVideoFormat.value
        val format = if (type in setOf(DownloadType.VIDEO_WITH_AUDIO, DownloadType.VIDEO_ONLY)) {
            com.omni.downloader.engine.GifMediaPolicy.resolveFormatForDownload(currentMeta, type, rawFormat)
        } else rawFormat
        val audioFormat = _selectedAudioFormat.value
        val resolutionLabel = when (type) {
            DownloadType.COVER -> strings.vmCoverOriginal
            DownloadType.AUDIO_ONLY -> audioFormat.ext.uppercase()
            DownloadType.GIF -> "GIF"
            else -> format?.resolutionLabel ?: strings.vmDefaultQuality
        }

        val task = namingRepository.applyToTask(
            DownloadTask(
                id = UUID.randomUUID().toString().replace("-", "").take(12),
                url = currentMeta.url,
                title = currentMeta.title,
                author = currentMeta.author,
                thumbnailUrl = currentMeta.thumbnailUrl,
                downloadType = type,
                selectedResolution = resolutionLabel,
                audioFormat = audioFormat,
                schemaVersion = 3,
                qualitySelection = qualityFor(type, format, audioFormat),
                selectedVideoFormatId = exactFormatId(format),
                sourceRef = format?.sourceRef.orEmpty(),
                providerId = currentMeta.providerId,
                selectedVideoIsMuxed = format?.let { !it.isVideoOnly && !it.isAudioOnly } ?: false,
                mediaId = currentMeta.mediaId,
                expectedDurationMs = format?.sourceDurationMs?.takeIf { it > 0 } ?: currentMeta.expectedDurationMs,
                selectedWidth = format?.takeUnless { it.isSynthetic }?.width ?: 0,
                selectedHeight = format?.takeUnless { it.isSynthetic }?.height ?: 0,
                requireAudio = com.omni.downloader.engine.GifMediaPolicy.requiresAudio(currentMeta, format),
                directMediaUrl = com.omni.downloader.engine.GifMediaPolicy.resolveDirectMediaUrl(currentMeta, format),
                directMediaHeaders = DomesticMediaSource.headers(currentMeta.siteName) + format?.sourceHeaders.orEmpty(),
                duplicatePolicy = matchedRuleDuplicatePolicy,
                transcodeWidth = format?.localTranscodeWidth ?: 0,
                transcodeHeight = format?.localTranscodeHeight ?: 0,
                transcodeCodec = format?.localTranscodeCodec.orEmpty()
            ),
            platform = currentMeta.siteName,
            codec = format?.localTranscodeCodec.orEmpty(),
            durationSec = DownloadRuleEngine.parseDurationSeconds(currentMeta.durationText, currentMeta.expectedDurationMs),
            isCollection = false
        )

        repository.addTask(task)
        DownloadService.startDownload(context, task.id)

        if (saveCover && currentMeta.thumbnailUrl.isNotBlank()) {
            val coverTask = namingRepository.applyToTask(
                DownloadTask(
                    id = UUID.randomUUID().toString().replace("-", "").take(12),
                    url = currentMeta.url,
                    title = strings.vmCoverSuffix.format(currentMeta.title),
                    author = currentMeta.author,
                    thumbnailUrl = currentMeta.thumbnailUrl,
                    downloadType = DownloadType.COVER,
                    selectedResolution = strings.vmCoverOriginal,
                    schemaVersion = 3,
                    audioFormat = AudioFormat.MP3
                ),
                platform = currentMeta.siteName,
                isCollection = false
            )
            repository.addTask(coverTask)
            DownloadService.startDownload(context, coverTask.id)
        }

        _showFormatSheet.value = false
        _message.value = if (saveCover) strings.vmAddedQueueWithCover.format(task.title)
            else strings.vmAddedQueue.format(task.title)
    }

    /**
     * 将从第三方中转网页捕获到的视频下载直链直接加入后台下载队列
     */
    fun startDirectDownload(
        context: Context,
        directUrl: String,
        title: String? = null,
        author: String? = null,
        thumbnailUrl: String = ""
    ) {
        val resolvedTitle = title?.takeIf { it.isNotBlank() } ?: strings.vmRelayVideoTitle
        val (cleanUrl, unpackedTitle) = UrlSniffer.unpackDirectMediaUrl(directUrl, resolvedTitle)
        val candidateTitle = if (unpackedTitle.isNotBlank() && unpackedTitle != resolvedTitle && unpackedTitle != strings.vmRelayVideoTitle) unpackedTitle else resolvedTitle
        val safeTitle = candidateTitle
            .replace(Regex("""[\\/:*?"<>|]"""), "_")
            .trim()
            .ifBlank { strings.vmRelayVideoTitle }
            .take(60)

        val task = namingRepository.applyToTask(
            DownloadTask(
                id = UUID.randomUUID().toString().replace("-", "").take(12),
                url = cleanUrl,
                title = safeTitle,
                author = author ?: strings.vmRelayAuthor,
                thumbnailUrl = thumbnailUrl,
                downloadType = DownloadType.VIDEO_WITH_AUDIO,
                selectedResolution = strings.vmRelayDirectLink,
                schemaVersion = 3,
                audioFormat = AudioFormat.MP3
            ),
            isCollection = false,
            authorOverride = author.orEmpty()
        )
        repository.addTask(task)
        DownloadService.startDownload(context, task.id)
        _message.value = strings.vmRelayCaptured.format(safeTitle)
    }

    /** 把 UI 上选中的格式转换为持久化的质量意图。 */
    private fun qualityFor(
        type: DownloadType,
        format: FormatOption?,
        audioFormat: AudioFormat
    ): QualitySelection {
        val chosenContainer = _selectedVideoContainer.value.takeIf { it in setOf("mp4", "mkv", "webm", "auto") } ?: "mp4"
        if (type != DownloadType.AUDIO_ONLY && type != DownloadType.COVER) {
            _qualityPolicy.value?.let { return it.copy(container = chosenContainer) }
        }
        val height = format?.let { if (it.width > 0 && it.height > 0) minOf(it.width, it.height) else it.height }?.takeIf { it > 0 } ?: 0
        return when {
            type == DownloadType.AUDIO_ONLY -> QualitySelection(
                mode = QualityMode.BEST_AVAILABLE,
                container = audioFormat.ext
            )
            type == DownloadType.COVER || format == null -> QualitySelection(container = chosenContainer)
            format.isSynthetic ||
                format.formatId.lowercase() in setOf("best", "gif") -> QualitySelection(
                mode = if (height > 0) QualityMode.MAX_HEIGHT else QualityMode.BEST_AVAILABLE,
                maxHeight = height,
                container = chosenContainer
            )
            else -> QualitySelection(
                mode = QualityMode.EXACT_FORMAT,
                maxHeight = height,
                allowLowerQuality = false,
                container = chosenContainer
            )
        }
    }

    /** 只有 yt-dlp 真实格式 ID 才能用于 -f；UI 兜底项与 B 站自定义 ID 一律忽略。 */
    private fun exactFormatId(format: FormatOption?): String {
        if (format == null || format.isSynthetic) return ""
        val id = format.formatId.trim()
        if (id.isBlank()) return ""
        if (id.startsWith("local_transcode:")) return ""
        if (id.lowercase() in setOf("best", "gif", "1080", "720", "480", "360")) return ""
        return id
    }

    /**
     * 一键直接下载当前选中的视频封面至系统相册
     */
    fun downloadCoverDirectly(context: Context) {
        val meta = _metadata.value ?: return
        val currentMeta = if (meta.multiMediaList.isNotEmpty()) {
            meta.multiMediaList.getOrElse(_selectedMultiMediaIndex.value) { meta }
        } else meta

        if (currentMeta.thumbnailUrl.isBlank()) {
            _message.value = strings.vmNoCoverUrl
            return
        }

        val task = namingRepository.applyToTask(
            DownloadTask(
                id = UUID.randomUUID().toString().replace("-", "").take(12),
                url = currentMeta.url,
                title = currentMeta.title,
                author = currentMeta.author,
                thumbnailUrl = currentMeta.thumbnailUrl,
                downloadType = DownloadType.COVER,
                selectedResolution = strings.vmCoverOriginal,
                schemaVersion = 3,
                audioFormat = AudioFormat.MP3
            ),
            platform = currentMeta.siteName,
            isCollection = false
        )

        repository.addTask(task)
        DownloadService.startDownload(context, task.id)

        _showFormatSheet.value = false
        _message.value = strings.vmCoverStarted.format(task.title)
    }

    /**
     * 批量下载用户勾选的合集/多视频列表
     * @param selectedIndices 选中的分集索引集合，若为空则默认下载全部
     */
    fun startDownloadSelectedMultiMedia(context: Context, selectedIndices: Set<Int>, saveCover: Boolean = false) {
        val meta = _metadata.value ?: return
        val list = meta.multiMediaList
        if (list.isEmpty()) {
            startDownload(context, saveCover)
            return
        }

        val targetList = if (selectedIndices.isNotEmpty()) {
            selectedIndices.sorted().mapNotNull { list.getOrNull(it) }
        } else {
            list
        }

        if (targetList.isEmpty()) {
            _message.value = strings.vmSelectVideosFirst
            return
        }

        val type = _selectedDownloadType.value
        val format = _selectedVideoFormat.value
        val audioFormat = _selectedAudioFormat.value

        val resolutionLabel = when (type) {
            DownloadType.COVER -> strings.vmCoverOriginal
            DownloadType.AUDIO_ONLY -> audioFormat.ext.uppercase()
            DownloadType.GIF -> "GIF"
            else -> format?.resolutionLabel ?: strings.vmBestQuality
        }

        val isCollection = targetList.size > 1
        val collectionId = if (isCollection) "col_" + UUID.randomUUID().toString().replace("-", "").take(12) else null
        val collectionTitle = meta.title.ifBlank { strings.vmCollectionTitle }
        val totalEpisodes = targetList.size

        val tasksToAdd = mutableListOf<DownloadTask>()

        targetList.forEachIndexed { index, sub ->
            val finalType = com.omni.downloader.engine.GifMediaPolicy.resolveMultiMediaDownloadType(type, sub.isGif)

            // 每个分集独立校验格式：根列表的 format ID 不一定存在于该分集中
            val chosenContainer = if (finalType == DownloadType.AUDIO_ONLY) audioFormat.ext
                else _selectedVideoContainer.value.takeIf { it in setOf("mp4", "mkv", "webm", "auto") } ?: "mp4"
            val policy = (_qualityPolicy.value ?: QualitySelection(mode = QualityMode.MAX_HEIGHT,
                maxHeight = format?.let { minOf(it.width, it.height) } ?: 0)).copy(container = chosenContainer)
            val rawSubFormat = if (sub.hasSourceQualityChoices()) {
                runCatching { com.omni.downloader.engine.QualitySelector.select(sub.availableVideoFormats, policy) }.getOrNull()
            } else sub.availableVideoFormats.firstOrNull()
            val subFormat = com.omni.downloader.engine.GifMediaPolicy.resolveFormatForDownload(sub, finalType, rawSubFormat)
            val subResolutionLabel = when (finalType) {
                DownloadType.COVER -> strings.vmCoverOriginal
                DownloadType.AUDIO_ONLY -> audioFormat.ext.uppercase()
                DownloadType.GIF -> "GIF"
                else -> subFormat?.resolutionLabel ?: resolutionLabel
            }
            val task = namingRepository.applyToTask(
                DownloadTask(
                    id = UUID.randomUUID().toString().replace("-", "").take(12),
                    url = sub.url,
                    title = sub.title,
                    author = sub.author.ifBlank { meta.author },
                    thumbnailUrl = sub.thumbnailUrl.ifBlank { meta.thumbnailUrl },
                    downloadType = finalType,
                    selectedResolution = subResolutionLabel,
                    audioFormat = audioFormat,
                    schemaVersion = 3,
                    qualitySelection = policy,
                    selectedVideoFormatId = if (sub.siteName == "哔哩哔哩") "" else exactFormatId(subFormat),
                    sourceRef = subFormat?.sourceRef.orEmpty(),
                    providerId = sub.providerId.ifBlank { meta.providerId },
                    mediaId = sub.mediaId, expectedDurationMs = subFormat?.sourceDurationMs?.takeIf { it > 0 } ?: sub.expectedDurationMs,
                    selectedWidth = if (sub.siteName == "哔哩哔哩") 0 else subFormat?.width ?: 0,
                    selectedHeight = if (sub.siteName == "哔哩哔哩") 0 else subFormat?.height ?: 0,
                    requireAudio = com.omni.downloader.engine.GifMediaPolicy.requiresAudio(sub, subFormat),
                    selectedVideoIsMuxed = subFormat?.let { !it.isVideoOnly && !it.isAudioOnly } ?: false,
                    collectionId = collectionId,
                    collectionTitle = if (isCollection) collectionTitle else null,
                    episodeIndex = if (isCollection) index + 1 else 0,
                    episodeTotal = if (isCollection) totalEpisodes else 0,
                    directMediaUrl = com.omni.downloader.engine.GifMediaPolicy.resolveDirectMediaUrl(sub, subFormat),
                    directMediaHeaders = DomesticMediaSource.headers(sub.siteName) + subFormat?.sourceHeaders.orEmpty(),
                    transcodeWidth = subFormat?.localTranscodeWidth ?: 0,
                    transcodeHeight = subFormat?.localTranscodeHeight ?: 0,
                    transcodeCodec = subFormat?.localTranscodeCodec.orEmpty()
                ),
                platform = sub.siteName.ifBlank { meta.siteName },
                codec = subFormat?.localTranscodeCodec.orEmpty(),
                durationSec = DownloadRuleEngine.parseDurationSeconds(sub.durationText, sub.expectedDurationMs),
                isCollection = isCollection
            )
            tasksToAdd.add(task)

            if (saveCover && sub.thumbnailUrl.isNotBlank()) {
                val coverTask = namingRepository.applyToTask(
                    DownloadTask(
                        id = UUID.randomUUID().toString().replace("-", "").take(12),
                        url = sub.url,
                        title = strings.vmCoverSuffix.format(sub.title),
                        author = sub.author.ifBlank { meta.author },
                        thumbnailUrl = sub.thumbnailUrl,
                        downloadType = DownloadType.COVER,
                        selectedResolution = strings.vmCoverOriginal,
                        audioFormat = AudioFormat.MP3,
                        collectionId = collectionId,
                        collectionTitle = if (isCollection) collectionTitle else null,
                        episodeIndex = if (isCollection) index + 1 else 0,
                        episodeTotal = if (isCollection) totalEpisodes else 0
                    ),
                    platform = sub.siteName.ifBlank { meta.siteName },
                    isCollection = isCollection
                )
                tasksToAdd.add(coverTask)
            }
        }

        repository.addTasks(tasksToAdd)
        tasksToAdd.forEach { task ->
            DownloadService.startDownload(context, task.id)
        }

        _showFormatSheet.value = false
        _message.value = if (isCollection) {
            strings.vmCollectionQueued.format(targetList.size)
        } else {
            strings.vmDownloadStarted.format(targetList[0].title)
        }
    }

    /**
     * 一键将多视频推文中的所有独立视频加入下载队列
     */
    fun startDownloadAllMultiMedia(context: Context) {
        val meta = _metadata.value ?: return
        startDownloadSelectedMultiMedia(context, meta.multiMediaList.indices.toSet())
    }

    fun retryTask(context: Context, taskId: String) {
        val task = repository.getTask(taskId) ?: return
        if (task.status !in setOf(TaskStatus.FAILED, TaskStatus.CANCELLED, TaskStatus.WAITING_FOR_AUTH)) return
        repository.updateTaskProgress(taskId, 0f, "", "", TaskStatus.PENDING)
        DownloadService.startDownload(context, taskId)
    }

    fun cancelTask(context: Context, taskId: String) {
        DownloadService.cancelDownload(context, taskId)
        _message.value = strings.vmTaskCancelled
    }

    fun deleteTask(taskId: String, deleteFile: Boolean) {
        repository.removeTask(taskId, deleteFile)
        _message.value = if (deleteFile) strings.vmDeletedWithFile else strings.vmRemovedFromList
    }

    /**
     * 取消合集下的所有正在下载或等待中的分集
     */
    fun cancelCollection(context: Context, collectionId: String) {
        val allTasks = repository.tasks.value.filter { it.collectionId == collectionId }
        allTasks.forEach { task ->
            if (task.status == TaskStatus.DOWNLOADING || task.status == TaskStatus.PROCESSING || task.status == TaskStatus.PENDING) {
                DownloadService.cancelDownload(context, task.id)
            }
        }
        _message.value = strings.vmCollectionCancelled
    }

    /**
     * 删除整个合集记录及可选本地文件
     */
    fun deleteCollection(collectionId: String, deleteFile: Boolean) {
        repository.clearTasks({ it.collectionId == collectionId }, deleteLocalFiles = deleteFile)
        _message.value = if (deleteFile) strings.vmCollectionDeletedWithFile else strings.vmCollectionRemoved
    }

    /**
     * 重试合集中未完成（失败或取消）的分集
     */
    fun retryCollection(context: Context, collectionId: String) {
        val allTasks = repository.tasks.value.filter { it.collectionId == collectionId }
        val toRetry = allTasks.filter { it.status == TaskStatus.FAILED || it.status == TaskStatus.WAITING_FOR_AUTH || it.status == TaskStatus.CANCELLED }
        toRetry.forEach { task ->
            repository.updateTaskProgress(task.id, 0f, "", "", TaskStatus.PENDING)
            DownloadService.startDownload(context, task.id)
        }
        _message.value = strings.vmCollectionRetried.format(toRetry.size)
    }

    /**
     * 智能批量清除历史记录
     * @param pageIndex 0: 全部(清除已完成/失败/取消), 1: 正在下载(清除残留失败/取消), 2: 已完成(清除已完成)
     */
    fun clearFinishedTasks(pageIndex: Int = 0) {
        val predicate: (com.omni.downloader.data.model.DownloadTask) -> Boolean = when (pageIndex) {
            2 -> { task -> task.status == TaskStatus.COMPLETED }
            1 -> { task -> task.status == TaskStatus.FAILED || task.status == TaskStatus.CANCELLED }
            else -> { task ->
                task.status == TaskStatus.COMPLETED || task.status == TaskStatus.FAILED || task.status == TaskStatus.CANCELLED
            }
        }
        val count = repository.clearTasks(predicate, deleteLocalFiles = false)
        _message.value = if (count > 0) strings.vmClearedCount.format(count) else strings.vmNothingToClear
    }

    /**
     * 终止所有未完成任务并彻底删除本地临时残留文件
     */
    fun cancelAndCleanAllActiveTasks(context: Context) {
        viewModelScope.launch(Dispatchers.IO) {
            val allTasks = repository.tasks.value
            val unfinished = allTasks.filter {
                it.status == TaskStatus.DOWNLOADING ||
                it.status == TaskStatus.PROCESSING ||
                it.status == TaskStatus.PENDING ||
                it.status == TaskStatus.FAILED ||
                it.status == TaskStatus.CANCELLED
            }
            if (unfinished.isEmpty()) return@launch

            // 1. 终止正在执行的底层进程并清空下载服务队列
            DownloadService.cancelAllDownloads(context)
            unfinished.forEach { task ->
                DownloadEngine.cancelTask(task.id)
            }

            // 2. 清理各任务关联的本地残留文件
            unfinished.forEach { task ->
                if (task.localFilePath.isNotBlank()) {
                    try {
                        if (task.localFilePath.startsWith("content://")) getApplication<android.app.Application>().contentResolver.delete(android.net.Uri.parse(task.localFilePath), null, null) else { val f = File(task.localFilePath); if (f.exists()) f.delete() }
                    } catch (ignored: Exception) {}
                }
            }

            // 3. 清理缓存目录中的 staging 临时目录
            try {
                val stagingDir = File(context.cacheDir, "staging")
                if (stagingDir.exists() && stagingDir.isDirectory) {
                    stagingDir.listFiles()?.forEach { file ->
                        try { file.delete() } catch (ignored: Exception) {}
                    }
                }
            } catch (ignored: Exception) {}

            // 4. 从数据仓库彻底批量清除记录
            val unfinishedIds = unfinished.map { it.id }.toSet()
            repository.clearTasks({ task -> task.id in unfinishedIds }, deleteLocalFiles = true)

            _message.value = strings.vmStoppedTasks.format(unfinished.size)
        }
    }

    fun updateEngine(context: Context) {
        viewModelScope.launch {
            _isUpdatingEngine.value = true
            val res = DownloadEngine.updateEngine(context)
            _isUpdatingEngine.value = false
            res.onSuccess { msg ->
                _message.value = strings.vmEngineUpdated.format(msg)
            }.onFailure { err ->
                _errorDialogDetail.value = strings.vmEngineUpdateFailed.format(err.message)
            }
        }
    }
}
