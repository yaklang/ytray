# YTray 重设计代码审计与清理清单

- **审计日期**：2026-12-29
- **覆盖范围**：
  - Windows：`windows/src`、`windows/tests`
  - macOS：`darwin/Sources`、`darwin/Tests`
  - 设计原型：`ytray-design-concepts/resource-automation-redesign-v1/index.html`
- **基准状态**：66 个已跟踪文件修改 + 19 个新增文件（净增约 1 万行），6 个目标页面（网络与代理、插件、环境模板、MCP 接入、电脑控制、活动）骨架已落地，但存在明确的功能性 Bug、死代码、过渡设计和打补丁式写法。

## 执行约定（供 GPT / Codex 遵守）

1. **按优先级逐项推进**：严格按 `P0 → P1 → P2 → P3 → P4` 顺序执行，每次只处理一个条目（或明确紧耦合的极小批次）。每完成一项后，将对应的 `- [ ]` 改为 `- [x]`，并在条目末尾用一句话记录修改摘要与改动文件。
2. **每项必验**：每个条目完成后必须运行对应平台的编译与测试，不得攒到最后一次性验证。
   - Windows：在 `windows/` 下运行 `dotnet build` 与 `dotnet test`（按实际解决方案/测试项目命令执行）。
   - macOS：在 `darwin/` 下保持 Swift 编译与单测同步（如当前环境在 Windows 无法执行 `swift test`，需明确标注“待 macOS 环境编译/验证”，且严禁引入语法或类型不一致）。
3. **禁止继续打 Patch**：
   - 禁止靠匹配中文 UI 文案驱动业务逻辑、分类、图标或样式。
   - 禁止为未发布草稿保留幽灵兼容迁移代码。
   - 禁止用假数据、空闭包或固定文案充当检查项/功能实现。
   - 禁止使用静默 `try?`、`try!` 或无反馈的 `async void` 吞掉错误。
   - 修改涉及跨端模型（活动、代理、模板、MCP 工具标题）时，尽量保持 Windows 与 macOS 语义一致。

---

## 总览进度

31 项均已按序修改并通过对应平台的编译与单测。涉及 macOS 的 14 项先在 Windows 做语法检查，再由 PR #71 的 GitHub Actions 在 macOS 15 和 26 上补验。

