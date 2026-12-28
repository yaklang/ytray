enum MCPToolTitles {
    // Keep the MCP identifier and model-facing description unchanged.
    private static let titles: [String: (zh: String, en: String)] = [
        "browser_list_pages": ("查看浏览器标签页", "List browser tabs"),
        "browser_list_instances": ("查看浏览器实例", "List browser instances"),
        "browser_open": ("打开网页", "Open a web page"),
        "browser_observe": ("读取页面内容", "Read page content"),
        "browser_probe_toolbar": ("查看工具栏按钮", "Inspect toolbar buttons"),
        "browser_fill": ("填写表单", "Fill form fields"),
        "browser_type": ("输入文本", "Enter text"),
        "browser_click": ("点击页面元素", "Click a page element"),
        "browser_focus": ("切换到标签页", "Focus a browser tab"),
        "browser_request_files": ("申请文件访问权限", "Request file access"),
        "browser_set_files": ("上传文件", "Upload files"),
        "browser_wait_handoff": ("等待用户操作", "Wait for user action"),
        "browser_request_handoff": ("请求用户接手", "Request user handoff"),
        "browser_scroll": ("滚动网页", "Scroll the page"),
        "browser_verify_action": ("核对网页操作结果", "Verify a browser action"),
        "list_apps": ("查看应用列表", "List applications"),
        "list_windows": ("查看窗口列表", "List windows"),
        "get_window_state": ("查看窗口内容", "Inspect a window"),
        "get_desktop_state": ("查看桌面状态", "Inspect the desktop"),
        "system_status": ("查看电脑控制状态", "Check desktop control status"),
        "launch_app": ("启动应用", "Launch an application"),
        "activate_window": ("激活窗口", "Activate a window"),
        "click": ("点击控件或位置", "Click a control or position"),
        "type_text": ("在窗口中输入文本", "Type text in a window"),
        "press_key": ("按下按键或快捷键", "Press a key or shortcut"),
        "scroll": ("滚动窗口", "Scroll a window"),
        "check_permissions": ("检查系统权限", "Check system permissions"),
        "end_session": ("暂停电脑控制", "Pause desktop control"),
        "list_instances": ("查看已打开的浏览器实例", "List open browser instances"),
        "get_cdp_info": ("查看浏览器调试信息", "Get browser debugging info"),
        "get_page_content": ("读取当前网页内容", "Read the active page"),
        "evaluate_javascript": ("执行网页脚本", "Run JavaScript on the page"),
    ]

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
