# Third-party notices

Original ADEAP work is offered under [Apache-2.0](LICENSE). Dependencies and incorporated material keep their own terms. Retain applicable notices when redistributing. This inventory covers the Windows development solution including test-only and alternate-platform packages. A source checkout does not contain the NuGet packages, Python wheels, Unity Editor, .NET runtime, model weights or provider services.

## Windows editor distribution

The portable Windows build includes the CPython 3.14.11 embeddable runtime.
Its license and bundled component notices are in `Engine/python/LICENSE.txt`.
The only modification to that runtime is the isolated import search path in
`python314._pth`. Python dependencies are installed under `Engine/python/Lib`
with their wheel metadata and license files. The .NET runtime license and notices
are in the package's `third_party/Microsoft.NETCore.App-<version>` directory.
The exact Python artifacts and SHA-256 values are listed in
[the portable runtime lock](tools/portable-runtime.lock.json).

## Included source

The MIT-licensed [json-everything subset](third_party/json-everything/README.md) is compiled here. See [copyright and permission](third_party/json-everything/LICENSE) and [upstream commits](third_party/json-everything/sources.json). It includes the upstream JSON Schema resources. The build uses no official precompiled JsonSchema.Net, JsonPointer.Net or Json.More.Net package. [Upstream binary terms, section 4](https://raw.githubusercontent.com/json-everything/json-everything/de5ef333009b20db9a7437b9e6433dfa9bb88d44/OSMFEULA.txt).

## NuGet dependencies

| Package | Version | Terms | Copyright or listed author | License and notices |
|---|---|---|---|---|
| [Avalonia.Angle.Windows.Natives](https://www.nuget.org/packages/Avalonia.Angle.Windows.Natives/2.1.27548.20260419) | 2.1.27548.20260419 | ANGLE | Copyright 2013-2026 © The AvaloniaUI Project | [text](third_party/notices/Avalonia.Angle.Windows.Natives-license.txt) |
| [Avalonia.AvaloniaEdit](https://www.nuget.org/packages/Avalonia.AvaloniaEdit/12.0.0) | 12.0.0 | MIT | Copyright 2017-2026 © The AvaloniaUI Project | [text](third_party/notices/MIT.txt) |
| [Avalonia.BuildServices](https://www.nuget.org/packages/Avalonia.BuildServices/11.3.2) | 11.3.2 | MIT | Copyright 2023-2025 © The AvaloniaUI Project | [text](third_party/notices/MIT.txt) |
| [Avalonia.Desktop](https://www.nuget.org/packages/Avalonia.Desktop/12.1.1) | 12.1.1 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | [text](third_party/notices/MIT.txt) |
| [Avalonia.Fonts.Inter](https://www.nuget.org/packages/Avalonia.Fonts.Inter/12.1.1) | 12.1.1 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | Inter OFL [text](third_party/notices/Inter-OFL.txt) · [text](third_party/notices/MIT.txt) |
| [Avalonia.FreeDesktop.AtSpi](https://www.nuget.org/packages/Avalonia.FreeDesktop.AtSpi/12.1.1) | 12.1.1 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | [text](third_party/notices/MIT.txt) |
| [Avalonia.FreeDesktop](https://www.nuget.org/packages/Avalonia.FreeDesktop/12.1.1) | 12.1.1 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | [text](third_party/notices/MIT.txt) |
| [Avalonia.HarfBuzz](https://www.nuget.org/packages/Avalonia.HarfBuzz/12.1.1) | 12.1.1 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | [text](third_party/notices/MIT.txt) |
| [Avalonia.Headless](https://www.nuget.org/packages/Avalonia.Headless/12.1.1) | 12.1.1 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | [text](third_party/notices/MIT.txt) |
| [Avalonia.Native](https://www.nuget.org/packages/Avalonia.Native/12.1.1) | 12.1.1 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | [text](third_party/notices/MIT.txt) |
| [Avalonia.Remote.Protocol](https://www.nuget.org/packages/Avalonia.Remote.Protocol/12.1.1) | 12.1.1 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | [text](third_party/notices/MIT.txt) |
| [Avalonia.Skia](https://www.nuget.org/packages/Avalonia.Skia/12.1.1) | 12.1.1 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | [text](third_party/notices/MIT.txt) |
| [Avalonia.Themes.Fluent](https://www.nuget.org/packages/Avalonia.Themes.Fluent/12.1.1) | 12.1.1 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | [text](third_party/notices/MIT.txt) |
| [Avalonia.Win32](https://www.nuget.org/packages/Avalonia.Win32/12.1.1) | 12.1.1 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | [text](third_party/notices/MIT.txt) |
| [Avalonia.X11](https://www.nuget.org/packages/Avalonia.X11/12.1.1) | 12.1.1 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | [text](third_party/notices/MIT.txt) |
| [Avalonia](https://www.nuget.org/packages/Avalonia/12.1.1) | 12.1.1 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | [text](third_party/notices/MIT.txt) |
| [CommunityToolkit.Mvvm](https://www.nuget.org/packages/CommunityToolkit.Mvvm/8.4.2) | 8.4.2 | MIT | (c) .NET Foundation and Contributors. All rights reserved. | [text](third_party/notices/CommunityToolkit.Mvvm-license.txt) · [text](third_party/notices/CommunityToolkit.Mvvm-notices.txt) |
| [HarfBuzzSharp.NativeAssets.Linux](https://www.nuget.org/packages/HarfBuzzSharp.NativeAssets.Linux/8.3.1.3) | 8.3.1.3 | MIT | © Microsoft Corporation. All rights reserved. | [text](third_party/notices/HarfBuzzSharp-license.txt) · [text](third_party/notices/HarfBuzzSharp.NativeAssets.Linux-notices.txt) |
| [HarfBuzzSharp.NativeAssets.WebAssembly](https://www.nuget.org/packages/HarfBuzzSharp.NativeAssets.WebAssembly/8.3.1.3) | 8.3.1.3 | MIT | © Microsoft Corporation. All rights reserved. | [text](third_party/notices/HarfBuzzSharp-license.txt) · [text](third_party/notices/HarfBuzzSharp.NativeAssets.Linux-notices.txt) |
| [HarfBuzzSharp.NativeAssets.Win32](https://www.nuget.org/packages/HarfBuzzSharp.NativeAssets.Win32/8.3.1.3) | 8.3.1.3 | MIT | © Microsoft Corporation. All rights reserved. | [text](third_party/notices/HarfBuzzSharp-license.txt) · [text](third_party/notices/HarfBuzzSharp.NativeAssets.Linux-notices.txt) |
| [HarfBuzzSharp.NativeAssets.macOS](https://www.nuget.org/packages/HarfBuzzSharp.NativeAssets.macOS/8.3.1.3) | 8.3.1.3 | MIT | © Microsoft Corporation. All rights reserved. | [text](third_party/notices/HarfBuzzSharp-license.txt) · [text](third_party/notices/HarfBuzzSharp.NativeAssets.Linux-notices.txt) |
| [HarfBuzzSharp](https://www.nuget.org/packages/HarfBuzzSharp/8.3.1.3) | 8.3.1.3 | MIT | © Microsoft Corporation. All rights reserved. | [text](third_party/notices/HarfBuzzSharp-license.txt) |
| [Humanizer.Core](https://www.nuget.org/packages/Humanizer.Core/3.0.10) | 3.0.10 | MIT | Copyright (c) .NET Foundation and Contributors | [text](third_party/notices/MIT.txt) |
| [MicroCom.Runtime](https://www.nuget.org/packages/MicroCom.Runtime/0.11.6) | 0.11.6 | MIT | Copyright 2021 © Nikita Tsukanov | [text](third_party/notices/MIT.txt) |
| [Microsoft.CodeCoverage](https://www.nuget.org/packages/Microsoft.CodeCoverage/17.12.0) | 17.12.0 | MIT | © Microsoft Corporation. All rights reserved. | [text](third_party/notices/Microsoft.CodeCoverage-notices.txt) · [text](third_party/notices/MIT.txt) |
| [Microsoft.NET.Test.Sdk](https://www.nuget.org/packages/Microsoft.NET.Test.Sdk/17.12.0) | 17.12.0 | MIT | © Microsoft Corporation. All rights reserved. | [text](third_party/notices/MIT.txt) |
| [Microsoft.TestPlatform.ObjectModel](https://www.nuget.org/packages/Microsoft.TestPlatform.ObjectModel/17.12.0) | 17.12.0 | MIT | © Microsoft Corporation. All rights reserved. | [text](third_party/notices/MIT.txt) |
| [Microsoft.TestPlatform.TestHost](https://www.nuget.org/packages/Microsoft.TestPlatform.TestHost/17.12.0) | 17.12.0 | MIT | © Microsoft Corporation. All rights reserved. | [text](third_party/notices/Microsoft.TestPlatform.TestHost-notices.txt) · [text](third_party/notices/MIT.txt) |
| [Newtonsoft.Json](https://www.nuget.org/packages/Newtonsoft.Json/13.0.1) | 13.0.1 | MIT | Copyright © James Newton-King 2008 | [text](third_party/notices/Newtonsoft.Json-license.txt) |
| [SkiaSharp.NativeAssets.Linux](https://www.nuget.org/packages/SkiaSharp.NativeAssets.Linux/3.119.4) | 3.119.4 | MIT | © Microsoft Corporation. All rights reserved. | [text](third_party/notices/HarfBuzzSharp-license.txt) · [text](third_party/notices/HarfBuzzSharp.NativeAssets.Linux-notices.txt) |
| [SkiaSharp.NativeAssets.WebAssembly](https://www.nuget.org/packages/SkiaSharp.NativeAssets.WebAssembly/3.119.4) | 3.119.4 | MIT | © Microsoft Corporation. All rights reserved. | [text](third_party/notices/HarfBuzzSharp-license.txt) · [text](third_party/notices/HarfBuzzSharp.NativeAssets.Linux-notices.txt) |
| [SkiaSharp.NativeAssets.Win32](https://www.nuget.org/packages/SkiaSharp.NativeAssets.Win32/3.119.4) | 3.119.4 | MIT | © Microsoft Corporation. All rights reserved. | [text](third_party/notices/HarfBuzzSharp-license.txt) · [text](third_party/notices/HarfBuzzSharp.NativeAssets.Linux-notices.txt) |
| [SkiaSharp.NativeAssets.macOS](https://www.nuget.org/packages/SkiaSharp.NativeAssets.macOS/3.119.4) | 3.119.4 | MIT | © Microsoft Corporation. All rights reserved. | [text](third_party/notices/HarfBuzzSharp-license.txt) · [text](third_party/notices/HarfBuzzSharp.NativeAssets.Linux-notices.txt) |
| [SkiaSharp](https://www.nuget.org/packages/SkiaSharp/3.119.4) | 3.119.4 | MIT | © Microsoft Corporation. All rights reserved. | [text](third_party/notices/HarfBuzzSharp-license.txt) |
| [Tmds.DBus.Protocol](https://www.nuget.org/packages/Tmds.DBus.Protocol/0.94.1) | 0.94.1 | MIT | Tom Deseyn | [text](third_party/notices/MIT.txt) |
| [xunit.abstractions](https://www.nuget.org/packages/xunit.abstractions/2.0.3) | 2.0.3 | Upstream license URL | James Newkirk,Brad Wilson | [text](third_party/notices/xunit.txt) |
| [xunit.analyzers](https://www.nuget.org/packages/xunit.analyzers/1.16.0) | 1.16.0 | Apache-2.0 | Copyright (C) .NET Foundation | [text](LICENSE) |
| [xunit.assert](https://www.nuget.org/packages/xunit.assert/2.9.2) | 2.9.2 | Apache-2.0 | Copyright (C) .NET Foundation | [text](LICENSE) |
| [xunit.core](https://www.nuget.org/packages/xunit.core/2.9.2) | 2.9.2 | Apache-2.0 | Copyright (C) .NET Foundation | [text](LICENSE) |
| [xunit.extensibility.core](https://www.nuget.org/packages/xunit.extensibility.core/2.9.2) | 2.9.2 | Apache-2.0 | Copyright (C) .NET Foundation | [text](LICENSE) |
| [xunit.extensibility.execution](https://www.nuget.org/packages/xunit.extensibility.execution/2.9.2) | 2.9.2 | Apache-2.0 | Copyright (C) .NET Foundation | [text](LICENSE) |
| [xunit.runner.visualstudio](https://www.nuget.org/packages/xunit.runner.visualstudio/3.0.0) | 3.0.0 | Apache-2.0 | Copyright (C) .NET Foundation | [text](LICENSE) |
| [xunit](https://www.nuget.org/packages/xunit/2.9.2) | 2.9.2 | Apache-2.0 | Copyright (C) .NET Foundation | [text](LICENSE) |

## Python dependencies

The following versions correspond to the [CI environment](requirements-lock.txt). Python versions below 3.13 may additionally resolve typing-extensions under the [PSF license](https://github.com/python/typing_extensions/blob/main/LICENSE).

| Distribution | Version | Terms | License |
|---|---|---|---|
| [attrs](https://pypi.org/project/attrs/25.4.0/) | 25.4.0 | MIT | [text](third_party/notices/attrs.txt) |
| [jsonschema](https://pypi.org/project/jsonschema/4.26.0/) | 4.26.0 | MIT | [text](third_party/notices/jsonschema.txt) |
| [jsonschema-specifications](https://pypi.org/project/jsonschema-specifications/2025.9.1/) | 2025.9.1 | MIT | [text](third_party/notices/jsonschema-specifications.txt) |
| [referencing](https://pypi.org/project/referencing/0.37.0/) | 0.37.0 | MIT | [text](third_party/notices/jsonschema-specifications.txt) |
| [rfc3339-validator](https://pypi.org/project/rfc3339-validator/0.1.4/) | 0.1.4 | MIT | [text](third_party/notices/rfc3339-validator.txt) |
| [six](https://pypi.org/project/six/1.17.0/) | 1.17.0 | MIT | [text](third_party/notices/six.txt) |
| [rfc8785](https://pypi.org/project/rfc8785/0.1.4/) | 0.1.4 | Apache-2.0 | [text](third_party/notices/rfc8785.txt) |
| [rpds-py](https://pypi.org/project/rpds-py/0.30.0/) | 0.30.0 | MIT | [text](third_party/notices/rpds-py.txt) |
