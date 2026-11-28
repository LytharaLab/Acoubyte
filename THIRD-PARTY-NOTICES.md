# 第三方组件声明

Acoubyte 的 Windows 发布包包含下列第三方组件。各组件的完整许可证文本保存在 [`third-party/licenses/`](third-party/licenses/)，发布包中也会携带该目录。

> 本清单对应 `dotnet publish .\Acoubyte\Acoubyte.csproj -c Release -r win-x64 --self-contained false` 的输出。构建与测试专用组件不随发布包分发，列在文末。

## 随发布包分发的组件

| 组件 | 版本 | 许可证 | 版权 / 说明 | 许可证文本 |
| --- | --- | --- | --- | --- |
| Avalonia 及其子包（Avalonia、Avalonia.Desktop、Avalonia.Win32、Avalonia.Skia、Avalonia.Themes.Fluent、Avalonia.FreeDesktop、Avalonia.FreeDesktop.AtSpi、Avalonia.X11、Avalonia.Native、Avalonia.HarfBuzz、Avalonia.Remote.Protocol） | 12.1.4 | MIT | Copyright 2013–2026 The AvaloniaUI Project | [MIT-Avalonia.txt](third-party/licenses/MIT-Avalonia.txt) |
| Avalonia.Angle.Windows.Natives（ANGLE） | 2.1.27548.20260419 | BSD-3-Clause | Copyright 2018 The ANGLE Project Authors | [BSD-3-Clause-ANGLE.txt](third-party/licenses/BSD-3-Clause-ANGLE.txt) |
| BouncyCastle.Cryptography | 2.7.0 | MIT | Copyright (c) 2000–2026 The Legion of the Bouncy Castle Inc. | [MIT-BouncyCastle.txt](third-party/licenses/MIT-BouncyCastle.txt) |
| HarfBuzzSharp、HarfBuzzSharp.NativeAssets.Win32 | 8.3.1.3 | MIT（托管绑定）；Old MIT（HarfBuzz 原生库） | © Microsoft Corporation；HarfBuzz 版权见许可证文本 | [MIT-HarfBuzzSharp.txt](third-party/licenses/MIT-HarfBuzzSharp.txt)、[Old-MIT-HarfBuzz.txt](third-party/licenses/Old-MIT-HarfBuzz.txt)、[Unicode-License.txt](third-party/licenses/Unicode-License.txt) |
| MicroCom.Runtime | 0.11.6 | MIT | Copyright (c) 2021 Nikita Tsukanov | [MIT-MicroCom.Runtime.txt](third-party/licenses/MIT-MicroCom.Runtime.txt) |
| Microsoft.Data.Sqlite、Microsoft.Data.Sqlite.Core | 10.0.8 | MIT | © Microsoft Corporation | [MIT-Microsoft.Data.Sqlite.txt](third-party/licenses/MIT-Microsoft.Data.Sqlite.txt) |
| NAudio.Core、NAudio.Wasapi | 2.2.1 | MIT | © Mark Heath 2023 | [MIT-NAudio.txt](third-party/licenses/MIT-NAudio.txt) |
| SkiaSharp、SkiaSharp.NativeAssets.Win32 | 3.119.4 | MIT（托管绑定）；BSD-3-Clause（Skia 原生库） | © Microsoft Corporation；Skia 版权见许可证文本 | [MIT-SkiaSharp.txt](third-party/licenses/MIT-SkiaSharp.txt)、[BSD-3-Clause-Skia.txt](third-party/licenses/BSD-3-Clause-Skia.txt) |
| SQLitePCLRaw.bundle_e_sqlite3、SQLitePCLRaw.core、SQLitePCLRaw.lib.e_sqlite3、SQLitePCLRaw.provider.e_sqlite3 | 2.1.14 | Apache-2.0 | Copyright 2014–2024 SourceGear, LLC | [Apache-2.0-SQLitePCLRaw.txt](third-party/licenses/Apache-2.0-SQLitePCLRaw.txt) |
| SQLite（`e_sqlite3.dll`） | 3.54.0 | Public Domain | SQLite 作者已将其贡献到公有领域 | [Public-Domain-SQLite.txt](third-party/licenses/Public-Domain-SQLite.txt) |
| System.Security.Cryptography.ProtectedData | 4.4.0 | MIT | © .NET Foundation and Contributors | [MIT-ProtectedData.txt](third-party/licenses/MIT-ProtectedData.txt) |
| Tmds.DBus.Protocol | 0.94.1 | MIT | Copyright (c) Tom Deseyn | [MIT-Tmds.DBus.Protocol.txt](third-party/licenses/MIT-Tmds.DBus.Protocol.txt) |

### 随包分发的原生库

| 原生库 | 来源 | 许可证 |
| --- | --- | --- |
| `libSkiaSharp.dll` | SkiaSharp 3.119.4，内含 Skia | BSD-3-Clause（Skia）与 MIT（SkiaSharp 绑定） |
| `libHarfBuzzSharp.dll` | HarfBuzzSharp 8.3.1.3，内含 HarfBuzz | Old MIT（HarfBuzz）与 Unicode License（Unicode 数据） |
| `av_libglesv2.dll` | Avalonia.Angle.Windows.Natives | BSD-3-Clause（ANGLE） |
| `e_sqlite3.dll` | SQLitePCLRaw.lib.e_sqlite3 2.1.14，SQLite 3.54.0 | Public Domain |

`libSkiaSharp.dll` 的 Skia 构建还包含 Skia 自身的第三方依赖（图像编码、压缩、字体等），这些组件保留各自许可证；完整信息以 Skia 与 SkiaSharp 上游仓库为准。

## 构建与测试专用组件

以下组件只用于构建或测试，**不随发布包分发**。

| 组件 | 版本 | 许可证 | 用途 |
| --- | --- | --- | --- |
| StyleCop.Analyzers | 1.4.47-beta | MIT | 构建时静态分析 |
| Avalonia.BuildServices | 11.3.2 | MIT | Avalonia 构建工具 |
| Microsoft.NET.Test.Sdk | 18.8.1 | MIT | 测试宿主 |
| Microsoft.CodeCoverage、Microsoft.TestPlatform.ObjectModel、Microsoft.TestPlatform.TestHost | 18.8.1 | MIT | 测试与代码覆盖率 |
| xunit、xunit.assert、xunit.core、xunit.extensibility.core、xunit.extensibility.execution、xunit.abstractions、xunit.analyzers、xunit.runner.visualstudio | 2.9.3 / 2.0.3 / 1.18.0 / 3.1.5 | Apache-2.0 | 单元测试 |
| FFmpeg、libopus | 由开发者本机提供 | 各自许可证 | 语音编解码模拟测试，不随发布包分发 |

## 其他说明

- .NET 10 Desktop Runtime 由用户自行安装，本仓库不重分发 .NET 运行时。
- 若重新分发本应用的发布包，请一并保留 `LICENSE`、`THIRD-PARTY-NOTICES.md` 和 `third-party/licenses/`。
- 本清单按发布包实际包含的 NuGet 包和原生库整理；依赖升级后应同步更新版本号与许可证文本。
