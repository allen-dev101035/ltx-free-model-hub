# 立方米（Cubic Meter）

立方米是一款 Windows 桌面工作台，用于管理兼容的本地 `lfmh` 模型网关。应用内置蓝色立方体图标，主题为蓝色；运行时不会弹窗或通知，可最小化到托盘后台运行，网关会在启动时自动拉起。

## 官网与下载

- 官网：https://allen-dev101035.github.io/ltx-free-model-hub/
- 下载页：https://allen-dev101035.github.io/ltx-free-model-hub/download/
- 版本发布：https://github.com/allen-dev101035/ltx-free-model-hub/releases

Windows x64 ZIP 作为 GitHub Release 资产发布。压缩包是自包含的 .NET 8 WPF 应用，并附带独立的 `lfmh` 网关（`lfmh.exe`），应用目录或 PATH 中均可找到；无需额外安装 Python 即可使用。应用启动时会自动检查/启动本地网关，界面操作不会弹窗。

## 从源码构建

```powershell
dotnet publish LfmhUi.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o publish
```

在 Windows 10/11 x64 上运行 `publish\LfmhUi.exe`。应用会将配置和网关访问 Key 的哈希保存在当前用户的 `.lfmh` 目录中。

## 发布流程

推送 `v1.0.0` 这样的版本标签后，Windows Release 工作流会构建自包含应用、打包为 `LfmhUi-win-x64.zip` 并上传到 GitHub Release。`ltx-free-model-hub` 分支中 `site\` 的变更会自动部署到 GitHub Pages。
