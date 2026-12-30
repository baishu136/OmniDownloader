package com.omni.downloader

import androidx.test.platform.app.InstrumentationRegistry
import com.omni.downloader.data.repository.SettingsRepository
import com.omni.downloader.data.repository.UserAgreement
import org.junit.rules.ExternalResource

/** 隔离首次启动弹窗，避免其拦截测试手势。 */
class ExistingUserRule : ExternalResource() {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val settings = SettingsRepository.getInstance(context)
    private lateinit var version: String
    private lateinit var hash: String

    override fun before() {
        version = settings.acceptedUserAgreementVersion.value
        hash = settings.acceptedUserAgreementHash.value
        val document = UserAgreement.current(context)
        settings.acceptUserAgreement(document.version, document.sha256)
    }

    override fun after() {
        settings.acceptUserAgreement(version, hash)
    }
}
