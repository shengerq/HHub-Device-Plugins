# VT3S MAX 1.0.14

`Lab/Hhub.Mouse.Lab.csproj` 是发布版的插件入口。根目录的 V1、原生 UI 和 Web 文件保留为历史实现参考。

使用对应版本的 Windows .NET SDK 和 MinGW-w64 编译器。先从 HHub 主体源码生成 SDK 包并放入本仓库的 `.packages`，再发布插件。

```powershell
../HHub/tools/Pack-Sdk.ps1 -OutputDirectory .packages
dotnet publish plugins/Hhub.Mouse/Lab/Hhub.Mouse.Lab.csproj -c Release -p:BatteryCompiler=g++
```

`Lab/assets` 中的四款 VT3S MAX 外观图取自雷柏 A HUB 网页驱动，并随插件构建输出。素材来源、协议和许可见 `THIRD-PARTY-NOTICES.md`。
