enum MCPToolTitles {
    // Keep the MCP identifier and model-facing description unchanged.
    private static let titles: [String: (zh: String, en: String, summary: String?)] = [
        "list_browser_runtimes": ("查看可用浏览器", "List available browsers", nil),
        "list_browser_instances": ("查看浏览器身份", "List browser identities", nil),
        "open_browser_instance": ("新建或恢复身份", "Create or restore an identity", nil),
        "focus_browser_instance": ("聚焦浏览器窗口", "Focus a browser window", nil),
        "stop_browser_instance": ("停止浏览器身份", "Stop a browser identity", nil),
        "list_browser_environments": ("查看环境模板", "List environment templates", nil),
        "browser_list_environments": ("查看环境模板", "List environment templates", nil),
        "browser_list_pages": ("查看浏览器标签页", "List browser tabs", nil),
        "browser_list_instances": ("查看浏览器实例", "List browser instances", nil),
        "browser_open": ("打开网页", "Open a web page", nil),
        "browser_observe": ("读取页面内容", "Read page content", nil),
        "browser_probe_toolbar": ("查看工具栏按钮", "Inspect toolbar buttons", nil),
        "browser_fill": ("填写表单", "Fill form fields", nil),
        "browser_type": ("输入文本", "Enter text", nil),
        "browser_click": ("点击页面元素", "Click a page element", nil),
        "browser_focus": ("切换到标签页", "Focus a browser tab", nil),
        "browser_request_files": ("申请文件访问权限", "Request file access", nil),
        "browser_set_files": ("上传文件", "Upload files", nil),
        "browser_wait_handoff": ("等待用户操作", "Wait for user action", nil),
        "browser_request_handoff": ("请求用户接手", "Request user handoff", nil),
        "browser_scroll": ("滚动网页", "Scroll the page", nil),
        "browser_verify_action": ("核对网页操作结果", "Verify a browser action", nil),
        "list_apps": ("查看应用列表", "List applications", "发现当前桌面上的应用和进程。"),
        "list_windows": ("查看窗口列表", "List windows", "列出应用窗口，用 PID 与窗口 ID 确定操作目标。"),
        "get_window_state": ("查看窗口内容", "Inspect a window", "读取指定窗口的控件编号与可选截图。"),
        "get_desktop_state": ("查看桌面状态", "Inspect the desktop", "读取当前桌面的画面与实际捕获能力反馈。"),
        "system_status": ("查看电脑控制状态", "Check desktop control status", "查看当前桌面会话、到期时间和权限状态。"),
        "launch_app": ("启动应用", "Launch an application", "按 Bundle ID 打开本机应用，需要本机允许前台控制。"),
        "activate_window": ("激活窗口", "Activate a window", "激活指定窗口并返回新状态，需要本机允许前台控制。"),
        "click": ("点击控件或位置", "Click a control or position", "通过控件编号或截图坐标点击，并返回新状态。"),
        "type_text": ("在窗口中输入文本", "Type text in a window", "向明确指定的窗口或桌面目标输入文字。"),
        "press_key": ("按下按键或快捷键", "Press a key or shortcut", "向指定目标发送按键与组合键。"),
        "scroll": ("滚动窗口", "Scroll a window", "在指定窗口或桌面坐标滚动。"),
        "check_permissions": ("检查系统权限", "Check system permissions", "读取 macOS 实际报告的系统权限状态。"),
        "end_session": ("暂停电脑控制", "Pause desktop control", "暂停电脑控制。重新开启后可沿用原 MCP 配置。"),
        "list_instances": ("查看已打开的浏览器实例", "List open browser instances", "列出用户在 YTray 中打开的浏览器及其调试端口。"),
        "get_cdp_info": ("查看浏览器调试信息", "Get browser debugging info", "读取浏览器版本、标签页和 CDP WebSocket 地址。"),
        "get_page_content": ("读取当前网页内容", "Read the active page", "读取当前页面的标题、地址、可见文本和可选 HTML。"),
        "evaluate_javascript": ("执行网页脚本", "Run JavaScript on the page", "在当前浏览器页面执行 JavaScript 并返回结果。"),
    ]

    static func summary(_ name: String, fallback: String) -> String {
        titles[name]?.summary ?? fallback
    }

    static func title(_ name: String) -> String { titles[name]?.zh ?? name }

    static func localized(_ tool: [String: Any]) -> [String: Any] {
        guard let name = tool["name"] as? String, let title = titles[name] else { return tool }
        var result = tool
        result["title"] = title.en
        var meta = tool["_meta"] as? [String: Any] ?? [:]
        meta["yaklang.com/titleI18n"] = ["zh": title.zh, "en": title.en]
        result["_meta"] = meta
        return result
    }
}
