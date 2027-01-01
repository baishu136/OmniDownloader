import XCTest

final class NavigationTests: XCTestCase {
    /// 兼容底部液态玻璃悬浮胶囊导航栏与系统 TabBar。
    private func navTab(_ app: XCUIApplication, id: String, title: String) -> XCUIElement {
        let byId = app.buttons[id].firstMatch
        if byId.exists { return byId }
        let barButton = app.tabBars.buttons[title]
        if barButton.exists { return barButton }
        return app.buttons[title].firstMatch
    }

    @MainActor private func waitForTab(_ app: XCUIApplication, id: String, title: String, timeout: TimeInterval = 5) -> XCUIElement {
        let byId = app.buttons[id].firstMatch
        let barButton = app.tabBars.buttons[title]
        let direct = app.buttons[title].firstMatch
        let deadline = Date().addingTimeInterval(timeout)
        while Date() < deadline {
            if byId.exists { return byId }
            if barButton.exists { return barButton }
            if direct.exists { return direct }
            RunLoop.current.run(until: Date().addingTimeInterval(0.2))
        }
        return navTab(app, id: id, title: title)
    }

    @MainActor private func acceptAgreementIfPresent(_ app: XCUIApplication) {
        let checkbox = app.buttons["同意用户协议与免责声明"]
        if checkbox.waitForExistence(timeout: 4) {
            checkbox.tap()
            let startBtn = app.buttons["开始使用"]
            if startBtn.waitForExistence(timeout: 2) {
                startBtn.tap()
            }
        }
    }

    @MainActor func testDarkLandscapeLayout() {
        let app = XCUIApplication()
        app.launchArguments = ["-AppleLanguages", "(zh-Hans)", "-AppleLocale", "zh_CN", "-omni.language", "zh-CN", "-com.omni.downloader.appearance", "dark"]
        app.launch()
        acceptAgreementIfPresent(app)
        let urlInput = app.descendants(matching: .any)["omni.video.url"].firstMatch
        XCTAssertTrue(urlInput.waitForExistence(timeout: 15))
        XCUIDevice.shared.orientation = .landscapeRight
        let rotated = XCTNSPredicateExpectation(predicate: NSPredicate { _, _ in app.frame.width > app.frame.height }, object: nil)
        XCTAssertEqual(XCTWaiter.wait(for: [rotated], timeout: 10), .completed)
        let settingsTab = waitForTab(app, id: "omni.tab.settings", title: "设置", timeout: 5)
        XCTAssertTrue(settingsTab.exists)
        settingsTab.tap()
        let parseTab = waitForTab(app, id: "omni.tab.parse", title: "解析", timeout: 5)
        XCTAssertTrue(parseTab.exists)
        parseTab.tap()
        let parseReady = XCTNSPredicateExpectation(predicate: NSPredicate(format: "isHittable == true"), object: waitForTab(app, id: "omni.tab.parse", title: "解析", timeout: 3))
        let settingsReady = XCTNSPredicateExpectation(predicate: NSPredicate(format: "isHittable == true"), object: waitForTab(app, id: "omni.tab.settings", title: "设置", timeout: 3))
        XCTAssertEqual(XCTWaiter.wait(for: [parseReady, settingsReady], timeout: 5), .completed)
        let image = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        image.name = "iOS-dark-landscape"
        image.lifetime = .keepAlways
        add(image)
        XCUIDevice.shared.orientation = .portrait
    }

    @MainActor func testThreePagesAndCategorizedSettings() {
        let app = XCUIApplication()
        app.launchArguments = ["-AppleLanguages", "(zh-Hans)", "-AppleLocale", "zh_CN", "-omni.language", "zh-CN"]
        app.launch()
        acceptAgreementIfPresent(app)
        let field = app.descendants(matching: .any)["omni.video.url"].firstMatch
        XCTAssertTrue(field.waitForExistence(timeout: 15))
        let analyze = app.buttons["omni.action.analyze"]
        XCTAssertTrue(analyze.exists)
        XCTAssertFalse(analyze.isEnabled)
        XCTAssertGreaterThanOrEqual(analyze.frame.height, 44)
        let importButton = app.buttons["omni.action.importText"]
        XCTAssertTrue(importButton.isHittable)
        XCTAssertGreaterThanOrEqual(importButton.frame.height, 44)

        field.tap()
        field.typeText("https://example.com/video")
        XCTAssertTrue(analyze.isEnabled)
        XCTAssertFalse(importButton.exists)
        app.buttons["清空"].tap()
        XCTAssertTrue(importButton.waitForExistence(timeout: 2))
        XCTAssertFalse(analyze.isEnabled)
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

        let tasksTab = waitForTab(app, id: "omni.tab.tasks", title: "任务", timeout: 5)
        XCTAssertTrue(tasksTab.exists)
        tasksTab.tap()
        XCTAssertTrue(app.staticTexts["任务"].waitForExistence(timeout: 5))
        let tasksShot = XCTAttachment(screenshot: app.screenshot())
        tasksShot.name = "iOS-tasks"
        tasksShot.lifetime = .keepAlways
        add(tasksShot)

        let settingsTab = waitForTab(app, id: "omni.tab.settings", title: "设置", timeout: 5)
        XCTAssertTrue(settingsTab.exists)
        settingsTab.tap()
        XCTAssertTrue(app.staticTexts["偏好设置"].waitForExistence(timeout: 5))
        let settingsShot = XCTAttachment(screenshot: app.screenshot())
        settingsShot.name = "iOS-settings"
        settingsShot.lifetime = .keepAlways
        add(settingsShot)

        for title in ["液态玻璃材质", "网络代理", "下载引擎", "账号", "下载与存储", "下载规则", "GIF 工具", "关于"] {
            if !app.staticTexts[title].exists { app.swipeUp() }
            XCTAssertTrue(app.staticTexts[title].waitForExistence(timeout: 3), title)
        }
    }
}
