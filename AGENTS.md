# FastDM 项目开发与发布规范

## 当前版本号

- **当前版本**：`1.0.0.261128`

## 版本号规则（必须严格遵守）

1. 版本号格式为 `主版本.次版本.修订版本.日期`（`MAJOR.MINOR.PATCH.yymmdd`），例如 `1.0.0.261128`。
   - 后六位数字为发布日期，格式为 `yymmdd`（如 `261128` 表示 2026 年 11 月 28 日）。
2. **每次作出任何代码或功能修改后**：
   - 必须将 **第三位版本号（`PATCH`）加 1**，并将后六位更新为当前日期 `yymmdd`（例如 `1.0.0.261128` → `1.0.1.261128`）。
   - **未经用户明确要求，严禁修改前两位版本号（`MAJOR.MINOR`）**。
   - 同步更新本文件（`AGENTS.md`）中的“当前版本”记录与 `installer/FastDM.iss`、`installer/build-installer.ps1` 中的默认版本号。

## 打包与发行版发布流程（每次修改后必做）

1. 运行自动化测试确认全部通过：
   ```powershell
   dotnet run --project FastDM.Tests\FastDM.Tests.csproj -c Debug
   ```
2. 使用 Inno Setup 打包 Windows 安装程序：
   ```powershell
   powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 -Version <新版本号>
   ```
   产物位于 `dist\FastDM-Setup-<新版本号>.exe`。
3. 提交修改并推送到 GitHub：
   ```powershell
   git add .
   git commit -m "chore: bump version to <新版本号>"
   git push origin main
   ```
4. 使用 GitHub CLI 将安装程序发布为新的 GitHub Release：
   ```powershell
   gh release create v<新版本号> dist\FastDM-Setup-<新版本号>.exe --title "FastDM v<新版本号>" --notes "<本次更新说明>"
   ```
