import XCTest

final class NavigationTests: XCTestCase {
    /// 兼容 iPhone 底部 TabBar 与 iPadOS 18 顶部浮动胶囊 Tab 栏。
    private func navTab(_ app: XCUIApplication, _ title: String) -> XCUIElement {
        let barButton = app.tabBars.buttons[title]
        if barButton.exists { return barButton }
        let direct = app.buttons[title].firstMatch
        if direct.exists { return direct }
        return barButton
    }

    @MainActor private func waitForTab(_ app: XCUIApplication, _ title: String, timeout: TimeInterval = 5) -> XCUIElement {
        let barButton = app.tabBars.buttons[title]
        let direct = app.buttons[title].firstMatch
        let deadline = Date().addingTimeInterval(timeout)
        while Date() < deadline {
            if barButton.exists { return barButton }
            if direct.exists { return direct }
            RunLoop.current.run(until: Date().addingTimeInterval(0.2))
        }
        return navTab(app, title)
    }

    @MainActor func testDarkLandscapeLayout() {
        let app = XCUIApplication()
        app.launchArguments = ["-AppleLanguages", "(zh-Hans)", "-AppleLocale", "zh_CN", "-omni.language", "zh-CN", "-com.omni.downloader.appearance", "dark"]
        app.launch()
        XCTAssertTrue(app.textFields["omni.video.url"].waitForExistence(timeout: 15))
        XCUIDevice.shared.orientation = .landscapeRight
        let rotated = XCTNSPredicateExpectation(predicate: NSPredicate { _, _ in app.frame.width > app.frame.height }, object: nil)
        XCTAssertEqual(XCTWaiter.wait(for: [rotated], timeout: 10), .completed)
        let settingsTab = waitForTab(app, "设置", timeout: 5)
        XCTAssertTrue(settingsTab.exists)
        settingsTab.tap()
        let homeTab = waitForTab(app, "首页", timeout: 5)
        XCTAssertTrue(homeTab.exists)
        homeTab.tap()
        XCTAssertTrue(waitForTab(app, "首页", timeout: 3).isHittable)
        XCTAssertTrue(waitForTab(app, "设置", timeout: 3).isHittable)
        let image = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        image.name = "iOS-dark-landscape"
        image.lifetime = .keepAlways
        add(image)
        XCUIDevice.shared.orientation = .portrait
    }

    @MainActor func testFourPagesAndCategorizedSettings() {
        let app = XCUIApplication()
        app.launchArguments = ["-AppleLanguages", "(zh-Hans)", "-AppleLocale", "zh_CN", "-omni.language", "zh-CN"]
        app.launch()
        XCTAssertTrue(app.textFields["omni.video.url"].waitForExistence(timeout: 15))
        let analyze = app.buttons["omni.action.analyze"]
        XCTAssertTrue(analyze.exists)
        XCTAssertFalse(analyze.isEnabled)
        XCTAssertGreaterThanOrEqual(analyze.frame.height, 44)

        let field = app.textFields["omni.video.url"]
        field.tap()
        field.typeText("https://example.com/video")
        XCTAssertTrue(analyze.isEnabled)
        app.buttons["清空"].tap()
        XCTAssertFalse(analyze.isEnabled)
        // 通过原生键盘工具栏“完成”收起软键盘，再切换底栏
        if app.keyboards.element.exists {
            let doneBtn = app.toolbars.buttons["完成"]
            if doneBtn.waitForExistence(timeout: 3) {
                doneBtn.tap()
            } else {
                app.buttons["完成"].tap()
            }
        }
        let kbGone = XCTNSPredicateExpectation(predicate: NSPredicate(format: "exists == false"), object: app.keyboards.element)
        _ = XCTWaiter.wait(for: [kbGone], timeout: 5)

        let homeShot = XCTAttachment(screenshot: app.screenshot())
        homeShot.name = "iOS-home"
        homeShot.lifetime = .keepAlways
        add(homeShot)

        let settingsTab = waitForTab(app, "设置", timeout: 5)
        XCTAssertTrue(settingsTab.exists)
        settingsTab.tap()
        XCTAssertTrue(app.navigationBars["偏好设置"].waitForExistence(timeout: 5))
        let settingsShot = XCTAttachment(screenshot: app.screenshot())
        settingsShot.name = "iOS-settings"
        settingsShot.lifetime = .keepAlways
        add(settingsShot)

        for title in ["外观与语言", "下载与存储", "下载规则", "GIF 工具", "网络代理", "中转站", "账号", "下载引擎", "关于"] {
            if !app.staticTexts[title].exists { app.swipeUp() }
            XCTAssertTrue(app.staticTexts[title].waitForExistence(timeout: 3), title)
        }

        // 回到顶部并进入下载规则子页截图
        if !app.buttons["omni.settings.rules"].isHittable { app.swipeDown() }
        app.buttons["omni.settings.rules"].tap()
        XCTAssertTrue(app.navigationBars["下载规则"].waitForExistence(timeout: 5))
        let rulesShot = XCTAttachment(screenshot: app.screenshot())
        rulesShot.name = "iOS-rules"
        rulesShot.lifetime = .keepAlways
        add(rulesShot)
        app.navigationBars.buttons.element(boundBy: 0).tap()

        // 进入账号子页截图
        if !app.buttons["omni.settings.accounts"].isHittable { app.swipeUp() }
        app.buttons["omni.settings.accounts"].tap()
        XCTAssertTrue(app.navigationBars["账号"].waitForExistence(timeout: 5))
        let accountsShot = XCTAttachment(screenshot: app.screenshot())
        accountsShot.name = "iOS-accounts"
        accountsShot.lifetime = .keepAlways
        add(accountsShot)
        app.navigationBars.buttons.element(boundBy: 0).tap()

        waitForTab(app, "批量", timeout: 5).tap()
        XCTAssertTrue(app.textViews["omni.batch.input"].waitForExistence(timeout: 5))
        let batchShot = XCTAttachment(screenshot: app.screenshot())
        batchShot.name = "iOS-batch"
        batchShot.lifetime = .keepAlways
        add(batchShot)

        waitForTab(app, "任务", timeout: 5).tap()
        XCTAssertTrue(app.navigationBars["下载任务"].waitForExistence(timeout: 5))
        let tasksShot = XCTAttachment(screenshot: app.screenshot())
        tasksShot.name = "iOS-tasks"
        tasksShot.lifetime = .keepAlways
        add(tasksShot)
    }
}
