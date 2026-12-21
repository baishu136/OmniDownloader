import XCTest

final class NavigationTests: XCTestCase {
    @MainActor func testDarkLandscapeLayout() {
        let app = XCUIApplication()
        app.launchArguments = ["-AppleLanguages", "(zh-Hans)", "-AppleLocale", "zh_CN", "-omni.language", "zh-CN", "-com.omni.downloader.appearance", "dark"]
        app.launch()
        XCTAssertTrue(app.textFields["omni.video.url"].waitForExistence(timeout: 15))
        XCUIDevice.shared.orientation = .landscapeRight
        let rotated = XCTNSPredicateExpectation(predicate: NSPredicate { _, _ in app.frame.width > app.frame.height }, object: nil)
        XCTAssertEqual(XCTWaiter.wait(for: [rotated], timeout: 10), .completed)
        let settingsTab = app.tabBars.buttons["设置"]
        let homeTab = app.tabBars.buttons["首页"]
        XCTAssertTrue(settingsTab.waitForExistence(timeout: 5))
        settingsTab.tap()
        homeTab.tap()
        XCTAssertTrue(homeTab.isHittable)
        XCTAssertTrue(settingsTab.isHittable)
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

        let homeShot = XCTAttachment(screenshot: app.screenshot())
        homeShot.name = "iOS-home"
        homeShot.lifetime = .keepAlways
        add(homeShot)

        let tabBar = app.tabBars
        tabBar.buttons["设置"].tap()
        XCTAssertTrue(app.navigationBars["偏好设置"].waitForExistence(timeout: 5))
        for title in ["外观与语言", "下载与存储", "下载规则", "GIF 工具", "网络代理", "中转站", "账号", "下载引擎", "关于"] {
            XCTAssertTrue(app.staticTexts[title].waitForExistence(timeout: 3), title)
        }

        // 进入下载规则子页截图
        app.buttons["omni.settings.rules"].tap()
        XCTAssertTrue(app.navigationBars["下载规则"].waitForExistence(timeout: 5))
        let rulesShot = XCTAttachment(screenshot: app.screenshot())
        rulesShot.name = "iOS-rules"
        rulesShot.lifetime = .keepAlways
        add(rulesShot)
        app.navigationBars.buttons.element(boundBy: 0).tap()

        // 进入账号子页截图
        app.buttons["omni.settings.accounts"].tap()
        XCTAssertTrue(app.navigationBars["账号"].waitForExistence(timeout: 5))
        let accountsShot = XCTAttachment(screenshot: app.screenshot())
        accountsShot.name = "iOS-accounts"
        accountsShot.lifetime = .keepAlways
        add(accountsShot)
        app.navigationBars.buttons.element(boundBy: 0).tap()

        tabBar.buttons["批量"].tap()
        XCTAssertTrue(app.textViews["omni.batch.input"].waitForExistence(timeout: 5))

        tabBar.buttons["任务"].tap()
        XCTAssertTrue(app.navigationBars["下载任务"].waitForExistence(timeout: 5))
    }
}
