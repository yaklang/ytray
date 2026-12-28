#nullable enable
using Newtonsoft.Json.Linq;

namespace YTray.Core
{
    internal static class McpToolTitles
    {
        // Keep the MCP identifier and model-facing description unchanged.
        internal static JObject AddTo(JObject tool)
        {
            var name = tool.Value<string>("name");
            var (zh, en) = name switch
            {
                "browser_list_pages" => ("查看浏览器标签页", "List browser tabs"),
                "browser_list_instances" => ("查看浏览器实例", "List browser instances"),
                "browser_open" => ("打开网页", "Open a web page"),
                "browser_observe" => ("读取页面内容", "Read page content"),
                "browser_probe_toolbar" => ("查看工具栏按钮", "Inspect toolbar buttons"),
                "browser_fill" => ("填写表单", "Fill form fields"),
                "browser_type" => ("输入文本", "Enter text"),
                "browser_click" => ("点击页面元素", "Click a page element"),
                "browser_list_runtimes" => ("查看可用浏览器", "List available browsers"),
                "browser_list_environments" => ("查看浏览器环境", "List browser environments"),
                "browser_focus" => ("切换到标签页", "Focus a browser tab"),
                "browser_request_files" => ("申请文件访问权限", "Request file access"),
                "browser_set_files" => ("上传文件", "Upload files"),
                "browser_observe_selection" => ("查看选中的页面元素", "Inspect the selected element"),
                "browser_wait_handoff" => ("等待用户操作", "Wait for user action"),
                "browser_request_handoff" => ("请求用户接手", "Request user handoff"),
                "browser_scroll" => ("滚动网页", "Scroll the page"),
                "browser_verify_action" => ("核对网页操作结果", "Verify a browser action"),
                "list_apps" => ("查看应用列表", "List applications"),
                "list_windows" => ("查看窗口列表", "List windows"),
                "get_window_state" => ("查看窗口内容", "Inspect a window"),
                "get_desktop_state" => ("查看桌面状态", "Inspect the desktop"),
                "system_status" => ("查看电脑控制状态", "Check desktop control status"),
                "launch_app" => ("启动应用", "Launch an application"),
                "open_folder" => ("打开文件夹", "Open a folder"),
                "activate_window" => ("激活窗口", "Activate a window"),
                "click" => ("点击控件或位置", "Click a control or position"),
                "type_text" => ("在窗口中输入文本", "Type text in a window"),
                "press_key" => ("按下按键或快捷键", "Press a key or shortcut"),
                "scroll" => ("滚动窗口", "Scroll a window"),
                "drag" => ("拖动鼠标", "Drag the pointer"),
                "set_window_bounds" => ("调整窗口位置和大小", "Move or resize a window"),
                _ => ("", "")
            };
            if (en.Length == 0) return tool;

            tool["title"] = en;
            var meta = tool["_meta"] as JObject ?? new JObject();
            meta["yaklang.com/titleI18n"] = new JObject { ["zh"] = zh, ["en"] = en };
            tool["_meta"] = meta;
            return tool;
        }
    }
}
