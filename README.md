# Moirce

面向 C# 游戏自动化与远程控制场景的多后端会话 SDK。统一封装隔离桌面、普通窗口/模拟器、Android 设备与 WebView2 四种运行环境，直接交付可供 GPU 计算使用的 D3D11 纹理（`GameFrame`），链路不回读 CPU 原始像素。

## 包与环境

| NuGet 包 | 职责 |
| --- | --- |
| `Moirce.Desktop` | `DesktopBackend`（独立隔离桌面 + DWM 截图）与 `WindowBackend`（普通窗口 / 模拟器附着 + WGC 截图） |
| `Moirce.Android` | `AndroidBackend`（内嵌 ADB 37.0.3 与设备服务，设备控制、低延迟视频与 GPU 解码） |
| `Moirce.WebView` | `WebViewBackend`（独立 WebView2 实例、WGC 截图与 CDP 输入/脚本） |
| `Moirce.Abstractions` | 统一契约（`IGameBackend<T>`、`IGameSession`、`GameFrame`、`GameInput`、`IVideoStream`、`IVideoWindow`） |
| `Moirce.Windows` | 共享 D3D11、WGC、DWM、Media Foundation 硬件编解码与窗口宿主 |

- **运行环境**：Windows x64、.NET 9、Windows 10 SDK `19041` 或更高版本；桌面/WebView 编码需要支持 D3D11 的硬件 H.264 编码器；Android GPU 帧需要 Windows 硬件 H.264 解码；WebView 需要已安装 WebView2 Evergreen Runtime。缺少对应 GPU 能力时会明确抛异常，不静默回退到 CPU 像素路径。
- **安装引用**（使用对应后端包即可，公共契约和 Windows 基础包会自动引入）：

```xml
<PropertyGroup>
  <TargetFramework>net9.0-windows10.0.19041.0</TargetFramework>
  <PlatformTarget>x64</PlatformTarget>
</PropertyGroup>
<ItemGroup>
  <PackageReference Include="Moirce.Desktop" Version="0.2.0" />
</ItemGroup>
```

---

## 核心 API：`IGameSession`

所有后端均通过 `IGameBackend<TLaunch>.LaunchAsync(...)` 返回统一的 `IGameSession`（实现 `IAsyncDisposable`）：

| 成员 | 用途 | 生命周期与说明 |
| --- | --- | --- |
| `Capabilities` | 查询能力与语义 | 包含 `BackgroundCapture`、`BackgroundInput`、输入类型标记及注意事项 |
| `Presentation` | 当前前后台状态 | `PresentationMode.Foreground` 或 `Background` |
| `CaptureFrameAsync` | 获取单帧 GPU 纹理 | 返回调用方拥有的 `GameFrame`，使用完毕后必须 `Dispose` |
| `StreamFramesAsync` | 持续获取最新 GPU 纹理流 | 适合视觉识别与自动化主循环；Android 复用设备编码器与 GPU 解码器并丢弃过期帧 |
| `StartVideoAsync` | 显式启停 H.264 编码流 | 返回 `IVideoStream`，通过 `ReadPacketsAsync` 读取，调用 `StopAsync` / `DisposeAsync` 停止 |
| `StreamVideoAsync` | 惰性枚举 H.264 编码包 | `await foreach` 消费 `VideoPacket`；需要显式启停控制时优先用 `StartVideoAsync` |
| `CreateVideoWindowAsync` | 创建预览窗口或原生嵌入宿主 | 返回 `IVideoWindow`，支持 `GpuPreview` 与 `EmbedNativeWindow` |
| `SetPresentationAsync` | 切换前后台 | 具体行为由各后端决定（见下文后端说明） |
| `SendInputAsync` | 注入统一输入事件 | 支持 `PointerInput`、`ScrollInput`、`KeyInput`、`TextInput` |
| `GetExtension<T>` | 获取后端专用扩展接口 | 获取桌面消息、ADB、WebView 脚本等后端特有能力 |

---

## API 使用示例

### 1. 持续采集 GPU 帧（自动化主循环）

视觉推理/图像识别推荐直接使用 `StreamFramesAsync`，无需经过 H.264 编解码（Android 下由设备端与电脑端各保持单个共享编/解码器，并始终只保留最新帧）：

