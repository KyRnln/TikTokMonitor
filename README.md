# TikTokMonitor

基于 **.NET 8 + WinUI 3 (Windows App SDK) + GDI+** 的 Windows 11 现代化 **TikTok Ads / TikTok Shop GMV Max** 桌面实时监控工具。  
内置完整的 **TikTok for Business MCP** 客户端与 OAuth 2.1 + PKCE 授权流程，无需 Node.js 或外部代理进程，直接常驻 Windows 任务栏实时展示今日投放表现与分时趋势。

---

## 核心特性

### 1. Windows 11 任务栏常驻数据条
- **无边框透明融合**：采用 `WS_EX_LAYERED` + 32 位透明 DIB + GDI+ 抗锯齿渲染（`UpdateLayeredWindow`），默认背景全透明融入任务栏，鼠标悬停呈现柔和圆角微光底色。
- **分时趋势折线图**：数据条底部集成以小时为横轴的分时折线图（`00:00` → 当前小时），同步跟随右侧展示指标呈现 **消耗 / GMV / ROI / 订单量 / CPO** 分时走势。
- **自适应与防遮挡**：自动适配系统深色/浅色主题及 Windows 强调色；支持靠左 / 居中 / 靠右三区智能停靠，避开开始菜单与托盘区；全屏应用或游戏时自动隐藏；Explorer 重启后自动重建。
- **高度可定制**：支持开关常驻条、独立双下拉选择左右两侧展示指标（`消耗` / `GMV` / `ROI` / `订单量` / `CPO` 自由组合）、宽度调节（`140~360 px`）、上下高度调节（`24~48 px`）、上下偏移调节（`-12~+12 px`）、图标显示/隐藏开关、图标尺寸/对齐/偏移及字号间距自定义。

### 2. 亚克力（Acrylic）滑出概览卡片
- **原生滑入滑出动效**：点击任务栏数据条后，从任务栏后方以 `CubicEase` 物理动画平滑滑出亚克力玻璃卡片；点击外部区域或再次点击常驻条平滑收回。
- **弹窗内嵌多店铺切换与按店铺汇总**：支持查看当前广告账户绑定的所有 TikTok Shop（`gmv_max_store_list_get` + `store_list_get`）；店铺选择器完全内嵌于弹窗卡片内部展开（不会弹出到窗口外导致误关闭），支持切换单店铺或开启「全部店铺汇总」。全部汇总模式下逐店独立拉取 MCP 数据并在本地容错汇总计算总消耗、GMV、ROI、订单量与 CPO。
- **今日分时折线图**：横轴为今日小时时间轴，同图以不同颜色折线同时展示 **`ROI` / `消耗` / `GMV` / `订单`** 四项指标走势（各指标按自身峰值独立缩放），点击图例可单独显示/隐藏曲线，鼠标悬停各时段可显示十字准线与精确分时数据。
- **计划 / 店铺汇总卡片**：单店铺模式下展示重点投放计划明细（消耗、GMV、订单量、CPO、出价 ROI 与独立分时折线图）；全部汇总模式下按店铺汇总展示各店投放表现、计划数与投放中数量，支持在设置中按 **`订单量` / `ROI` / `消耗` / `CPO`** 进行 **`正序` / `倒序`** 排序，并在卡片标题右侧动态高亮展示当前排序指标。

### 3. 云母（Mica）设置中心与内置 MCP 授权
- **Windows 11 云母设置窗**：采用 `MicaBackdrop` + `NavigationView` 左侧导航，包含「个性化」「账户与店铺管理」「常规与自启」「关于」页面。
- **内置 TikTok Business MCP（零外部依赖）**：
  - 直连官方 Streamable-HTTP 端点 `https://business-api.tiktok.com/open_mcp/tt-ads-mcp-flat`。
  - 原生实现 **OAuth 2.1 + PKCE (S256)** 动态客户端注册与临时本地回环回调。
  - `access_token` 仅驻留内存，`refresh_token` 与 `client_id` 使用 Windows DPAPI（`DataProtectionProvider("LOCAL=user")`）加密持久化至 `%LOCALAPPDATA%\TikTokMonitor\oauth.dat`，并自动静默续期。
- **系统托盘与自启**：GDI+ 生成自定义托盘图标，悬停显示实时摘要，右键菜单支持快速打开概览、立即刷新、设置、授权与退出；支持单实例运行与开机自启动。

