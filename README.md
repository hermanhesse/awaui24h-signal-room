# 近场 · Signal Room

**同一个 Wi‑Fi，聊起来。** 近场是为 **#AwAUI24H** 创作的原生局域网聊天工具。它不需要注册，不调用云服务：一台桌面设备开房，同一网络里的朋友用邀请地址加入。UI 由 AwAUI 原生渲染，未使用浏览器或 WebView。

![近场聊天界面，使用明确标注的演示数据](docs/chat.png)

[查看创建和加入房间界面](docs/start.png)

## 怎么用

1. 在两台桌面设备启动近场，接入同一个 Wi‑Fi 或有线局域网。房主填昵称并点 **创建房间**。
2. 复制右侧 `signal://…` 邀请地址给另一台设备；对方填自己的昵称，粘贴邀请地址，点 **加入房间**。机器有多个有效网络地址时，可以在邀请卡中切换。
3. 在公共频道、项目协作或随便聊聊发消息；支持输入框回车发送，其他频道的新消息会显示未读数。离开或关闭房间可在右上角操作。

若无法连接，先确认房主仍在运行、两台设备可互访，并仅对可信的**专用网络**放行应用的入站 TCP；默认端口是 `42816`，占用时界面会显示分配的实际端口。访客 Wi‑Fi 或开启客户端隔离的网络可能禁止互访。仅有一台电脑时，也可同时打开两个窗口，通过邀请地址或把其中 IP 换为 `127.0.0.1` 验证。

## 运行与构建

- **Windows x64 免安装包**：解压完整目录，然后双击 `SignalRoom.Desktop.exe`。包内含 .NET 运行时，不要只把 EXE 单独拖出目录。
- **源码**：安装 [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)（本项目实际使用 `11.0.100-rc.2.26504.105`），以及 .NET 10 / ASP.NET Core 10 运行时。`global.json` 锁定了已验证的编译器起点；桌面程序目标框架是 `net10.0`。首次还原需要连 NuGet，之后聊天不需要互联网。

```sh
dotnet run --project src/SignalRoom.Desktop
# 演示模式：独立样例消息，不开房、不连网络
dotnet run --project src/SignalRoom.Desktop -- --demo
# 应用内 DevTools（Debug），可按 F12
dotnet run --project src/SignalRoom.Desktop -- --devtools
# 双客户端协议集成测试
dotnet run --project tests/SignalRoom.Check
```

Windows 已运行原生窗口、生成真实截图和自包含包。Linux x64 与 macOS arm64 已做交叉构建，未做实机验证。遇到图形驱动问题，可追加 `--software` 强制软件渲染。

## 实现与范围

- `MainPage.awaui` 定义三栏界面与组件 CSS；C# 响应式状态驱动频道、在线列表、未读与消息气泡。矢量图标在 `.awaui` 内手绘。界面在点阵底上叠加缓慢漂移的蓝/粉/金/薄荷/紫环境色场，顶栏与工作台用半透明背景、`backdrop-filter` 与多层内阴影构成玻璃材质；主按钮、频道选中态、复制按钮等具备悬停抬升、按压缩放与高光变化，复制成功后按钮短暂切换为「已复制 ✓」。
- 房主通过 Kestrel 承载小型局域网 JSON API；客户端约每 650 ms 检查更新，无变化时不重复传输快照。邀请码、会话令牌和昵称在房主端校验。
- 每个房间最多 24 人；每频道保留最近 100 条、单条最多 1000 个字符。历史只存在房主进程内存，不写磁盘；关闭房间后清空。
- 使用明文 HTTP，不是端到端加密工具。请仅用于可信局域网，不要做公网端口转发，也不要发送敏感信息。

## 参赛声明

- **AI 工具**：WorkBuddy AI（代码实现、文案、调试与验证协助）。
- **依赖**：AwAUI Desktop App / Markup / DevTools `0.3.6` 及其 NuGet 传递依赖，使用 .NET 和 ASP.NET Core 内置能力。DevTools 仅在 Debug 启用。
- **视觉参考**：[Cell / HeyCell](https://heycell.im/) 的浅暖灰点阵背景、悬浮胶囊导航、大字号中文标题、粉蓝渐变、糖果色圆角图标和带有流动感的彩色丝带插画语言。近场据此重新组织了对话工作台：使用三栏浅色空间、渐变推广卡、彩色消息气泡与自绘矢量丝带插画；所有图标、丝带插画、文案和演示对话均为本项目新写，未复制其网页、图片、Logo 或字体文件。界面使用系统字体。
- **材质与动效参考**：[Glasswork](https://www.kubai.design/glasswork/) 的 Liquid Glass 语言——彩色环境光透射、`backdrop-filter` 模糊与饱和度提升、左上/右下白色 rim light、内阴影 bevel 和柔和外投影；以及 [21st.dev Motion 目录](https://21st.dev/community/shadcn-directory/motion) 中 microkit / smoothui / microinteractions 一类微交互思路——弹簧缓动按压回弹、悬停抬升、按钮图标位移、频道与卡片状态过渡、消息和提示入场。全部用 AwAUI 原生 CSS（`backdrop-filter`、`@keyframes`、`transition`、`transform`、多层 `box-shadow`）与响应式状态实现，没有引入网页动效库；并在 `prefers-reduced-motion: reduce` 下关闭动画与过渡。