```csharp
using Moirce;
using Moirce.Desktop;

await using IGameSession game = await new DesktopBackend().LaunchAsync(
    new DesktopLaunchOptions(@"D:\Games\Game.exe", ["--windowed"]));

using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
await foreach (GameFrame frame in game.StreamFramesAsync(framesPerSecond: 60, stop.Token))
{
    using (frame)
    {
        // frame.Texture: 借用的 ID3D11Texture2D*（不要手动 Marshal.Release）
        // frame.Device:  对应的 ID3D11Device*
        // 根据 frame.Format / frame.SubresourceIndex / frame.Width / frame.Height 提交 GPU 计算，
        // 等待 GPU 使用完成后退出 using 块释放租约。
    }
}
```

若只需偶发抓一帧，可调用 `CaptureFrameAsync`：

```csharp
using GameFrame snapshot = await game.CaptureFrameAsync();
```

### 2. 硬件 H.264 编码流

需要录制或远程推流时使用 `StartVideoAsync`（也可与预览窗口同时运行）：

```csharp
await using IVideoStream video = await game.StartVideoAsync(
    new VideoOptions(FramesPerSecond: 30, Bitrate: 8_000_000, KeyFrameInterval: 60));

int count = 0;
await foreach (VideoPacket packet in video.ReadPacketsAsync())
{
    // packet.Data 是独立拥有的 Annex B 压缩访问单元，可在下一次迭代后继续持有
    if (++count == 120) break;
}
await video.StopAsync();
```

### 3. 输入注入与前后台切换

```csharp
// 鼠标左键点击与拖拽
await game.SendInputAsync(new PointerInput(PointerPhase.Down, 120, 80, PointerButton.Left));
await game.SendInputAsync(new PointerInput(PointerPhase.Move, 300, 180, PointerButton.Left));
await game.SendInputAsync(new PointerInput(PointerPhase.Up, 300, 180, PointerButton.Left));

// 滚轮、按键与文本
await game.SendInputAsync(new ScrollInput(300, 180, DeltaX: 0, DeltaY: 120));
await game.SendInputAsync(new KeyInput("Space", KeyPhase.Press));
await game.SendInputAsync(new TextInput("Hello"));

// 需要人工接管时切到前台，结束后还原
try
{
    await game.SetPresentationAsync(PresentationMode.Foreground);
}
finally
{
    await game.SetPresentationAsync(PresentationMode.Background);
}
```

### 4. GPU 预览与原生窗口嵌入

`CreateVideoWindowAsync` 支持两种模式：
- `VideoWindowMode.GpuPreview`（默认）：同设备纹理经 GPU 视频处理器缩放/颜色转换后输出到 DXGI SwapChain（可传入 `ParentWindow` 嵌入自己的 WinForms/WPF 容器，传 `0` 则创建独立窗口）。
- `VideoWindowMode.EmbedNativeWindow`：直接将目标 HWND 作为子窗口嵌入到宿主容器（无额外采集与编码），关闭或释放时自动还原其父窗口、样式与位置。

```csharp
// 独立 GPU 预览窗口
await using IVideoWindow preview = await game.CreateVideoWindowAsync(
    new VideoWindowOptions(Width: 960, Height: 540, Title: "Game Preview"));
await preview.ResizeAsync(1280, 720);

// 或将普通窗口/WebView 嵌入自有容器 HWND
await using IVideoWindow embedded = await game.CreateVideoWindowAsync(
    new VideoWindowOptions(ParentWindow: containerHwnd, Mode: VideoWindowMode.EmbedNativeWindow, Width: 960, Height: 540));
```

---

## 各后端用法与扩展接口

### `DesktopBackend`（隔离桌面）

启动独立 Windows Desktop 并托管进程树（释放会话时终止进程并切回原桌面）：

```csharp
using Moirce.Desktop;

await using var session = await new DesktopBackend().LaunchAsync(
    new DesktopLaunchOptions(@"D:\Games\Game.exe", ["--windowed"], WorkingDirectory: @"D:\Games"));

var desktop = session.GetExtension<IIsolatedDesktopExtension>()!;
// desktop.DesktopName / desktop.OriginalDesktopName / desktop.WindowHandle / desktop.ProcessId
await desktop.SendWindowMessageAsync(0x0112, 0xF020);
```

### `WindowBackend`（普通窗口 / 模拟器）

枚举并附着当前桌面的已有窗口，或启动新进程（附着模式不会结束外部进程）：

```csharp
using Moirce.Desktop;

IReadOnlyList<NativeWindowInfo> windows = WindowBackend.ListWindows();
var target = windows.First(w => w.Title.Contains("MuMu"));

await using var session = await new WindowBackend().LaunchAsync(
    new WindowLaunchOptions(WindowHandle: target.Handle));

var native = session.GetExtension<INativeWindowExtension>()!;
// native.WindowHandle / native.OwnsProcess
```

