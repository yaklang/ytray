#nullable enable
using Newtonsoft.Json.Linq;

namespace YTray.Core
{
    internal static class McpToolTitles
    {
        internal static (string Chinese, string English, string Category, string Summary) Lookup(string? name) => name switch
        {
            "list_browser_runtimes" => ("查看可用浏览器", "List available browsers", "身份管理", ""),
            "list_browser_instances" => ("查看浏览器身份", "List browser identities", "身份管理", ""),
            "open_browser_instance" => ("新建或恢复身份", "Create or restore an identity", "身份管理", ""),
            "focus_browser_instance" => ("聚焦浏览器窗口", "Focus a browser window", "身份管理", ""),
            "stop_browser_instance" => ("停止浏览器身份", "Stop a browser identity", "身份管理", ""),
            "browser_list_pages" => ("查看浏览器标签页", "List browser tabs", "浏览器控制", ""),
            "browser_list_instances" => ("查看浏览器实例", "List browser instances", "浏览器控制", ""),
            "browser_open" => ("打开网页", "Open a web page", "浏览器控制", ""),
            "browser_observe" => ("读取页面内容", "Read page content", "浏览器控制", ""),
            "browser_probe_toolbar" => ("查看工具栏按钮", "Inspect toolbar buttons", "浏览器控制", ""),
            "browser_fill" => ("填写表单", "Fill form fields", "浏览器控制", ""),
            "browser_type" => ("输入文本", "Enter text", "浏览器控制", ""),
            "browser_click" => ("点击页面元素", "Click a page element", "浏览器控制", ""),
            "browser_list_runtimes" => ("查看可用浏览器", "List available browsers", "浏览器控制", ""),
            "browser_list_environments" => ("查看浏览器环境", "List browser environments", "浏览器控制", ""),
            "browser_focus" => ("切换到标签页", "Focus a browser tab", "浏览器控制", ""),
            "browser_request_files" => ("申请文件访问权限", "Request file access", "浏览器控制", ""),
            "browser_set_files" => ("上传文件", "Upload files", "浏览器控制", ""),
            "browser_observe_selection" => ("查看选中的页面元素", "Inspect the selected element", "浏览器控制", ""),
            "browser_wait_handoff" => ("等待用户操作", "Wait for user action", "浏览器控制", ""),
            "browser_request_handoff" => ("请求用户接手", "Request user handoff", "浏览器控制", ""),
            "browser_scroll" => ("滚动网页", "Scroll the page", "浏览器控制", ""),
            "browser_verify_action" => ("核对网页操作结果", "Verify a browser action", "浏览器控制", ""),
            "list_apps" => ("查看应用列表", "List applications", "窗口与应用", "列出当前登录用户桌面会话中的已安装与运行中应用。"),
            "list_windows" => ("查看窗口列表", "List windows", "窗口与应用", "发现允许访问的桌面窗口，获取后续观察和操作所需的目标引用。"),
            "get_window_state" => ("查看窗口内容", "Inspect a window", "视觉与控件", "默认在后台读取控件和窗口画面。截图失败会返回原因。"),
            "get_desktop_state" => ("查看桌面状态", "Inspect the desktop", "视觉与控件", "截取主显示器当前完整桌面画面。"),
            "system_status" => ("查看电脑控制状态", "Check desktop control status", "会话与诊断", "查看电脑控制总开关、网关连接状态与可用输入能力。"),
            "launch_app" => ("启动应用", "Launch an application", "窗口与应用", "显式选择前台模式后，按应用名称或 EXE 路径启动并返回最新界面。"),
            "open_folder" => ("打开文件夹", "Open a folder", "窗口与应用", "在显式前台模式下打开绝对目录，返回 Windows 受理状态。"),
            "activate_window" => ("激活窗口", "Activate a window", "窗口与应用", "显式选择前台模式后恢复并激活目标窗口。"),
            "click" => ("点击控件或位置", "Click a control or position", "交互输入", "默认调用控件的后台点击能力。实际鼠标点击需要显式前台模式。"),
            "type_text" => ("在窗口中输入文本", "Type text in a window", "交互输入", "默认向可写控件追加文字。键盘输入、替换或提交需要显式前台模式。"),
            "press_key" => ("按下按键或快捷键", "Press a key or shortcut", "交互输入", "在显式前台模式下发送按键或组合键，返回最新界面。"),
            "scroll" => ("滚动窗口", "Scroll a window", "交互输入", "默认操作支持滚动的控件。使用鼠标滚轮需要显式前台模式。"),
            "drag" => ("拖动鼠标", "Drag the pointer", "交互输入", ""),
            "set_window_bounds" => ("调整窗口位置和大小", "Move or resize a window", "交互输入", ""),
            "check_permissions" => ("检查控制环境", "Check permissions", "会话与诊断", "读取当前 Windows 会话完整性级别与后端权限状态，不触发授权弹窗。"),
            "end_session" => ("结束本次操作", "End the session", "会话与诊断", "清理当前任务的观察与输入缓存；电脑控制总开关保持开启。"),
            "ytray_request_get" => ("查询操作结果", "Get request status", "会话与诊断", "使用 request_id 查询本会话已受理请求的结果，避免超时重试造成重复点击。"),
            "ytray_request_cancel" => ("取消请求", "Cancel a request", "会话与诊断", "中断尚未执行完成的异步操作；已投递的输入不会回滚，请重新观察窗口。"),
            "ytray_session_get" => ("读取会话", "Get session", "会话与诊断", "读取本机当前已批准的控制会话状态。"),
            "ytray_session_open" => ("取得控制上下文", "Open session", "会话与诊断", "获取已开启的电脑控制上下文，无需重复授权。"),
            "ytray_session_close" => ("结束本次操作", "Close session", "会话与诊断", "清理本次会话操作上下文，总开关与 MCP 凭据保持有效。"),
            "ytray_capabilities" => ("查询能力", "List capabilities", "会话与诊断", "读取当前会话支持的动作模式与安全限制。"),
            _ => ("", "", "", "")
        };

        internal static string Title(string name)
        {
            var title = Lookup(name).Chinese;
            return title.Length == 0 ? name : title;
        }

        // Keep the MCP identifier and model-facing description unchanged.
        internal static JObject AddTo(JObject tool)
        {
            var (zh, en, _, _) = Lookup(tool.Value<string>("name"));
            if (en.Length == 0) return tool;

            tool["title"] = en;
            var meta = tool["_meta"] as JObject ?? new JObject();
            meta["yaklang.com/titleI18n"] = new JObject { ["zh"] = zh, ["en"] = en };
            tool["_meta"] = meta;
            return tool;
        }
    }
}
