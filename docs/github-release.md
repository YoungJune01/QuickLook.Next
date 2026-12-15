# GitHub 发布与更新

## 首次安装与升级

在 Windows x64（Windows 10 1809 或更新版本）上，从本维护版 Releases 下载并运行
`QuickLook.Next-Setup-<版本>-win-x64.exe`。安装包包含应用运行时，不需要单独部署 .NET、
Visual C++ 运行时或信任证书。安装向导可选简体中文或 English。
安装范围为当前用户，默认位置为
`%LOCALAPPDATA%\Programs\QuickLook Next`。可在安装向导的目录页直接修改路径或点「浏览」，
选择当前用户可写的目录。未签名的 EXE 可能显示 SmartScreen 或未知发布者警告，
也可能被企业设备策略阻止。应从本仓库发布页下载，可与同版本 `.exe.sha256` 核对。

升级时运行新版 Setup。目录页默认填入上次的安装位置，保留该路径即可覆盖升级。
如果旧版正在占用安装目录中的文件，在向导中同意自动关闭应用后，安装器会将其关闭再继续，
手动运行 Setup 时不会自动重启应用。选择新目录不会搬迁旧安装；安装与卸载不删除用户设置。
从便携版切换时，先退出便携版并关闭旧便携版的开机自启。安装版不自动导入便携版 `Data/`，
可保留该目录作为备份。

## 维护者发布流程

1. 用 `tools/set-version.ps1 -Version X.Y.Z` 提升 `VERSION`，版本应高于已发布的稳定版本。
2. 提交并推送 `main` 后，在 **Actions → Release → Run workflow** 选择 `main`；稳定发版也可使用
   保留的 `release:` 提交前缀。普通提交不触发发布。
3. 工作流审计依赖，构建并测试，然后从同一已验证负载生成 Setup EXE 和便携 ZIP。
   它测试安装、应用本地运行时、预览宿主、覆盖安装和卸载，检查 SHA-256 并生成 `update.json`。
   上传成功后才将 GitHub Release 草稿发布为 Latest。不会覆盖已发布的资产，也不需要签名密钥。

本地可用 `pwsh -File build.ps1 -Package`，或通过 `pwsh -File tools/release.ps1` 运行完整校验和打包。
两者输出到 `artifacts/`。显式传 `-Install` 给 `build.ps1` 会交互打开 Setup；默认不安装。
如需复用工作流的 Inno Setup 6.7.4，可运行
`tools/install-inno-compiler.ps1 -Destination <新目录>`，并将其输出的 `ISCC.exe` 路径赋给 `$env:INNO_ISCC`。
Inno Setup 只用于编译和生成自解压安装器；目标电脑不安装编译器。打包还需要 VS Build Tools 中的
Visual C++ x64 可再发行文件。应用和预览宿主使用包内的 .NET，不改变系统级运行时或环境变量。

安装包烟测覆盖两种语言、自定义目录、原位升级和卸载。要验证运行中的旧版能自动退出，
在未安装且未运行 QuickLook Next 的交互式测试账户中，执行
`tools/test-installer-smoke.ps1 -InstallerPath <Setup.exe> -ExerciseRunningUpgrade`。

## 本机最终产物的固定目录

本仓库从 `1.1.0` 开始使用独立版本号。内部程序集名称和原有设置路径保持兼容。

GitHub Actions 的 `artifacts/` 是构建中间目录。本机将正式 Release 的 ZIP 和同名
`.zip.sha256` 下载到一起后，运行以下命令集中保存最终产物：

```powershell
pwsh -NoProfile -File tools/save-portable-release.ps1 -ArchivePath <下载的便携ZIP路径>
```

默认固定位置为源码目录旁的 `QuickLook.Next-Releases/`，可用 `-OutputDirectory` 指定其他位置：

```text
QuickLook.Next-Releases/
  Start.cmd                 固定启动入口，指向当前保存的版本
  README.txt                当前版本和使用说明
  current.json              当前版本、源码提交及 ZIP 校验值
  v1.1.0/
    QuickLook.Next-1.1.0-portable-win-x64.zip
    QuickLook.Next-1.1.0-portable-win-x64.zip.sha256
    QuickLook.Next-1.1.0-portable-win-x64/
      Start.cmd
      App/  Runtime/  Data/  Licenses/
```

保存脚本核对 ZIP 校验值、维护版身份、版本、完整文件清单及包内空 Data；
验证通过后才更新固定启动入口。每个版本单独保存，重复保存同一版本会拒绝覆盖，
保护已有设置。升级前从托盘退出旧版，按需复制旧版 `Data/` 到新版；分发时使用原始 ZIP。

## 更新源

检查更新使用 `src/QuickLook.Next.Core/ProjectRepository.cs` 配置的本仓库 GitHub Releases。
应用启动约 30 秒后检查一次，常驻时每 24 小时再检查；后台遇到离线或数据错误不会弹窗。
设置 → 关于仍可手动检查。安装版发现带 Setup 资产的兼容版本后，先由用户确认下载；软件按声明的
大小和 SHA-256 验证文件。用户再次确认「重启并安装」后，Setup 等待旧应用退出，在原有安装目录覆盖，
成功后重新打开应用，不重启 Windows。失败时也可通过发布页手动下载安装包。
元数据固定本仓库、版本、标签和资产名；下载仅使用 HTTPS 的 GitHub 发布地址及允许的 GitHub 资产 CDN，
并限制大小和超时。`update.json` 保留旧客户端可读的便携 ZIP 字段，新版从额外的 `installer` 字段获取 Setup。
便携版和未注册的运行副本仍使用发布页，不会被安装版就地覆盖。
