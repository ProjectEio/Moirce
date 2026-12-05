# Moirce

D3D11 GPU 帧采集、硬件 H.264 编解码与后台输入控制 SDK，支持隔离桌面、普通窗口 / 模拟器、Android 与 WebView2。

## 包与环境

| 包 | 用途 |
| --- | --- |
| `Moirce.Desktop` | `DesktopBackend`（隔离桌面 + DWM）、`WindowBackend`（普通窗口 + WGC） |
| `Moirce.Android` | `AndroidBackend`（内嵌 ADB `37.0.3`、多通道传输与 DXVA 解码） |
| `Moirce.WebView` | `WebViewBackend`（WebView2 + WGC + CDP） |
| `Moirce.Abstractions` | 契约定义（`IGameBackend<T>`、`IGameSession`、`GameFrame`、`GameInput`） |
| `Moirce.Windows` | D3D11 / WGC / DWM / Media Foundation 公共实现 |

- 要求：Windows x64、.NET 9、Windows SDK `19041+`、支持 D3D11 的硬件 H.264 编解码、WebView2 Runtime。缺失 GPU 能力直接抛 `CapabilityUnavailableException`。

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

| 成员 | 用途 |
| --- | --- |
| `Capabilities` | 返回能力标记（`BackgroundCapture`、`BackgroundInput`、输入类型支持） |
| `Presentation` | 当前状态：`Foreground` 或 `Background` |
| `CaptureFrameAsync` | 抓取单帧 `GameFrame`（使用后必须 `Dispose`） |
| `StreamFramesAsync` | 持续输出最新 `GameFrame` |
| `StartVideoAsync` / `StreamVideoAsync` | 硬件 H.264 Annex B 编码流 |
| `CreateVideoWindowAsync` | `GpuPreview`（DXGI 渲染窗口）或 `EmbedNativeWindow`（嵌入外部 HWND） |
| `SetPresentationAsync` | 切换前后台模式 |
| `SendInputAsync` | 注入 `PointerInput`、`ScrollInput`、`KeyInput`、`TextInput` |
| `GetExtension<T>` | 获取后端扩展接口 |

### 1. GPU 帧采集与视频流

```csharp
using Moirce;
using Moirce.Desktop;

await using IGameSession game = await new DesktopBackend().LaunchAsync(
    new DesktopLaunchOptions(@"D:\Games\Game.exe", ["--windowed"]));

// 抓取单帧并尽快 Dispose 释放帧池名额（DWM / WGC 上限为 3 帧并发持有）
using (GameFrame frame = await game.CaptureFrameAsync())
{
    // frame.Texture / frame.Device 为借用 D3D11 指针，禁止手动 Marshal.Release
    // Desktop/WebView 输出 Bgra8；Android 输出 Nv12（按 frame.Width x Height 采样）
}

// 持续采集最新帧，用于识别主循环
using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
await foreach (GameFrame frame in game.StreamFramesAsync(framesPerSecond: 60, stop.Token))
{
    using (frame) { /* 提交 GPU 计算 */ }
}

// 显式启停 H.264 编码流（与 StreamFramesAsync / 预览互不阻塞）
await using IVideoStream video = await game.StartVideoAsync(
    new VideoOptions(FramesPerSecond: 30, Bitrate: 8_000_000, KeyFrameInterval: 60));
await foreach (VideoPacket packet in video.ReadPacketsAsync(stop.Token))
{
    // packet.Data 为独立字节切片，离开迭代后仍有效
}
await video.StopAsync();
```

### 2. 输入与显示窗口

```csharp
// 统一输入（Android 额外支持 PointerKind.Touch 与 PointerId 0..9）
await game.SendInputAsync(new PointerInput(PointerPhase.Down, 120, 80, PointerButton.Left));
await game.SendInputAsync(new PointerInput(PointerPhase.Up, 120, 80, PointerButton.Left));
await game.SendInputAsync(new ScrollInput(120, 80, DeltaX: 0, DeltaY: 120));
await game.SendInputAsync(new KeyInput("Space", KeyPhase.Press));
await game.SendInputAsync(new TextInput("Hello"));

// 创建独立 GPU 预览窗口（传入 ParentWindow 可嵌入 WinForms/WPF 容器）
await using IVideoWindow preview = await game.CreateVideoWindowAsync(
    new VideoWindowOptions(Width: 960, Height: 540, Mode: VideoWindowMode.GpuPreview));
await preview.ResizeAsync(1280, 720);
```