- 对模拟器场景，推荐 **画面走 `WindowBackend`（WGC GPU 采集或原生嵌入）+ 触控/应用管理走 `AndroidBackend`（仅用输入与扩展接口时不会开启设备视频）**。

### `AndroidBackend`（真机 / 模拟器 ADB）

内置 ADB 与轻量级设备服务（通过 `app_process` 运行，无需安装 APK 或 root）：

```csharp
using Moirce.Android;

var backend = new AndroidBackend();
IReadOnlyList<AndroidDevice> devices = await backend.Adb.ListDevicesAsync();
// 无线调试按需配对/连接：
// await backend.Adb.PairAsync("192.168.1.2:37123", "123456");
// await backend.Adb.ConnectAsync("192.168.1.2:5555");

await using var phone = await backend.LaunchAsync(
    new AndroidLaunchOptions(Serial: devices.Single(d => d.State == "device").Serial, PackageName: "com.example.game"));

var android = phone.GetExtension<IAndroidDeviceExtension>()!;
AndroidDeviceStatus status = await android.GetDeviceStatusAsync();
TimeSpan rtt = await android.PingAsync();
await android.TapAsync(540, 1200);
await android.SwipeAsync(540, 1500, 540, 600, milliseconds: 250);
```

- 同一个 `AndroidBackend` 会话共享一个设备编码器与按需开启的电脑端 GPU 解码器；若需更改 `VideoOptions`，需先停止当前所有活动视频消费者；屏幕旋转后需重启视频流。
- `SetPresentationAsync(PresentationMode.Background)` 会发送 `HOME` 键；Android 后台切出可能导致部分游戏暂停，且捕获画面跟随设备当前显示内容。

### `WebViewBackend`（WebView2）

```csharp
using Moirce.WebView;

await using var web = await new WebViewBackend().LaunchAsync(
    new WebViewLaunchOptions(Address: new Uri("https://example.com"), Width: 1280, Height: 720));

await web.SendInputAsync(new TextInput("你好"));

var webExt = web.GetExtension<IWebViewExtension>()!;
await webExt.NavigateAsync(new Uri("https://example.com/game"));
string title = await webExt.ExecuteScriptAsync("document.title");
string metrics = await webExt.DevToolsAsync("Performance.getMetrics", "{}");
```

---

## GPU 资源与生命周期约束

- **纹理所有权**：`GameFrame.Texture` 与 `GameFrame.Device` 均为借用指针，仅在当前 `GameFrame` 未 `Dispose` 前有效，禁止对其调用 `Marshal.Release`。
- **尺寸与格式**：Desktop / WebView 输出 `GpuPixelFormat.Bgra8`；Android 输出 `GpuPixelFormat.Nv12`（底层纹理可能包含硬件对齐填充，采样请以 `frame.Width` / `frame.Height` 为有效区域）。
- **并发快照上限**：Desktop（DWM）与 WebView / Window（WGC）同一时刻最多允许持有 **3 帧**未释放的 `GameFrame`；用完后应立即 `Dispose`，避免耗尽帧池。
- **编码包所有权**：`VideoPacket.Data` 为独立的压缩字节切片，在进入下一帧枚举后依然安全有效。

---

## 从源码构建与测试

```powershell
# 编译解决方案与打包本地 NuGet
dotnet build Moirce.sln -c Release
dotnet pack Moirce.sln -c Release --no-build -o artifacts/packages

# 运行示例
dotnet run --project samples/Moirce.Sample -c Release -- windows
dotnet run --project samples/Moirce.Sample -c Release -- preview web
dotnet run --project samples/Moirce.Sample -c Release -- android

# 运行集成验证
dotnet run --project tools/Moirce.Verification -c Release --no-build -- --verify-core
dotnet run --project tools/Moirce.Verification -c Release --no-build -- --verify
dotnet run --project tools/Moirce.Verification -c Release --no-build -- --verify-input
dotnet run --project tools/Moirce.Verification -c Release --no-build -- --verify-web
dotnet run --project tools/Moirce.Verification -c Release --no-build -- --verify-display
dotnet run --project tools/Moirce.Verification -c Release --no-build -- --verify-window
```

若修改了设备端 Java 源码 `device/Moirce.Device/src/io/moirce/DeviceService.java`，需先执行构建脚本更新 DEX JAR 与校验哈希：

```powershell
.\device\Moirce.Device\build.ps1 -JavaHome "<JDK目录>" -AndroidSdk "<Android SDK目录>"
```
