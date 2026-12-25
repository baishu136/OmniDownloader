package com.omni.downloader.ui.localization

import java.util.Locale

private val pluginStringCopies = mapOf(
    "核心服务与插件" to listOf("核心服務與插件", "Core Service & Plugins", "コアサービスとプラグイン"),
    "管理跨端 JSON/JS/yt-dlp 插件与可编辑核心规范" to listOf(
        "管理跨端 JSON/JS/yt-dlp 插件與可編輯核心規範",
        "Manage cross-platform JSON/JS/yt-dlp plugins and editable core specs",
        "クロスプラットフォームの JSON/JS/yt-dlp プラグインとコア仕様を管理"
    ),
    "均衡" to listOf("均衡", "Balanced", "バランス"),
    "无法读取所选文件" to listOf("無法讀取所選檔案", "Unable to read the selected file", "選択したファイルを読み込めません"),
    "已安全导入代码插件「%s」（默认禁用，请审核后手动启用授权）" to listOf(
        "已安全匯入程式碼插件「%s」（預設停用，請審核後手動啟用授權）",
        "Code plugin \"%s\" imported safely (disabled by default; review before enabling)",
        "コードプラグイン「%s」を安全にインポートしました（既定で無効、確認後に有効化してください）"
    ),
    "已导入插件：%s" to listOf("已匯入插件：%s", "Plugin imported: %s", "プラグインをインポートしました：%s"),
    "导入失败" to listOf("匯入失敗", "Import failed", "インポートに失敗しました"),
    "就绪" to listOf("就緒", "Ready", "準備完了"),
    "待初始化" to listOf("待初始化", "Pending init", "初期化待ち"),
    "共享平台表 %d 站 · QuickJS %s · 调度档位 %s · 已启用 %d/%d" to listOf(
        "共用平台表 %d 站 · QuickJS %s · 排程檔位 %s · 已啟用 %d/%d",
        "Shared registry: %d sites · QuickJS %s · Tier %s · Enabled %d/%d",
        "共有サイト表 %d 件 · QuickJS %s · スケジュール %s · 有効 %d/%d"
    ),
    "%s · 三层兼容" to listOf("%s · 三層相容", "%s · 3-Tier", "%s · 3層互換"),
    "%s · 声明式" to listOf("%s · 宣告式", "%s · Declarative", "%s · 宣言型"),
    "新建 / 粘贴插件 (.omniplugin.json)" to listOf(
        "新建 / 貼上插件 (.omniplugin.json)",
        "New / Paste Plugin (.omniplugin.json)",
        "新規作成 / 貼り付け (.omniplugin.json)"
    ),
    "新建/粘贴" to listOf("新建/貼上", "New / Paste", "新規/貼付"),
    "导入文件" to listOf("匯入檔案", "Import File", "ファイル読込"),
    "运行诊断" to listOf("執行診斷", "Run Diagnostics", "診断を実行"),
    "热重载" to listOf("熱重載", "Hot Reload", "ホットリロード"),
    "已热重载核心规范与全部插件" to listOf(
        "已熱重載核心規範與全部插件",
        "Reloaded core specs and all plugins",
        "コア仕様と全プラグインを再読み込みしました"
    ),
    "已安装插件（兼容 JSON 声明式 / QuickJS / yt-dlp）" to listOf(
        "已安裝插件（相容 JSON 宣告式 / QuickJS / yt-dlp）",
        "Installed Plugins (JSON Declarative / QuickJS / yt-dlp)",
        "インストール済みプラグイン（JSON 宣言型 / QuickJS / yt-dlp 対応）"
    ),
    "内置可信" to listOf("內建可信", "Built-in Trusted", "内蔵・信頼済み"),
    "官方验证" to listOf("官方驗證", "Official Verified", "公式検証済み"),
    "三方验证" to listOf("三方驗證", "Third-party Verified", "サードパーティ検証済み"),
    "已封禁" to listOf("已封鎖", "Blocked", "ブロック済み"),
    "本地未验证" to listOf("本機未驗證", "Local Unverified", "ローカル未検証"),
    "%s · %s · v%s · 优先级 %d" to listOf(
        "%s · %s · v%s · 優先級 %d",
        "%s · %s · v%s · Priority %d",
        "%s · %s · v%s · 優先度 %d"
    ),
    "权限：%s" to listOf("權限：%s", "Permissions: %s", "権限：%s"),
    "更新插件状态失败" to listOf("更新插件狀態失敗", "Failed to update plugin state", "プラグイン状態の更新に失敗しました"),
    "编辑插件 · %s" to listOf("編輯插件 · %s", "Edit Plugin · %s", "プラグイン編集 · %s"),
    "读取插件配置失败" to listOf("讀取插件設定失敗", "Failed to load plugin config", "プラグイン設定の読み込みに失敗しました"),
    "编辑" to listOf("編輯", "Edit", "編集"),
    "测试" to listOf("測試", "Test", "テスト"),
    "已回滚至 v%s" to listOf("已回滾至 v%s", "Rolled back to v%s", "v%s にロールバックしました"),
    "回滚失败" to listOf("回滾失敗", "Rollback failed", "ロールバックに失敗しました"),
    "回滚" to listOf("回滾", "Rollback", "ロールバック"),
    "已解除封禁" to listOf("已解除封鎖", "Plugin unblocked", "ブロックを解除しました"),
    "已安全封禁该扩展" to listOf("已安全封鎖該擴充", "Extension blocked safely", "拡張機能を安全にブロックしました"),
    "解封" to listOf("解封", "Unblock", "解除"),
    "封禁" to listOf("封鎖", "Block", "ブロック"),
    "已复制可移植 JSON（可导入 Windows / iOS）" to listOf(
        "已複製可攜式 JSON（可匯入 Windows / iOS）",
        "Copied portable JSON (importable on Windows / iOS)",
        "移植可能な JSON をコピーしました（Windows / iOS へインポート可能）"
    ),
    "导出失败" to listOf("匯出失敗", "Export failed", "エクスポートに失敗しました"),
    "复制 JSON" to listOf("複製 JSON", "Copy JSON", "JSON をコピー"),
    "已重置内置插件" to listOf("已重設內建插件", "Built-in plugin reset", "内蔵プラグインをリセットしました"),
    "已删除插件" to listOf("已刪除插件", "Plugin deleted", "プラグインを削除しました"),
    "重置" to listOf("重設", "Reset", "リセット"),
    "删除" to listOf("刪除", "Delete", "削除"),
    "可编辑共享核心规范（JSON 热覆写）" to listOf(
        "可編輯共用核心規範（JSON 熱覆寫）",
        "Editable Shared Core Specs (JSON Hot Override)",
        "編集可能な共有コア仕様（JSON ホット上書き）"
    ),
    "编辑核心规范 · %s" to listOf("編輯核心規範 · %s", "Edit Core Spec · %s", "コア仕様を編集 · %s"),
    "读取规范失败" to listOf("讀取規範失敗", "Failed to load spec", "仕様の読み込みに失敗しました"),
    "已自定义" to listOf("已自訂", "Customized", "カスタム済み"),
    "内置解析器路由开关（保留全部原生与 yt-dlp 能力）" to listOf(
        "內建解析器路由開關（保留全部原生與 yt-dlp 能力）",
        "Built-in Resolver Routing Switches (retains native & yt-dlp)",
        "内蔵リゾルバ切替（ネイティブと yt-dlp 機能を維持）"
    ),
    "更新解析器状态失败" to listOf("更新解析器狀態失敗", "Failed to update resolver state", "リゾルバ状態の更新に失敗しました"),
    "校验通过并已热生效" to listOf("校驗通過並已熱生效", "Validated and applied immediately", "検証に合格し即時反映しました"),
    "校验失败" to listOf("校驗失敗", "Validation failed", "検証に失敗しました"),
    "校验并保存" to listOf("校驗並儲存", "Validate & Save", "検証して保存"),
    "已恢复默认规范" to listOf("已恢復預設規範", "Restored default spec", "既定の仕様に戻しました"),
    "重置失败" to listOf("重設失敗", "Reset failed", "リセットに失敗しました"),
    "恢复默认" to listOf("恢復預設", "Restore Default", "既定に戻す"),
    "关闭" to listOf("關閉", "Close", "閉じる"),
    "OmniCore V2 运行诊断" to listOf("OmniCore V2 執行診斷", "OmniCore V2 Runtime Diagnostics", "OmniCore V2 実行診断"),
    "测试插件 · %s" to listOf("測試插件 · %s", "Test Plugin · %s", "プラグインテスト · %s"),
    "输入测试链接" to listOf("輸入測試連結", "Enter test URL", "テスト URL を入力"),
    "视频解析" to listOf("影片解析", "Video Extraction", "動画解析"),
    "图文解析" to listOf("圖文解析", "Image Extraction", "画像解析"),
    "成功" to listOf("成功", "Success", "成功"),
    "失败" to listOf("失敗", "Failed", "失敗"),
    "执行测试" to listOf("執行測試", "Run Test", "テスト実行"),
)

fun AppStrings.pluginText(zhCn: String, vararg args: Any): String {
    val index = when (this) {
        ZhHantStrings -> 0
        EnStrings -> 1
        JaStrings -> 2
        else -> -1
    }
    val template = if (index >= 0) pluginStringCopies[zhCn]?.get(index) ?: zhCn else zhCn
    return if (args.isEmpty()) template else runCatching { String.format(Locale.US, template, *args) }.getOrDefault(template)
}