---

## 环境要求与构建

### 运行环境
- Windows 10 1809（17763）及以上（推荐 **Windows 11** 以获得完整云母/亚克力与任务栏视觉效果）。
- 如在网络受限环境下访问 `business-api.tiktok.com`，需确保系统代理可用（内置 `HttpClient` 自动遵循 Windows 系统代理）。

### 开发与编译环境
- **.NET 8 SDK**（项目内置脚本 `build.ps1` 会优先使用本地隔离目录 `.dotnet/dotnet.exe`，也可使用系统全局 `dotnet`）。
- Windows 10/11 SDK（`10.0.19041.0` 及以上）或 Visual Studio 2022（安装“适用于 WinUI 的 Windows 应用程序开发”工作负载）。

```powershell
# 1. Debug 构建
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Configuration Debug

# 2. Release 自包含发布（输出到 artifacts\publish）
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Configuration Release -Publish

# 3. 启动发布版
.\artifacts\publish\TikTokMonitor.exe
```

也可直接使用 `dotnet` CLI：

```powershell
dotnet restore .\TikTokMonitor.csproj -p:Platform=x64
dotnet build .\TikTokMonitor.csproj -c Release -p:Platform=x64
dotnet publish .\TikTokMonitor.csproj -c Release -p:Platform=x64 -o .\artifacts\publish
```

---

## 使用说明

1. 运行 `TikTokMonitor.exe` 后，程序将自动在任务栏显示常驻数据条，并在右下角托盘驻留图标。
2. 首次使用时，点击任务栏数据条（或右键托盘图标 → **授权 TikTok MCP**），在弹出的浏览器页面登录并批准访问授权。
3. 授权完成后将自动拉取当前广告账户及绑定的 TikTok Shop 实时数据：
   - **左键点击任务栏数据条**：展开 / 收起亚克力投放概览卡片。
   - **右键点击任务栏数据条**：直接打开云母设置中心。
   - **左键点击概览卡片「当前店铺」选择器**：在弹窗内直接展开店铺列表，在多个绑定店铺或「全部店铺汇总」间快速切换。
   - **切换不同 TikTok 登录账号**：在设置 →「账户与店铺管理」点击**注销凭据**后点击**授权 TikTok**，若浏览器保留了原账号登录态，可复制授权链接到浏览器无痕/隐私窗口完成新账号登录授权。

---

## 项目结构

```text
TikTokMonitor/
├── App.xaml / App.xaml.cs            # 应用入口、单实例互斥锁、定时刷新与生命周期管理
├── TikTokMonitor.csproj              # .NET 8 + Windows App SDK 1.6 (unpackaged x64)
├── app.manifest                      # PerMonitorV2 DPI 感知与系统兼容清单
├── build.ps1                         # Debug 构建 / Release 自包含发布脚本
├── Models/
│   └── TodayMetrics.cs               # 今日指标、分时序列、计划明细、账户与店铺模型
├── Services/
│   ├── AppSettings.cs                # 注册表配置持久化 (HKCU\Software\TikTokMonitor)
│   ├── ITikTokDataService.cs         # 数据服务接口
│   ├── McpTikTokDataService.cs       # 内置 OAuth 2.1/PKCE + DPAPI + 直连官方 MCP 客户端
│   ├── TaskbarBarService.cs          # GDI+ Layered Window 任务栏常驻数据条与分时折线图
│   ├── ITrayService.cs               # 托盘服务接口
│   └── TrayService.cs                # Shell_NotifyIcon 原生系统托盘与右键菜单
├── Views/
│   ├── FlyoutWindow.xaml / .cs       # Windows 11 亚克力滑出概览窗、分时折线图与店铺切换
│   └── SettingsWindow.xaml / .cs     # Windows 11 云母设置窗（个性化/账户与店铺/常规/关于）
└── tools/
    └── dotnet-install.ps1            # 本地 .NET SDK 安装辅助脚本
```

---

## 安全与隐私说明

- 所有用户设置均保存在当前用户注册表 `HKCU\Software\TikTokMonitor`。
- OAuth `access_token` 与 PKCE 验证码仅保存在进程内存中，不落盘；`refresh_token` 使用当前 Windows 用户 DPAPI 加密后保存于 `%LOCALAPPDATA%\TikTokMonitor\oauth.dat`。
- 仓库不包含任何硬编码密钥、API Token 或真实业务数据快照。