---

## 后端接口与扩展

### `DesktopBackend`（隔离桌面）

```csharp
using Moirce.Desktop;

await using var session = await new DesktopBackend().LaunchAsync(
    new DesktopLaunchOptions(@"D:\Games\Game.exe", ["--windowed"]));

var desktop = session.GetExtension<IIsolatedDesktopExtension>()!;
await desktop.SendWindowMessageAsync(0x0112, 0xF020);
await session.SetPresentationAsync(PresentationMode.Foreground); // 切入隔离桌面（关闭会话自动还原）
```

### `WindowBackend`（普通窗口 / 模拟器）

```csharp
using Moirce.Desktop;

NativeWindowInfo target = WindowBackend.ListWindows().First(w => w.Title.Contains("MuMu"));
await using var session = await new WindowBackend().LaunchAsync(
    new WindowLaunchOptions(WindowHandle: target.Handle)); // 附着模式不接管目标进程生命周期

// 原生嵌入：将目标 HWND 直接作为宿主子窗口，释放时自动还原位置与样式
await using var host = await session.CreateVideoWindowAsync(
    new VideoWindowOptions(ParentWindow: containerHwnd, Mode: VideoWindowMode.EmbedNativeWindow));
```

### `AndroidBackend`（真机 / 模拟器 ADB）

局域网可达时自动启用 UDP / 直连 TCP（输入与视频分通道，失败回落 ADB 多通道）；模拟器建议 `WindowBackend` 采图 + `AndroidBackend` 注入触控。

```csharp
using Moirce.Android;

var backend = new AndroidBackend();
IReadOnlyList<AndroidDevice> devices = await backend.Adb.ListDevicesAsync();
// await backend.Adb.ConnectAsync("192.168.1.2:5555");

await using var phone = await backend.LaunchAsync(
    new AndroidLaunchOptions(Serial: devices.Single(d => d.State == "device").Serial, PackageName: "com.example.game"));

var android = phone.GetExtension<IAndroidDeviceExtension>()!;
AndroidDeviceStatus status = await android.GetDeviceStatusAsync(); // 包含 Transport (udp/tcp/adb) 与 Encoder
TimeSpan rtt = await android.PingAsync();
await android.TapAsync(540, 1200);
await android.SwipeAsync(540, 1500, 540, 600, milliseconds: 250);
```

- 单会话共享设备编码器与 PC 端 DXVA 解码器；切换 `VideoOptions` 或设备旋转后需重新启动视频流。
- `SetPresentationAsync(PresentationMode.Background)` 发送 `HOME` 键。

### `WebViewBackend`（WebView2）

```csharp
using Moirce.WebView;

await using var web = await new WebViewBackend().LaunchAsync(
    new WebViewLaunchOptions(Address: new Uri("https://example.com"), Width: 1280, Height: 720));

var ext = web.GetExtension<IWebViewExtension>()!;
string title = await ext.ExecuteScriptAsync("document.title");
```

---

## 构建与验证

```powershell
# 编译与打包
dotnet build Moirce.sln -c Release
dotnet pack Moirce.sln -c Release --no-build -o artifacts/packages

# 集成验证
dotnet run --project tools/Moirce.Verification -c Release --no-build -- --verify-core
dotnet run --project tools/Moirce.Verification -c Release --no-build -- --verify
dotnet run --project tools/Moirce.Verification -c Release --no-build -- --verify-input
dotnet run --project tools/Moirce.Verification -c Release --no-build -- --verify-web
dotnet run --project tools/Moirce.Verification -c Release --no-build -- --verify-display
dotnet run --project tools/Moirce.Verification -c Release --no-build -- --verify-window
dotnet run --project tools/Moirce.Verification -c Release --no-build -- --verify-android
dotnet run --project tools/Moirce.Verification -c Release --no-build -- --verify-android-display
```

修改 [`DeviceService.java`](device/Moirce.Device/src/io/moirce/DeviceService.java) 后需重建 DEX JAR 与校验文件：

```powershell
.\device\Moirce.Device\build.ps1 -JavaHome "<JDK路径>" -AndroidSdk "<Android SDK路径>"
```
