# LFMH（LTX Free Models Hub）

LFMH 是一款 Windows 桌面工作台，用于管理兼容的本地 `lfmh` 模型网关。

## 官网与下载

- 官网：https://allen-dev101035.github.io/ltx-free-model-hub/
- 下载页：https://allen-dev101035.github.io/ltx-free-model-hub/download/
- 版本发布：https://github.com/allen-dev101035/ltx-free-model-hub/releases

Windows x64 ZIP 作为 GitHub Release 资产发布。压缩包是自包含的 .NET 8 WPF 应用；独立的 `lfmh` 网关程序/包需要另行安装，并加入 `PATH`。

## 从源码构建

```powershell
dotnet publish LfmhUi.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o publish
```

在 Windows 10/11 x64 上运行 `publish\LfmhUi.exe`。应用会将配置和网关访问 Key 的哈希保存在当前用户的 `.lfmh` 目录中。

## 免费图片生成

桌面应用的“图片生成”页面使用 Pollinations Free API Classic（Sana，`free_sana`），无需账号或 API Key。每个 IP 约 45 秒限一张；图像缩放到 768 × 768 范围内并保持比例。用户点击生成后，提示词会发送给 Pollinations；生成结果只保留在当前会话中，用户可以主动选择保存。

## 发布流程

推送 `v1.0.0` 这样的版本标签后，Windows Release 工作流会构建自包含应用、打包为 `LfmhUi-win-x64.zip` 并上传到 GitHub Release。`ltx-free-model-hub` 分支中 `site\` 的变更会自动部署到 GitHub Pages。