- `79787ed` 的 [Windows CI](https://github.com/yaklang/ytray/actions/runs/52670046962) 在 amd64 和 386 各通过 317 项、跳过 21 项、失败 0 项。
- 同一提交的 [macOS CI](https://github.com/yaklang/ytray/actions/runs/52670047044) 在两个系统上均通过 `swift build --configuration release` 和 `swift test`，各通过 212 项、跳过 18 项、失败 0 项。这里仅统计编译与单测，截图、界面交互和打包结果见 [PR #71 的检查](https://github.com/yaklang/ytray/pull/71/checks)。

- **P0 — 功能性 Bug 与高危缺陷**：13 项，全部通过
- **P1 — 彻底清理死代码与历史残留**：7 项，全部通过
- **P2 — 补齐结构化数据模型，消灭“中文字符串驱动逻辑”**：4 项，全部通过
- **P3 — 收口过渡设计与架构重构**：4 项，全部通过
- **P4 — UI 还原度补齐、体验优化与测试加固**：3 项，全部通过

---

## P0 — 功能性 Bug 与高危缺陷（立即修复）

- [x] **P0-01｜Windows `McpPage` 活跃会话对应身份被删时崩溃**
  - **位置**：`windows/src/Views/Pages/McpPage.xaml.cs:59`
  - **问题**：`RefreshSessions()` 使用 `_store.Instances.First(i => i.Id == latest.InstanceId)`。若最近 1 分钟有过 MCP 浏览器操作的身份被移除或清理，直接抛出 `InvalidOperationException` 导致页面崩溃。
  - **修复要求**：改用 `FirstOrDefault`；身份不存在时过滤该会话或安全回退显示（如“已移除的身份”且禁用跳转）。
  - **验收**：删除仍有近期 MCP 活动的身份后打开/刷新 `McpPage` 不崩溃，并补充对应回归测试。
  - **实施记录**：`windows/src/Views/Pages/McpPage.xaml.cs` 跳过已删除身份并保护轨迹跳转，`windows/tests/WorkspaceVerification.cs` 覆盖旧快照刷新及重新打开页面，Windows 编译通过，测试 253 通过、21 跳过、0 失败。

- [x] **P0-02｜Windows `PluginsPage` 开关联动失效、报错插件未禁用 & UI 线程同步读盘**
  - **位置**：`windows/src/Views/Pages/PluginsPage.xaml.cs:37-46, 200-209`；`windows/src/Views/Pages/PluginsPage.xaml:95-96, 126-132`
  - **问题**：
    1. `Change()` 中开启 `PinToToolbar = true` 不会自动开启 `Enabled = true`，关闭 `Enabled = false` 也不会取消固定；用户可给未启用插件打开“固定”，但工具栏预览（过滤 `Enabled && PinToToolbar == true`）不显示。
    2. `row.Error` 非空（如缺少 `manifest.json`）时，默认加载与固定开关仍可点击。
    3. `PluginRow` 构造函数在 `Refresh()` 期间于 UI 线程同步执行 `File.ReadAllText(Path.Combine(plugin.Path, "manifest.json"))`。
  - **修复要求**：强制维护 `PinToToolbar => Enabled` 不变量；`Error` 非空时禁用切换与固定开关；将 `manifest.json` 读取移出 UI 线程（先做最小异步缓存，P2-03 再统一收口到 Core）。
  - **验收**：切换“固定”自动联动“默认加载”；关闭“默认加载”自动取消“固定”；错误插件不可操作；大目录或慢盘下切换插件页不阻塞 UI。
  - **实施记录**：`windows/src/Models/Models.cs`、`windows/src/Views/Pages/PluginsPage.xaml(.cs)` 实现固定与启用联动、异常行禁用和后台缓存，`windows/tests/WorkspaceVerification.cs` 验证详情开关与预览，Windows 编译通过，图标超时用例单测及全量重跑通过（253 通过、21 跳过）。
  - **#70 回归验证**：`windows/src/Core/InstanceStore.Plugins.cs` 保留原插件对象，`windows/src/Views/Pages/PluginsPage.xaml(.cs)` 复用行控件并增量同步列表与工具栏预览，`windows/tests/PluginListTests.cs` 新增 7 个用例覆盖列表、网格、筛选、撤销和重新导入，Windows Release x64、x86 各通过 327 项、跳过 21 项、失败 0 项。

- [x] **P0-03｜Windows `ProxyConnectivityChecker` Keep-Alive 挂死、chunked 解析缺陷 & `Equals`/`GetHashCode` 失配**
  - **位置**：`windows/src/Core/ProxyConnectivityChecker.cs:17-59, 80-81, 154, 175-186, 206-258`
  - **问题**：
    1. `ExchangeAsync`（`readBody: true`，供 `CheckExitAsync` 使用）读取到固定 64KB 缓冲直到 EOF，**完全忽略 `Content-Length` 与 chunked 结束符 `0\r\n\r\n`**。服务端或代理忽略 `Connection: close` 时会挂死满 10s 并报错“出口查询超时”。
    2. `ExchangeAsync`（`readBody: false`）丢弃同一 TCP 包里 `\r\n\r\n` 之后的字节。
    3. `ParseExit` 用 `line.Replace(" ", "").Equals("Transfer-Encoding:chunked", ...)` 判断 chunked，遇到 tab 或 `gzip, chunked` 失效，且未校验 chunk CRLF 边界。
    4. `TargetMilliseconds` 未在 `secure.AuthenticateAsClientAsync` 后重置计时，混入了目标 TLS 握手耗时。
    5. `ProxyCheckResult.Equals` 忽略新增的 7 个字段；`ProxyCheckDetail.Equals` 只比较 `Target`；`ProxyCheckReport.GetHashCode` 返回 `Details.Count`。
    6. 代理 TLS（line 154）直接传 `proxy.Host`，未像目标地址（line 180）那样标准化 IDN / 方括号 IPv6。
    7. `NormalizeTarget`（lines 80-81）对非法 scheme 抛 `YTrayException(YTrayError.InvalidURL)`，对空 host / `UserInfo` 却抛裸 `InvalidOperationException`。
  - **修复要求**：按 HTTP/1.1 规范实现 `Content-Length` 与 chunked 终止读取；修正 `Transfer-Encoding` 解析与分块校验；分离目标 TLS 与目标 HTTP 计时；补齐 `Equals`/`GetHashCode`；标准化代理 TLS 主机名；统一 `NormalizeTarget` 异常类型。
  - **验收**：对不主动关闭连接的 Keep-Alive 模拟服务端执行真实 `CheckExitAsync` 可立即返回；`ProxyDiagnosticTests` 通过并覆盖上述边界。
  - **实施记录**：`windows/src/Core/{ProxyConnectivityChecker,ProbeHttpResponse}.cs` 按 HTTP 边界读取并拆分计时、规范化主机和错误、补齐相等性，`windows/tests/ProxyDiagnosticTests.cs` 增加真实 Keep-Alive 等回归，Windows 编译通过，267 通过、21 跳过。

- [x] **P0-04｜Windows `InstanceStore.RecordBrowserActivity` 事件发布顺序 Bug & `Models.cs` `[JsonProperty]` 错位**
  - **位置**：`windows/src/Core/InstanceStore.cs:114-124`；`windows/src/Models/Models.cs:483-489`
  - **问题**：
    1. `RecordBrowserActivity` 先调用 `RecordActivity`（内部执行 `Activities.Insert(0, entry)` 并同步触发 `CollectionChanged`），随后才给 `entry.ClientId`、`entry.ClientName`、`entry.Step` 赋值。任何同步监听器都会读到半初始化对象。
    2. diff 在 `Models.cs:483-489` 插入 `Tags` 与 `Next*` 时，误将原本修饰 `PluginIDs` 的 `[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]` 抢到了 `Tags` 上，导致 `PluginIDs` 和 `NextProxyId`/`NextPluginIDs`/`NextFlags` 缺失该特性（仅因全局设置暂未暴露）。
  - **修复要求**：先完整构造并赋值 `IdentityActivity` 字段后再插入 `Activities`；恢复 `[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]` 到 `PluginIDs` 并按需显式标注 `Tags` 与 `Next*`。
  - **验收**：同步 `CollectionChanged` 订阅方能直接读到完整的 `ClientId`/`ClientName`/`Step`；直接 `JsonConvert.SerializeObject(instance)` 正确忽略 null 字段。
  - **实施记录**：`windows/src/Core/InstanceStore.cs` 在发布活动前填齐会话信息，`windows/src/Models/Models.cs` 显式忽略可空字段，新增 `windows/tests/ActivityTests.cs`，Windows 编译通过，269 通过、21 跳过。

- [x] **P0-05｜Windows `BrowserEnvironmentPage` 副本创建破坏选中态、静默丢弃修改 & Core 缺候选池校验**
  - **位置**：`windows/src/Views/Pages/BrowserEnvironmentPage.xaml.cs:299-327, 433-441`；`windows/src/Core/BrowserEnvironmentSettings.cs:54-75`
  - **问题**：
    1. `Duplicate_Click` 在调用 `Save_Click` 校验**之前**就修改了 `_draftId`、`_creating = true`、`Templates.SelectedItem = null`、`NameBox.Text += " 副本"`、`DeleteButton.IsEnabled = false`。一旦校验失败，原选中项丢失，页面滞留在脏草稿上。
    2. `LoadTemplate()` 未设置 `_refreshingChoices = true`，加载期间反复触发 `DraftChanged()`，靠最后覆盖 `SaveStatus.Text` 掩盖。
    3. 切换模板或点击“新建模板”会静默丢弃未保存修改，且 `Save` 按钮始终可点。
    4. `BrowserEnvironmentSettings.Validate()` 完全未校验随机模式的 `RegionCandidates` / `WindowCandidates`，校验仅写在 XAML code-behind；程序化保存空池后会在启动 `Randomized()` 时崩溃。
  - **修复要求**：`Duplicate_Click` 先校验通过再生成副本并切换选中；`LoadTemplate` 期间抑制脏事件；切换/新建前如存在未保存修改弹出确认提示；在 `BrowserEnvironmentSettings.Validate()` 中补全随机候选池非空与合法性校验。
  - **验收**：校验失败时点“另存为副本”不丢失当前选中模板；直接调用 `Validate()` 能拦截空候选池或非法条目。
  - **实施记录**：`windows/src/Views/Pages/BrowserEnvironmentPage.xaml(.cs)` 延后副本切换并保护未保存修改，`windows/src/Core/BrowserEnvironmentSettings.cs` 校验随机池，`windows/tests/{BrowserEnvironmentTests,WorkspaceVerification}.cs` 补回归，Windows 编译通过，270 通过、21 跳过。

- [x] **P0-06｜Windows `McpConfiguration.ForClient` 脱敏误伤所有 Header & TOML 静默丢弃 Header**
  - **位置**：`windows/src/Core/McpConfiguration.cs:25-46`
  - **问题**：
    1. line 34 无差别遍历 `headers.Properties()` 并把**所有** Header 值覆盖为 `"Bearer ••••••••"`，即使不是 `Authorization` 或非 Bearer 鉴权。
    2. lines 37-41 手搓 TOML 拼接，`[mcp_servers.{entry.Name}]` 未转义特殊字符，且静默丢弃除 `Authorization` 外的全部 Header。
  - **修复要求**：仅对敏感鉴权 Header（如 `Authorization` / `*Token*` / `*Key*`）脱敏并尽量保留 scheme（如 `Bearer`）；TOML 输出正确转义节名/键名并序列化全部 HTTP headers。
  - **验收**：含自定义 Header 和特殊字符服务名的配置经 `ForClient`（含 preview 与 TOML 模式）输出正确无丢字段。
  - **实施记录**：`windows/src/Core/McpConfiguration.cs` 按敏感头名称脱敏、保留认证方式并完整转义导出 TOML，`windows/tests/McpConfigurationTests.cs` 覆盖特殊字符与自定义头，Windows 编译通过，271 通过、21 跳过。

- [x] **P0-07｜Windows `ThemeManager` 主按钮 Hover/Pressed 主题断线 & 启动前异常弹窗缺主题**
  - **位置**：`windows/src/App.xaml:53-56, 226-233`；`windows/src/Core/ThemeManager.cs:170-173`；`windows/src/App.xaml.cs:49`
  - **问题**：
    1. `ThemeManager` 在浅/深色切换时更新 `AccentHoverBrush` 与 `AccentPressedBrush`，但 `YTrayPrimaryButton` 触发器仍绑定未纳入 `ThemeManager` 调色板的 `BrandOrangeHoverBrush` / `BrandOrangePressedBrush`（浅色模式下悬停从 `#C2410C` 突然跳成亮橙 `#FF8236`）。
    2. `App.xaml.cs:49` 的 `WorkspaceDialog.Alert(...)` 在 `ThemeManager.Initialize(...)`（line 172）之前执行，只能显示写死的浅色背景。
  - **修复要求**：`YTrayPrimaryButton` 触发器改用 `AccentHoverBrush` / `AccentPressedBrush`；梳理并确保 `BrandOrange*`、`Success*`、`Danger*` 等状态色均受主题管理；在早期异常弹窗前完成最小主题初始化或安全回退。
  - **验收**：浅色与深色模式下主按钮正常/悬停/按下过渡一致，无突兀跳色。
  - **实施记录**：`windows/src/App.xaml`、`App.xaml.cs`、`Core/ThemeManager.cs` 统一主按钮和状态色并为早期异常应用系统主题，`windows/tests/AppearanceTests.cs` 验证真实主按钮和动态色板，Windows 编译通过，271 通过、21 跳过。

- [x] **P0-08｜Windows `ManagerView` 快捷键越界 & `SystemControlSettingsWindow` 无限递归弹窗**
  - **位置**：`windows/src/Views/ManagerView.xaml.cs:588-590`；`windows/src/Views/Pages/McpPage.xaml.cs:222-230`；`windows/src/Views/Pages/SystemControlPage.xaml.cs:92-97`
  - **问题**：
    1. `Ctrl+1..9` 直接 `.Where(...).ElementAt(e.Key - Key.D1)`，当侧栏项数量少于按键序号时抛出 `ArgumentOutOfRangeException`。
    2. 在独立 `SystemControlSettingsWindow` 内，点 `MCP 接入` 会再 `new SystemControlSettingsWindow(_store, mcp: true)`，在后者点 `设置` 又会再 `new SystemControlSettingsWindow(_store)`，可无限递归打开新窗；且 `SystemControlPage.Close_Click`（line 92）只调用 `(Window.GetWindow(this) as ManagerView)?.CloseSheet()`，关不掉独立窗。
  - **修复要求**：快捷键增加索引边界判断；禁止独立设置窗相互递归创建新窗（先做去重/关闭，P3-01 再彻底收敛回主窗）。
  - **验收**：按 `Ctrl+9` 不崩溃；从独立窗反复跳转不再叠加新窗口，关闭按钮生效。
  - **实施记录**：`windows/src/Views/{ManagerView.xaml.cs,WidgetView.xaml.cs,SystemControlSettingsWindow.cs,Pages/McpPage.xaml.cs,Pages/SystemControlPage.xaml.cs}` 增加快捷键边界并复用独立窗，`windows/tests/WorkspaceVerification.cs` 覆盖往返与关闭，Windows 编译通过，271 通过、21 跳过。

- [x] **P0-09｜macOS 托盘与主窗 MCP 配置 `"ytray"` Key 冲突 & 序列化/反序列化往返**
  - **位置**：`darwin/Sources/YTray/YTrayMCPService.swift:127-146`；`darwin/Sources/YTray/MCPClientConfig.swift:10-17, 30, 38`
  - **问题**：
    1. 托盘挂件打开的旧 `MCPConfigurationView` 调用 `configurationJSON`，把**浏览器控制** MCP 导出为 key `"ytray"`；而主窗 `MCPPage` 的 `runningServices(computer:)` 把**身份管理**占用为 `"ytray"`、将浏览器控制改名为 `"ytray-browser"`。同一台机器从托盘与主窗复制的配置会互相覆盖。
    2. `runningServices` 先用 `try! JSONSerialization.data` 序列化为 JSON 字符串，再传给 `MCPClientConfig.service(_:from:)` 反序列化拆出 url/token 重新组装。
    3. `MCPClientConfig.swift:30` 用 `try? encoder.encode(value)` 失败时生成非法 TOML；line 38 序列化失败时静默返回空串。
  - **修复要求**：全端统一 `mcpServers` 服务 Key 命名（身份管理、浏览器控制、电脑控制各自唯一且与 Windows 对齐）；直接由 `endpoint` 与 `token` 构造 `MCPClientConfig.Service`；移除 `try!` 与吞错 `try?`，显式处理/返回错误。
  - **验收**：托盘入口与主窗复制出的 JSON/TOML 配置 Key 完全一致，且无 `try!` 与静默空配置。
  - **实施记录**：`darwin/Sources/YTray/{MCPClientConfig,YTrayMCPService,SystemControlController,NativeControlServer,MCPConfigurationView,ManagerViews,WorkspaceActions,SystemControlViews,SystemControlSmoke}.swift` 统一服务键、直接构造服务并向调用方传递导出错误，更新 `darwin/Tests/YTrayTests/{BrowserLauncherTests,MCPGatewayTests,SystemControlTests}.swift`，macOS 15 和 26 编译与单测通过。

- [x] **P0-10｜macOS `MCPPage`/`SystemControlPage` 电脑控制关闭时工具数错误（仅 2 个）& 端口配置入口丢失**
  - **位置**：`darwin/Sources/YTray/ManagerViews.swift:762, 811`；`darwin/Sources/YTray/SystemControlViews.swift:395`；`darwin/Sources/YTray/SystemControlController.swift:32, 381-387`；`darwin/Sources/YTray/MCPConfigurationView.swift:133-139`
  - **问题**：
    1. 电脑控制未启动时 `tools` 为 `[]`，导致 `computer.mcpToolDefinitions` 只剩 2 个工具（`system_status`、`end_session`）而非全部 13 个桌面工具（旧 `MCPConfigurationView` 做了兜底，新页漏了）。
    2. 新 `MCPPage` 丢失了查看/修改 `mcp.draftPort` / `mcp.applyPort()` 的端口配置入口，只剩旧弹窗里有。
  - **修复要求**：将完整桌面工具静态目录/描述与运行时动态列表解耦合并，确保关闭状态下工具数与清单仍完整正确；在 `MCPPage` 补回端口查看与编辑入口。
  - **验收**：电脑控制关闭时 `MCPPage` 与 `SystemControlPage` 均显示完整工具清单与正确计数；可在新页修改并应用 MCP 端口。
  - **实施记录**：`darwin/Sources/YTray/{SystemControlController,MCPConfigurationView,ManagerViews,SystemControlViews}.swift` 区分完整工具目录和后端实际可用工具并恢复端口编辑，`darwin/Tests/YTrayTests/SystemControlTests.swift` 覆盖停用时的 13 项工具，macOS 15 和 26 编译与单测通过。

- [x] **P0-11｜macOS `IdentityActivity` 持久化漏字段、本地诊断误标 MCP & 导出丢字段**
  - **位置**：`darwin/Sources/YTray/Models.swift:566`；`darwin/Sources/YTray/LibraryViews.swift:539, 622`
  - **问题**：
    1. `IdentityActivity.CodingKeys` 遗漏 `clientID`、`clientName`、`step`，应用重启后 MCP 会话归属与步骤数全丢。
    2. `LibraryViews.swift:539` 将 `SystemControlPage` 发起的本地诊断硬编码记为 `source: "MCP", client: "MCP"`。
    3. `LibraryViews.swift:622` 导出的 JSON 丢弃了 `detail`、`client`、`category`、`failed`。
  - **修复要求**：补齐 `CodingKeys` 持久化字段；修正本地诊断事件来源为本地/系统；导出 JSON 完整保留所有活动字段。
  - **验收**：重启应用后活动页仍保留 MCP 客户端与步骤信息；本地诊断不再归入 MCP 筛选；导出 JSON 字段齐全。
  - **实施记录**：`darwin/Sources/YTray/{Models,DesktopOperationFeedback,SystemControlController,MCPToolTitles,LibraryViews}.swift` 持久化客户端与步骤、区分本地诊断和 MCP 并导出完整字段，更新 `darwin/Tests/YTrayTests/{BrowserLauncherTests,SystemControlTests}.swift`，macOS 15 和 26 编译与单测通过。

- [x] **P0-12｜macOS `ProxyConnectivityChecker` 双重连接计时失真、`UInt16` 越界崩溃 & 过时提示文案**
  - **位置**：`darwin/Sources/YTray/ProxyConnectivityChecker.swift:94-119, 196, 267`
  - **问题**：
    1. `checkDefaultTargets` 对每个目标先用 `NWConnection` 手动 `CONNECT`，然后丢弃连接再新建 `URLSession` 发 `HEAD`，导致 `targetMS` 重复计入一次完整的 TCP+TLS+CONNECT 握手。
    2. line 196 使用 `UInt16(endpoint.port)`，端口越界会直接触发运行时 trap（line 142 才安全使用了 `UInt16(exactly:)`）。
    3. line 267 仍返回 `"代理需要认证 · 请展开高级设置"`，而新 `NetworkPage` 已无“高级设置”。
  - **修复要求**：复用连接或拆分真实阶段耗时避免双重握手计入；统一使用 `UInt16(exactly:)` 并返回校验错误；更新提示文案为当前页面实际控件名称。
  - **验收**：非法端口不崩溃；单次目标检测不再重复建立代理连接；认证错误提示准确。
  - **实施记录**：`darwin/Sources/YTray/ProxyConnectivityChecker.swift` 在同一连接上分阶段计时、检查端口并更新认证提示，`darwin/Tests/YTrayTests/BrowserLauncherTests.swift` 新增单连接及端口越界用例，macOS 15 和 26 编译与单测通过。

- [x] **P0-13｜macOS `NetworkPage` 检测结果切页丢失且不同步 Store & `IdentityWorkspace` 仅去 `http://`**
  - **位置**：`darwin/Sources/YTray/LibraryViews.swift:44, 90-92`；`darwin/Sources/YTray/IdentityWorkspace.swift:427, 444`
  - **问题**：
    1. `NetworkPage` 的 `reports` 是局部 `@State`，切页即丢；它监听 `store.proxyCheckReport` 却从不回写，导致 `IdentityDetail.networkPath` 看不到在 `NetworkPage` 测出的延迟。
    2. `IdentityWorkspace.swift:444` 只执行 `replacingOccurrences(of: "http://", with: "")`，`https://` 代理前缀未被剥离。
  - **修复要求**：将各代理预设的检测报告缓存上移到 `InstanceStore` 并同步更新 `proxyCheckReport`；统一复用 URL 解析/格式化工具处理 `http://` 与 `https://`。
  - **验收**：在 `NetworkPage` 检测后切走再回来结果仍在，且身份详情页可显示对应延迟；`https://` 代理展示无残留前缀。
  - **实施记录**：`darwin/Sources/YTray/{InstanceStore,LibraryViews,IdentityWorkspace,Models}.swift` 按代理预设共享检测结果、校验凭据和目标并统一格式化地址，`darwin/Tests/YTrayTests/BrowserLauncherTests.swift` 验证缓存失效及 IPv6 展示，macOS 15 和 26 编译与单测通过。

---

## P1 — 彻底清理死代码与历史残留

- [x] **P1-01｜删除 Windows 已淘汰整页与遗留策略**
  - **位置**：
    - `windows/src/Views/Pages/QuickLaunchPage.xaml` / `.xaml.cs`（812 行，零调用，diff 中还机械改过 `WorkspaceDialog.Alert`）
    - `windows/src/Views/Pages/StartupPage.xaml` / `.xaml.cs`（132 行，零调用，diff 中还机械改过弹窗）
    - `windows/src/Core/RuntimeSelectionPolicy.cs`（仅死页面 `QuickLaunchPage` 与旧单测引用）
    - `windows/tests/BrowserLauncherTests.cs:333-340`（对该废弃策略的旧测试）
    - 空目录：`windows/src/ViewModels/`、`windows/src/Views/Controls/`
    - `windows/src/App.xaml.cs:184, 189`（仍提示用户在不存在的“开机启动”页面管理）
    - `windows/src/Views/ManagerView.xaml.cs:356`（遗留 `"startup"` 路由重定向）
  - **修复要求**：删除上述死文件/目录与旧测试，更新首次启动提示文案指向“设置 → 通用”或侧栏开关，移除 `"startup"` 废弃路由。
  - **验收**：全仓库零引用残留，Windows 编译和测试全绿。
  - **实施记录**：移除 `windows/src/Views/Pages/{QuickLaunchPage,StartupPage}.xaml(.cs)`、`Core/RuntimeSelectionPolicy.cs` 和两个空目录，更新 `App.xaml.cs`、`Views/ManagerView.xaml.cs`、`windows/tests/BrowserLauncherTests.cs`，Windows 编译通过，图标超时用例首次失败后全量重跑 270 通过、21 跳过。

- [x] **P1-02｜移除 Windows 已架空的 `HandyControl` 依赖与兼容别名**
  - **位置**：`windows/src/YTray.csproj:26`；`windows/src/App.xaml:4, 8-9, 83-89`；`windows/src/App.xaml.cs:215`
  - **问题**：全项目 `hc:` 引用为 0，6 个兼容别名（`PrimaryBrush`、`PrimaryBrushDark`、`PrimaryBrushLight`、`PrimaryTextBrush`、`SecondaryTextBrush`、`ThirdTextBrush`）引用全为 0，但 `HandyControl 3.5.1` 仍被 Costura.Fody 打进 `YTray.exe` 并合并两份无用字典。
  - **修复要求**：移除 `PackageReference`、`xmlns:hc`、两行 HandyControl `MergedDictionaries`、6 个零引用别名及 `App.xaml.cs:215` 过时注释。
  - **验收**：`dotnet build` 与 `dotnet test` 通过，产物不再携带 `HandyControl.dll`，主要窗口样式无退化。
  - **实施记录**：`windows/src/{YTray.csproj,App.xaml,App.xaml.cs}` 移除 HandyControl 和 6 个别名，更新 `windows/{README,THIRD-PARTY-NOTICES}.md`，产物资源和程序集引用均无 HandyControl，Windows 编译通过，270 通过、21 跳过。

- [x] **P1-03｜清理 Windows 死 XAML 资源、合并重复开关模板并收口双套 Widget 色板**
  - **位置**：
    - `windows/src/App.xaml`：零引用资源 `OverlayColor` (L32)、`YTraySurfaceListBox` (L122-136)、`YTrayDangerIconButton` (L382-384)、`PageEyebrow` (L906-909)；删完死页后同步移除 `PageTitle` (L895-899)、`PageSubtitle` (L900-903)、`TableHeaderText` (L916-921)、`TableCellText` (L922-926)。
    - `windows/src/Views/ManagerView.xaml:213`：`LogsIconGeometry` 零引用。
    - `windows/src/App.xaml:550-611` vs `797-853`：`YTrayToggleSwitch` 与 `YTraySwitchBox` 两套几乎相同的开关模板重复定义。
    - `windows/src/Core/ThemeManager.cs:146-166, 194-209, 238-249, 279-290` vs `windows/src/Views/WidgetView.xaml.cs:295-327`：`ThemeManager` 维护的 `Floating*Color` 与 `WidgetSurfaceBrush` 渐变被 `WidgetView.ApplyWidgetPalette` 硬编码 23 色全量覆盖。
  - **修复要求**：删除所有零引用资源；将 `SettingsPage.xaml:237-292` 统一到同一套开关控件样式后删掉多余模板；把 Widget 色板收口到单一来源（`ThemeManager`），移除 `WidgetView` 里的硬编码重复调色板。
  - **验收**：无缺失资源运行时异常；深/浅色切换下主窗与悬浮挂件均正常同步。
  - **实施记录**：清理 `windows/src/{App.xaml,Views/ManagerView.xaml}` 资源，`Views/Pages/SettingsPage.xaml` 统一开关，`Core/ThemeManager.cs` 接管 `Views/WidgetView.xaml.cs` 色板并修正冻结画刷，`windows/tests/WidgetLayoutVerification.cs` 验证渐变，Windows 编译通过，全量重跑 270 通过、21 跳过。

- [x] **P1-04｜清理 Windows `Core/` & `Models/` 僵尸成员与幻觉工具名**
  - **位置**：
    - `windows/src/Core/InstanceStore.cs:341-342`（`ManagedRuntimes`、`LocalBrowserRuntimes`）、`1732-1764`（9 个零调用 `UpdatePresetProxy*` 与 `SyncPresetProxyServer`）。
    - `windows/src/Models/Models.cs:53-58`（`BrowserKindExtensions.Glyph`）、`263-271`（`LaunchModeExtensions.Title`）、`546-557`（`MirrorVersion.PlatformLabel`）。
    - `windows/src/Core/BrowserInstancePresentation.cs:39-40, 63, 73, 95, 99, 103-109, 120-122`（`RuntimeSourceTitle`、`PluginCount`、`CaptureButtonText`、`HasThumbnailArtifact`、`IsThumbnailLoading`、`PreviewMessage`，及非 `listOnly` 构造中的多余同步 `new FileInfo(path).Length`；同步确认 `NetworkMode` 仅剩旧测试断言时一并处理）。
    - `windows/src/Core/BrowserUse/BrowserUseServer.cs:554`：`switch` 中写了根本不存在的 `"browser_navigate"` 与 `"browser_press"`，而真实工具（`browser_focus`、`browser_request_files`、`browser_verify_action`、`browser_probe_toolbar`、`browser_observe_selection`、`browser_request_handoff`、`browser_wait_handoff`）落入 `_ => "页面操作"`。
  - **修复要求**：删除全部零引用成员与冗余磁盘探测；删除幻觉工具名，补齐真实工具映射（并在 P2-02 统一进 `McpToolTitles`）。
  - **验收**：编译与测试通过，无死代码警告或幻觉工具分支。
  - **实施记录**：`windows/src/Core/{InstanceStore,BrowserInstancePresentation,McpToolTitles,BrowserUse/BrowserUseServer}.cs`、`Models/Models.cs` 删除死成员和重复文件探测并按真实工具名查表，`windows/tests/BrowserLauncherTests.cs` 改测网络属性，Windows 编译通过，270 通过、21 跳过。

- [x] **P1-05｜删除 macOS 为未提交草稿写的幽灵 `legacyPool` 兼容迁移代码**
  - **位置**：`darwin/Sources/YTray/Models.swift:468-475, 484-503, 524`；`darwin/Sources/YTray/TemplateEditor.swift:5, 62, 209-222, 272-296, 326`；`darwin/Tests/YTrayTests/BrowserEnvironmentTests.swift:31-43`
  - **问题**：`HEAD` 中从未存在 `IdentityTemplate`，`legacyPool` 兼容迁移 UI 与单测只是为本轮未提交的早期草稿做向后兼容。
  - **修复要求**：彻底删除 `legacyPool` 字段、旧格式分支、提示 UI 及对应伪迁移测试。
  - **验收**：`TemplateEditor` 与 `Models.swift` 只保留当前正式的地区+尺寸配对模型。
  - **实施记录**：`darwin/Sources/YTray/{Models,TemplateEditor}.swift` 移除独立语言和窗口草稿字段、分支与迁移提示，`darwin/Tests/YTrayTests/{BrowserEnvironmentTests,BrowserLauncherTests}.swift` 删除伪迁移测试并使用正式配对模型，macOS 15 和 26 编译与单测通过。

- [x] **P1-06｜清理 macOS 僵尸符号与过时引用**
  - **位置**：
    - `darwin/Sources/YTray/IdentityWorkspace.swift:300`：永久禁用的空按钮 `Button("接管") {}.disabled(true)`。
    - `darwin/Sources/YTray/Views.swift:1076-1081`：`SmallDangerButtonStyle`。
    - `darwin/Sources/YTray/AppController.swift:9`：`Brand.pale`。
    - `darwin/Sources/YTray/ManagerControls.swift:9-11`：`sidebarMinimumWidth`、`sidebarWidth`、`sidebarMaximumWidth`（实际写死 `.frame(width: 220)`）。
    - `darwin/Sources/YTray/YTrayMCPService.swift:24, 116-125, 149-161`：`didCopyConfiguration`、`copyConfiguration()` 及仅旧测试调用的 `configurationText`。
    - `darwin/Sources/YTray/SystemControlController.swift:398-408`：仅旧测试调用的 `configurationText(port:)`。
    - `darwin/Sources/YTray/InstanceStore.swift:690-699`：仅旧测试调用的 `updatePresetProxyServer(_:)`。
    - `darwin/Sources/YTray/Entry.swift:62-63`：默认跳转已删除的 `"quick"` section。
    - `darwin/Sources/YTray/CustomLaunchWizard.swift:124`：仍引用已更名的旧页面“浏览器来源”。
  - **修复要求**：删除零引用符号与空按钮（若“接管”暂无能力则移除，不放死按钮）；清理旧测试依赖方法（或迁到新 API）；修正 `"quick"` 默认路由与过时文案。
  - **验收**：全仓库检索上述符号无残留引用。
  - **实施记录**：`darwin/Sources/YTray/{IdentityWorkspace,Views,AppController,ManagerControls,YTrayMCPService,MCPClientConfig,SystemControlController,InstanceStore,Entry,CustomLaunchWizard}.swift` 清除无效控件、旧 API 和失效路由，`darwin/Tests/YTrayTests/{BrowserLauncherTests,SystemControlTests}.swift` 改用现行接口，macOS 15 和 26 编译与单测通过。

- [x] **P1-07｜清理仓库构建垃圾 & 修正 `DesignCaptureService.cs`**
  - **位置**：
    - 根目录未跟踪文件：`YTray.exe`、`YTray-compat.exe`、`pnpm`、`pnpx`（本机 nvm 软链）。
    - `windows/src/bin/` 下约 20 个陈旧临时构建/预览目录（`WorkspacePreview`~`V6`、`ControlPortRelease`、`EngineCompat020` 等，约 170MB）。
    - `windows/src/Core/DesignCaptureService.cs:182, 188, 235-242, 262-266, 295-299, 327, 368, 572`。
  - **修复要求**：删除根目录未跟踪可执行文件与本机软链（不要误删用户正常源码或设计稿）；清理无用 `bin/` 预览目录；检查 `.gitignore`；修复 `DesignCaptureService.cs` 连续两次 `NavInstances.IsSelected = true`、过期截图文件名 slug、错位锚定的 `UpdatePopup` 截图及过时的硬编码托盘菜单数组（line 572），补齐 `ActivityPage`/`NewIdentityView`/`ToolCatalogView` 截图并移除旧 `SystemMcpWindow` 截图。
  - **验收**：`git status` 不再出现可执行文件与本机软链垃圾；截图服务脚本与当前页面一致。
  - **实施记录**：`.gitignore`、`windows/src/{Core/DesignCaptureService.cs,Views/TrayApp.xaml.cs}` 更新截图与托盘菜单，清理 4 个根目录文件及 18 个旧目录，25 份材料归档 `ytray-design-review/archived-previews`，保留正在使用的 WorkspacePreviewV6，Windows 编译通过，全量重跑 270 通过、21 跳过，后续由 Windows amd64 CI 完成截图。

---

## P2 — 补齐结构化数据模型，消灭“中文字符串驱动逻辑”

- [x] **P2-01｜双端 `IdentityActivity` 结构化建模 & 会话表解耦**
  - **位置**：
    - Windows：`windows/src/Models/Models.cs:508-517`、`windows/src/Core/InstanceStore.cs:97-112`、`windows/src/Core/BrowserUse/BrowserUseServer.cs:547`、`windows/src/Views/Pages/ActivityPage.xaml.cs:83-96`、`windows/src/Views/Pages/McpPage.xaml.cs:57, 62`、`windows/src/Views/Pages/InstancesPage.xaml.cs:129`
    - macOS：`darwin/Sources/YTray/Models.swift:556, 566`、`darwin/Sources/YTray/LibraryViews.swift:525-536`、`darwin/Sources/YTray/IdentityWorkspace.swift:296`
  - **问题**：
    1. `IdentityActivity` 只有自由文本 `Action`，View 层靠 `StartsWith("MCP")`、`== "进入休眠"`、`Contains("失败")`、`Contains("代理")`、`Replace("MCP · ", "")` 以及 macOS 的 `event.action.dropFirst(6)` 反推来源、分类、失败状态与标题。
    2. 同一个对象兼职持久化日志与内存活跃 MCP 会话，并用 `Guid.Empty` / 全零 UUID 硬塞全局代理检测记录。
    3. `BrowserUseServer.cs:547` 跳过 `isError == true` 的调用，导致 MCP 失败操作从不出现在活动页与失败统计里。
  - **修复要求**：为 `IdentityActivity` 增加显式枚举/布尔字段（`Source`：`User`/`Mcp`/`System`、`Category`：`Launch`/`Sleep`/`Network`/`Screenshot`/`SystemControl`/`Other`、`Succeeded`/`IsError`、可空 `InstanceId` 替代全零哨兵值）；独立出轻量内存活跃 MCP 会话模型（或清晰分离）；记录失败的 MCP 工具调用；彻底删除双端 View 层所有对中文 `Action` 字符串的逆向解析与 `dropFirst(6)`。
  - **验收**：筛选、统计、图标、配色与 MCP 活跃会话完全基于强类型字段，不再依赖文案前缀/子串。
  - **实施记录**：双端 `Models`、`InstanceStore`、`McpServer`/`MCPServer`、`BrowserUseServer.cs`/`YTrayMCPService.swift`、`ActivityPage`、`McpPage`、`InstancesPage`、`LibraryViews.swift`、`ManagerViews.swift`、`IdentityWorkspace.swift` 分离临时会话与强类型活动，记录无身份及失败调用，`ActivityTests.cs`、`BrowserLauncherTests.swift` 补回归，Windows 编译通过、271 通过、21 跳过，macOS 15 和 26 编译与单测通过。

- [x] **P2-02｜统一双端唯一 MCP 工具标题注册表**
  - **位置**：
    - Windows：`windows/src/Core/McpToolTitles.cs:12-46`、`windows/src/Core/BrowserUse/BrowserUseServer.cs:550-556`、`windows/src/Views/ToolCatalogView.xaml.cs:40-48`、`windows/src/Views/SystemMcpWindow.cs:23-46`
    - macOS：`darwin/Sources/YTray/MCPToolTitles.swift:3-36`、`darwin/Sources/YTray/MCPToolCatalog.swift:5-11`、`darwin/Sources/YTray/MCPConfigurationView.swift:11-29`
  - **修复要求**：两端各自只保留唯一一份工具标题/摘要注册表（覆盖身份管理 + 浏览器控制 + 电脑控制全部工具），由 Core 与所有 View 共同引用，删除其余分散硬编码字典。
  - **验收**：新增或修改 MCP 工具文案只需改一处，活动页与工具清单自动同步。
  - **实施记录**：`McpToolTitles.cs`/`MCPToolTitles.swift` 统一三类服务标题与摘要，双端 MCPServer、`ToolCatalogView`/`MCPToolCatalog`、`SystemMcpWindow`/`MCPConfigurationView`、`ControlOperation`、`BrowserUseServer`、`InstanceStore.cs` 共用，`SystemControlTests.cs`、`BrowserLauncherTests.swift` 覆盖全清单，Windows 编译通过、271 通过、21 跳过，macOS 15 和 26 编译与单测通过。

- [x] **P2-03｜规范化模板候选池、插件元数据、代理设置与持久化版本**
  - **位置**：
    - `windows/src/Models/BrowserEnvironment.cs:27-28`、`windows/src/Core/BrowserEnvironmentSettings.cs:31-38`
    - `windows/src/Models/Models.cs:126-140, 154, 288, 292-310, 425`
    - `windows/src/Core/InstanceStore.cs:157-171, 2229-2287`
    - `windows/src/Core/BrowserInstancePresentation.cs:44`
    - `windows/src/Views/Pages/PluginsPage.xaml.cs:35-53, 234`
    - `darwin/Sources/YTray/InstanceStore.swift:867-871`
  - **修复要求**：
    1. `WindowCandidates` 从仅存宽度 `int[]` 改为完整宽高结构；将 `Windows`/`Viewports` 并行元组数组合并为统一预设结构体，避免同宽不同高冲突与下标错位。
    2. 将插件元数据（描述、权限列表、敏感权限判定、扩展 ID、校验错误）下沉到 Core 并异步读取/缓存，移除 `PluginsPage` 重复的 `manifest.json` 解析与敏感权限硬编码。
    3. 梳理 `LaunchSettings` 中 `ProxyServer` / `PresetProxy*` / `RecentProxyPresets.Saved` 三套重叠代理字段；将 `NewIdentityNetwork` 改为强类型枚举；`SetNextNetwork` 补齐 `Isolated` 守卫、支持指定具体预设 ID 并消除修改 `RecentProxyPresets` 的副作用。
    4. 递增 `LaunchSettings.ConfigurationVersion` 并在 `NormalizeLoadedState` 中规范化新增字段（含 `NewIdentityNetwork`、`Tags` 防 null）。
    5. 统一 `InstanceStatusExtensions.Title()` 文案（不要底层返回 `"已停止"` 上层又打补丁改成 `"休眠"`）。
    6. 修复 macOS `restoreHistory` 靠 `proxyUsername == settings.presetProxyUsername` 碰巧恢复密码的脆弱逻辑（改为与对应代理预设 ID 关联，或明确处理缺失密码）。
  - **验收**：数据模型单一权威、可安全反序列化旧配置，Core/View 职责边界清晰。
  - **实施记录**：双端 `Models`、`InstanceStore`、`CustomLaunchWizard` 与 `BrowserLauncherTests.swift` 更新 v6 预设引用和恢复校验，Windows `BrowserEnvironment*`、`PluginMetadata`、`PluginIconSource`、`StatePersistence`、`BrowserLauncher`、`BrowserInstancePresentation`、相关插件/网络/身份/挂件页面与截图及验证文件统一尺寸、异步元数据及代理读写，macOS `LibraryViews`、`WorkspaceActions` 同步，Windows 编译通过、274 通过、21 跳过，macOS 15 和 26 编译与单测通过。

- [x] **P2-04｜消除其余中文字符串分支与魔数索引判断**
  - **位置**：
    - Windows：`windows/src/Core/McpConfiguration.cs:25-46`、`windows/src/Views/Pages/BrowserEnvironmentPage.xaml:104-108`、`windows/src/Views/Pages/ProxyLaunchPage.xaml.cs:343, 394-396`、`windows/src/Views/Pages/InstancesPage.xaml:158`、`.xaml.cs:366`
    - macOS：`darwin/Sources/YTray/ManagerViews.swift:1308-1309, 1566-1573`、`darwin/Sources/YTray/LibraryViews.swift:515-520, 562-567`、`darwin/Sources/YTray/IdentityWorkspace.swift:28, 115, 175, 180`
  - **修复要求**：
    - Windows：`McpConfiguration.ForClient` 改用枚举参数；`BrowserEnvironmentPage` Trigger 改绑定布尔/枚举状态而非匹配 `"待填写"`/`"待选择"`；`ProxyLaunchPage` 使用诊断结果结构字段判定超时与是否发送认证，而非 `Contains("超时")` 与读取 UI `Auth.IsChecked`；`InstancesPage` 改用模型属性而非匹配 `"休眠"`/`"直连"`。
    - macOS：`SettingsPage`、`PluginsPage`、`ActivityPage`、`IdentityWorkspace` 的 tab/filter/状态判断全部改用枚举；将前景文字反色判定移入 `BrowserIdentityColor` 属性而非按 `palette[0]`/`palette[2]` 下标硬编码。
  - **验收**：修改任意中文显示文案不会破坏任何逻辑分支、筛选或触发样式。
  - **实施记录**：`McpConfiguration`、`McpPage`、`ToolCatalogView`、`ManagerView`、`SystemControlPage`、`BrowserEnvironmentPage`、`InstancesPage`、`BrowserInstancePresentation`、`ProxyConnectivityChecker`、`ProxyLaunchPage` 与相关测试改用枚举和实测状态，Swift `ManagerViews`、`IdentityWorkspace`、`BrowserIdentityColor`、`Models`、`MCPToolCatalog`、`MCPClientConfig` 及配置调用方和测试同步，Windows 编译通过、274 通过、21 跳过，macOS 15 和 26 编译与单测通过。

---

## P3 — 收口过渡设计与架构重构

- [x] **P3-01｜收口 MCP 工具清单、独立设置窗、旧页面与启动向导**
  - **位置**：
    - Windows：`windows/src/Views/SystemMcpWindow.xaml(.cs)`、`windows/src/Views/SystemControlSettingsWindow.cs`、`windows/src/Views/WorkspaceDialog.xaml.cs:39-45`、`windows/src/Views/Pages/McpPage.xaml.cs:222-230`、`windows/src/Views/WidgetView.xaml.cs:81, 92`、`windows/src/Views/CustomLaunchWizard.xaml(.cs)`
    - macOS：`darwin/Sources/YTray/MCPConfigurationView.swift`、`darwin/Sources/YTray/ManagerViews.swift:797-807, 949-1044`、`darwin/Sources/YTray/AppController.swift:26, 492-513`、`darwin/Sources/YTray/Views.swift:161`
  - **修复要求**：
    1. **Windows**：迁移测试/截图依赖后淘汰 `SystemMcpWindow`；取消 `WorkspaceDialog.ShowTools` 对确认对话框 `Card.Child` 的魔改；`McpPage` 点击“电脑控制 → 设置”改为直接导航到侧栏 `system` 页而非再套一层 `SettingsSheet`；`WidgetView` 点击电脑控制/MCP 改为聚焦主窗并切到对应页，淘汰 `SystemControlSettingsWindow`。
    2. **macOS**：淘汰旧独立窗 `MCPConfigurationView` 与遗留 `LaunchAtLoginPage`（托盘挂件“MCP 复制”与首次启动提示统一聚焦主窗对应页）；消除 `MCPPage` 点“电脑控制设置”导致的双标题套娃 `.sheet`。
    3. 梳理 `NewIdentityView` 与 `CustomLaunchWizard` 的职责与外观差异（如保留高级向导，则统一标题栏样式并补齐模板/代理预设/标签能力）。
  - **验收**：双端工具清单均只有唯一入口与唯一实现；挂件/页内跳转无套娃窗口。
  - **实施记录**：删除 `SystemMcpWindow`、`SystemControlSettingsWindow`、`MCPConfigurationView.swift` 和旧登录页，`ManagerView(s)`、`WidgetView`/`Views.swift`、`TrayApp`/`AppController`、`Entry.swift`、`WorkspaceDialog`、`ToolCatalogView`、`McpPage`、`SystemControlPage`、双端新建身份和 `CustomLaunchWizard`、`*ReviewCapture`、`*Verification` 统一主窗导航、清单及向导参数，Windows 编译通过、274 通过、21 跳过，macOS 15 和 26 编译与单测通过。

- [x] **P3-02｜解除 Windows Core → Views 反向依赖**
  - **位置**：`windows/src/Core/AppUpdateService.cs:251`、`windows/src/Core/NativeControlServer.cs:224`、`windows/src/Views/WorkspaceDialog.xaml.cs:24`
  - **修复要求**：将 `Core` 中直接调用 `Views.WorkspaceDialog.Confirm(...)` 改为通过注入的确认委托/接口触发 UI，并在 `WorkspaceDialog.Present` 中做好 `Application.Current` / 宿主窗口空值保护，避免无头/单测环境 NRE。
  - **验收**：`windows/src/Core/`（排除纯 UI 截图辅助若需另行隔离）不再直接依赖 `YTray.Views.WorkspaceDialog`。
  - **实施记录**：`App.xaml.cs` 注入确认委托，`AppUpdateService.cs`、`NativeControlServer.cs` 移除 View 引用，`WorkspaceDialog.xaml.cs` 保护无应用与无效宿主，`NativeControlServerTests.cs` 覆盖拒绝和无头路径，Windows 编译通过、275 通过、21 跳过。

- [x] **P3-03｜统一弹窗蒙层、Toast 自动隐藏组件与代理诊断单路径**
  - **位置**：
    - `windows/src/Views/ManagerView.xaml:415, 549`、`.xaml.cs:265-272, 418`
    - 重复 Toast 代码：`ManagerView.xaml.cs:265-272`、`McpPage.xaml.cs:152-159`、`InstancesPage.xaml.cs:746-756`、`RuntimePage.xaml.cs:370-377`、`SettingsPage.xaml.cs:303-312`
    - 重复出口 IP 检测：`ProxyLaunchPage.xaml.cs:370-400`、`InstancesPage.xaml.cs:529-549`
    - 代理诊断双路径：`ProxyLaunchPage.xaml.cs:410-427`
  - **修复要求**：合并 `ManagerView` 的 `Overlay/Scrim` 与 `DialogScrim`；抽离共享 Toast/Feedback helper 替代 5 份 `_feedbackGeneration` 复制粘贴；抽取共享出口检测调用；将所有代理检测统一收敛到 `InstanceStore`/Service（取消 View 层直调 `ProxyConnectivityChecker` 与私有 `_reports` 字典）。
  - **验收**：无重复 generation-counter 模板代码；`ProxyLaunchPage` 仅通过 Store/Service 发起探测并展示统一缓存结果。
  - **实施记录**：`ManagerView`、`WorkspaceDialog` 共用蒙层，`TimedFeedback.cs` 替换主窗、挂件及 `Mcp/Runtime/Settings/InstancesPage` 重复提示逻辑，`InstanceStore`、`ProxyConnectivityChecker`、`ProxyLaunchPage` 统一探测与缓存，`WorkspaceVerification`、`ProxyDiagnosticTests` 验证层级和过期回包，Windows 编译通过，图标时序用例波动后全量重跑 276 通过、21 跳过。

- [x] **P3-04｜拆解 `ManagerViews.swift`、杂物箱 `ScreenshotService.swift` 与双端 `InstanceStore` 上帝类**
  - **位置**：
    - macOS：`darwin/Sources/YTray/ManagerViews.swift`（1,791 行）、`darwin/Sources/YTray/LibraryViews.swift`（含自动化页 `ActivityPage`）、`darwin/Sources/YTray/IdentityWorkspace.swift:647`（藏着共享 `.workspaceCard()`）、`darwin/Sources/YTray/ScreenshotService.swift`（547 行，含 `RawWebSocket` 与 `readEnvironment`）、`darwin/Sources/YTray/BrowserEnvironmentSession.swift:20-39`（每实例常驻阻塞 GCD 线程 + `poll()`）
    - 双端 Store：`windows/src/Core/InstanceStore.cs`（2,352 行）、`darwin/Sources/YTray/InstanceStore.swift`（1,595 行）
  - **修复要求**：
    1. 按领域拆分 `ManagerViews.swift`：`Shell` / `UpdateCenter` / `Library`（Runtime、Network、Plugins、Templates）/ `Automation`（MCP、SystemControl、Activity）/ `Settings` / `SharedUI`（把 `ActivityPage` 迁出 `LibraryViews`，把 `.workspaceCard()`、`LibraryHeading`、`ManagerConfirmation`、`RuntimeArtwork`、`PluginArtwork` 迁入 `SharedUI`）。
    2. 从 `ScreenshotService.swift` 抽离通用 CDP / WebSocket 客户端；评估将 `BrowserEnvironmentSession` 阻塞 `poll()` 线程改为异步连接。
    3. 从双端 `InstanceStore` 剥离挂件 UI 折叠态 `IsProxyAdvancedExpanded`；对高频活动/标题轮询做写盘防抖/合并持久化，并避免 Windows 每次 `Save()` 都广播 `OnPropertyChanged(string.Empty)`。
  - **验收**：文件边界与侧栏分组一致；微事件不再引起全量同步序列化卡顿与全局 UI 失效。
  - **实施记录**：Windows `Core/InstanceStore*.cs` 按领域拆分、`Models.cs` 快照合并写盘、`WidgetView` 接管折叠态，各订阅页按属性刷新，`ActivityTests.cs` 等编译通过并通过 277 项（跳过 21），macOS `ManagerViews.swift` 与 `LibraryViews.swift` 拆入 `Shell/UpdateCenter/Library/Automation/Settings/SharedUI`，`InstanceStore*.swift`、`StateWriter.swift`、`AppController.swift`、`Views.swift` 拆分状态及写入，`BrowserDevTools.swift`、`CDPWebSocket.swift`、`BrowserEnvironmentSession.swift` 及截图调用与测试改为异步本机 CDP，macOS 15 和 26 编译与单测通过。

---

## P4 — UI 还原度补齐、体验优化与测试加固

- [x] **P4-01｜补齐 Windows 6 页相对原型的 UI / 交互缺口**
  - **参考**：`ytray-design-concepts/resource-automation-redesign-v1/index.html`
  - **分项清单**：
    - `ProxyLaunchPage`：4 阶段诊断增加成功/失败/跳过视觉区分与失败顶部横幅；详情头支持编辑名称与带反馈的复制代理地址；`使用情况` 改为彩色身份/模板标签；全局 `CheckTargetBox` 编辑不再把单条代理标脏；`More_Click` 的复制操作补充反馈；移除硬编码 `#3876DB`；对齐“创建副本”与“保存并设为默认”操作。
    - `PluginsPage`：内置插件禁用打开目录/重新载入/移除；`Issue` 为空时折叠消除空隙；修复 `Viewbox` 内嵌 `Margin`；补齐 MV2/错误彩色提示条与敏感权限说明；明确持久化与“待生效撤销”语义一致性。
    - `BrowserEnvironmentPage`：将高频下拉逐步升级为原型可视化控件（地区卡片高亮、窗口+视口双框比例预览、分段单选与权限三态+“全部阻止”）；去除与顶部 `SummaryStrip` 重复的“配置概览”；校验对比表改用真实表头而非 index 0 伪对象。
    - `McpPage`：补齐 `Bearer` 标签、页底 `127.0.0.1` 安全提示、客户端 1-2-3 接入步骤及配置文件路径/打开按钮；`CopyConfigButton` 随服务关闭禁用；移除硬编码 `#101318`/`#D9E7FD`。
    - `SystemControlPage`：实现真实分项就绪检查（UIA、截图、输入/锁屏、管理员权限）与可显隐/可复制的真实脱敏令牌；“刷新授权”支持一键复制新配置；桌面顶部提示卡片改为持久化开关。
    - `ActivityPage`：`Entry` 实现 `INotifyPropertyChanged`（展开不重建整表）；合并/节流 `TraceChanged` 刷新；唯一化展开 Key（避免系统控制 `Guid.Empty` 同时间戳冲突）；支持浏览器控制 MCP 活动跳轨迹；避免在行对象上缓存静态 `Brush` 导致切换主题失真。
  - **验收**：逐页对照原型自检，浅色与深色模式均无硬编码违和色、无假检查项、无明显交互断层。
  - **实施记录**：更新 `Views/Pages/{ProxyLaunch,Plugins,BrowserEnvironment,Mcp,SystemControl,Activity}Page.xaml(.cs)` 的诊断、编辑、权限、接入、真实桌面探测及轨迹交互，`Models.cs`、`InstanceStore*.cs`、`SystemControl/{ComputerUseFeedback,SystemControlController}.cs`、`Native/Windows{ActionOverlay,ControlEngine,OperationFeedback}.cs` 落地开关与撤销，更新 `AppearanceTests`、`ControlUiVerification`、`Workspace{,Theme}Verification`，六页深浅色离屏检查完成，编译通过、277 通过、21 跳过。

- [x] **P4-02｜补齐 macOS 6 页双端一致性、性能与健壮性**
  - **位置**：`darwin/Sources/YTray/` 相关页面与核心文件
  - **分项清单**：
    - 侧栏补齐 `.network` 异常数、`.plugins`/`.templates` 数量、`.system` 运行绿点；修复 `ManagerSection.shortcut` `(index + 1) % 10` 取模冲突。
    - `TemplatesPage` 升级为左右分栏 + 6 格指纹摘要（对齐原型与 Windows），并将环境模板接入 macOS 的 `MCPServer` / `NativeControlServer` / `BrowserUse`。
    - `SystemControlPage` 升级为 2×2 卡片布局 + “MCP 接入”入口 + 真实令牌显隐/复制，移除旧 `DisclosureGroup` 原始 JSON/AX dump。
    - `PluginsPage` 补齐表头、标签式权限展示、区分错误与无权限声明（`PluginPermissions.read` 不再静默吞掉 JSON 解析异常），将撤销基准上移避免切页丢失。
    - `IdentityWorkspace` 消除与全局 2 秒轮询叠加的双重无限 `Task.sleep` 轮询（含每 2 秒全量 CDP 截屏），并将 `NSImage(contentsOfFile:)` 移出 SwiftUI `body` 改为异步加载缓存。
    - 统一页面内边距与深浅色语义 token（清理 `ManagerViews.swift:278, 859`、`SystemControlViews.swift:306-307` 硬编码）。
    - 清理剩余 force unwrap / 静默 `try?`：`LibraryViews.swift:417`（批量检测不再静默跳过非法代理）、`InstanceStore.swift:1357`、`ScreenshotService.swift:107-108`、`SystemControlViews.swift:138`、`ProxyConnectivityChecker.swift:41, 172`、`Entry.swift:198, 245`。
  - **验收**：macOS 与 Windows 6 个页面结构与核心行为对齐，无主线程读图与吞错逻辑。
  - **实施记录**：`Shell/ManagerView.swift`、`Library`、`Automation`、`SharedUI`、`IdentityWorkspace.swift` 统一侧栏、模板双栏、令牌、权限标签和异步预览，`InstanceStore*.swift`、`MCPServer.swift`、`NativeControlServer.swift`、`BrowserUse.swift`、`YTrayMCPService.swift`、`MCPToolTitles.swift` 接入环境模板并校验引用，更新 `SystemControlController.swift`、`PluginIconSource.swift`、`ProxyConnectivityChecker.swift`、`Entry.swift` 及 `WorkspaceTests`、`DesktopFeedbackTests`、`MCPServerTests`，macOS 15 和 26 编译与单测通过。

- [x] **P4-03｜清理 Windows 补丁式布局与加固测试套件**
  - **位置**：
    - 各页 `SizeChanged` 像素硬切：`ProxyLaunchPage.xaml.cs:39-48`、`PluginsPage.xaml.cs:66-76`、`BrowserEnvironmentPage.xaml.cs:36-47`、`McpPage.xaml.cs:31-40`、`InstancesPage.xaml.cs:61-75, 167-180`、`ManagerView.xaml.cs:51-55`
    - 伪造控件传参：`windows/src/Views/Pages/RuntimePage.xaml.cs:366`（`new Button { Tag = ... }`）
    - 测试：`windows/tests/WorkspaceVerification.cs`（450 行）、`windows/tests/ProxyDiagnosticTests.cs`（139 行）
  - **修复要求**：
    1. 收敛魔数像素 `SizeChanged` 布局搬运与不必要的 `_loading`/`_refreshing` 手动事件摘挂；移除 `RuntimePage` 伪造 `Button` 传参（提取带参方法）。
    2. 将 `WorkspaceVerification.cs` 单函数 15 合 1 测试拆分为独立的 `[TestClass]` / `[TestMethod]`，消除对 `Children[2]`、`SelectedIndex`、链接总数 `17`、像素阈值及 ~20 条中文文案的脆弱断言；移除直接构造假报告调 `internal ShowResult(...)` 的绕过写法；解耦 `SystemBrowserDiscovery.Discover()` 对宿主机真实浏览器的依赖。
    3. 补强 `ProxyDiagnosticTests.cs`：新增 `CONNECT` 之上目标 HTTPS TLS 测试、完整 HTTPS 代理 TLS 握手测试、以及真实 `CheckExitAsync`（含 Keep-Alive 不关闭连接的回归测试），减少对中文错误片段的强耦合断言。
  - **验收**：测试彼此独立、可重复运行且真实覆盖关键网络与 UI 状态路径。
  - **实施记录**：`windows/src/Views/{WorkspaceLayout,ManagerView,ToolCatalogView,Pages/*}` 统一布局、表单更新与运行时传参，`Core/{DesignCaptureService,ProxyConnectivityChecker}.cs` 隔离宿主浏览器和测试证书，`windows/tests/WorkspaceVerification.cs` 拆为 `WpfTestHost.cs`、`WorkspaceFixture.cs`、`Workspace*Tests.cs`，更新 `AppearanceTests`、`ControlInspectorDesktopTests`、`WindowResponsivenessTests`、`ProxyDiagnosticTests` 覆盖实际点击、双层 TLS 及 Keep-Alive，Windows 编译通过，311 通过、21 跳过，六页深浅色离屏复查完成。

---

## 独立复查修正

- Windows Core 在 `InstanceStore.{Plugins,Launch,Proxies,Persistence}.cs` 和 `PluginMetadata.cs` 修正空插件、缓存重复挂载、启动通知、快照认证与后台保存失败重试。恢复身份和查询出口均按预设 ID、地址及用户名核对凭据。
- Windows 在 `Models/Models.cs`、`Views/Pages/{Instances,Activity}Page.xaml(.cs)` 保留本机隐私约定。客户端 ID、名称与步骤仅在内存中使用，重启后历史事件不展示失效轨迹。手动导出包含 `Client` 与 `Summary`。身份页合并活动刷新、丢弃过期出口回包并移除无效按钮。
- Windows 在 `Views/Pages/BrowserEnvironmentPage.xaml(.cs)` 和 `ProxyLaunchPage.xaml.cs` 恢复摘要错误高亮，合并地区卡片，统一单列间距并保留无需认证的检测结果。
- Windows 更新 `ActivityTests.cs`、`BrowserEnvironmentTests.cs`、`WorkspaceIdentityTests.cs`、`WorkspaceLibraryTests.cs`。最后一次编译 0 警告、0 错误，全量测试 316 通过、21 跳过、0 失败，四组定向复跑 38 项通过。
- macOS 在 `WorkspaceActions.swift`、`MCPServer.swift`、`YTrayMCPService.swift`、`ProxyConnectivityChecker.swift`、`Library/{NetworkPage,PluginsPage}.swift`、`Views.swift`、`SharedUI/CachedThumbnail.swift`、`Automation/SystemControlViews.swift` 补齐 AppKit 导入，修正身份关联、失败判定、状态码、拒连、认证显示和插件开关，统一异步预览并移除已无调用的检查模型。更新 `MCPServerTests.swift`、`BrowserUseTests.swift`、`BrowserLauncherTests.swift` 及 `DesktopFeedbackTests.swift`。macOS 15 和 26 编译与单测通过。
