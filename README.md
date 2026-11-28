# FastDM - IDM 风格高性能多线程下载器（C# / .NET 10 WPF）

原生 Windows 桌面多线程下载管理器，零第三方 NuGet 依赖，直接编译为原生 `.exe`。

## 核心亮点

- **原生高性能引擎（非 Python）**：基于 .NET 10 `SocketsHttpHandler` + `RandomAccess.WriteAsync` 无锁并发磁盘写入 + `ArrayPool<byte>` 零拷贝内存池，无 GIL 瓶颈，轻松跑满千兆带宽。
- **IDM 风格桌面界面**：
  - 顶部快捷工具栏（新建下载、开始/续传、暂停、全部暂停、删除、设置）+ 代理与浏览器接管状态徽章；
  - 左侧智能文件分类（全部、正在下载、已完成、压缩文件、程序软件、视频媒体、文档资料、其他）；
  - 底部 **IDM 风格多线程分块实时可视化条** 与每个线程的字节区间明细表、运行日志；
  - 任务列表持久化保存（`%LocalAppData%\FastDM\tasks.json`），关闭软件重开后保留全部记录与断点。
- **断点续传 & 断线自动重连**：支持随时暂停保存分块偏移、重开软件后一键续传；网络中断时自动从已写入的精确字节位置退避重连。
- **代理端口配置**：在“设置”中勾选启用代理并填写主机和端口（如 `127.0.0.1:7890`）即可。
- **浏览器自动接管（Chrome / Edge）**：内置本机 `127.0.0.1:16888` 桥接服务与 `browser_extension/` 扩展，自动拦截下载并携带 `Cookie` / `Referer` / `User-Agent`。

## 编译与运行

```bash
cd "d:\antigravity workspace\FastDM"

# 编译 Release 版本
dotnet build FastDM\FastDM.csproj -c Release

# 直接启动桌面程序
FastDM\bin\Release\net10.0-windows\FastDM.exe
```

## 安装浏览器接管插件

1. 启动 `FastDM.exe`（右上角显示 **浏览器接管: 127.0.0.1:16888**）。
2. 在 Chrome 打开 `chrome://extensions/`（或 Edge 打开 `edge://extensions/`），开启 **开发者模式**。
3. 点击 **加载已解压的扩展程序**，选择 `FastDM\browser_extension` 文件夹即可。

## 打包 Windows 安装程序

需要安装 [Inno Setup 6](https://jrsoftware.org/isinfo.php)（可用 `winget install -e --id JRSoftware.InnoSetup --scope user` 一键安装），然后运行：

```powershell
# 轻量安装包（约 1 MB，需本机已有 .NET 10 Desktop Runtime）
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1

# 独立安装包（内置 .NET 运行时，可在任意 Win10/11 电脑直接安装运行）
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 -SelfContained
```

生成的安装程序位于 `dist\FastDM-Setup-1.0.0.exe`，支持桌面快捷方式、开机自启、附带浏览器接管插件目录以及 Windows 控制面板标准卸载。

## 运行自动化测试

```bash
dotnet run --project FastDM.Tests\FastDM.Tests.csproj -c Release
```
