# Proxy Starter（代理启动器）

一个基于 **WPF (.NET 8)** 的 Windows 桌面代理启动器，支持 **Mihomo（Clash Meta）** 与 **sing-box** 双内核，提供订阅管理、节点热切换、批量延迟/下载测速、规则编辑、连接与流量监控、日志筛选、系统代理与 TUN 模式、托盘快捷控制及内置内核/软件更新功能。

> 本仓库仅包含 GUI 与管理逻辑源码，**不包含预编译内核二进制**。首次启动后可在 **Settings → 下载内核** 一键下载官方 `mihomo` / `sing-box` 内核（自动校验 SHA256），也可手动放置或浏览指定路径。

---

## 功能概览

- **双内核管理（Mihomo / sing-box）**
  - 启动/停止内核，绑定 Windows Job Object 防止应用异常退出后核心残留
  - 内置 GitHub Release 一键下载（支持代理/直连自动回退、SHA256 校验、自动识别 `x64`/`arm64`，安装到 `%LocalAppData%\ProxyStarter\runtime\`）
  - 节点与路由模式支持 Clash API 毫秒级热切换，避免全量重载断流
  - 单实例保护，重复启动自动唤起已有窗口
- **订阅管理（Profiles）**
  - 支持 Clash YAML（含 `proxies` / `proxy-providers` / `rule-providers` / `rules`）及 Base64 / 纯文本链接订阅
  - 支持协议：`ss://`（含 SIP002 plugin）、`ssr://`、`trojan://`、`vless://`（含 Reality）、`vmess://`、`hysteria://`、`hysteria2://`、`tuic://`、`anytls://`、`http(s)://`、`socks5://`、`v2rayn://`
  - 支持启用/禁用、定时自动更新、编辑订阅内容（先解析校验再写入）与自动热重载运行中的内核
- **节点管理（Nodes）**
  - 按订阅分组展示、搜索定位与按延迟排序
  - TCP 测试、Clash API 延迟批量测试（离线时复用单临时隔离核心，支持随时取消）与下载速度测试
- **VPN 与代理共存分流（VPN）**
  - 类 MotionPro 体验，支持多协议：**Array Networks SSL VPN（MotionPro 兼容，OpenConnect `--protocol=array`）**、**OpenConnect SSL VPN（AnyConnect / GlobalProtect / Fortinet / Pulse / Juniper / F5）**、**Windows 原生 SSTP / IKEv2 / L2TP-IPsec / PPTP**、**WireGuard（内核原生内置出站，支持导入 `.conf`）**、**OpenVPN**
  - **首次连接自动搜索并配置客户端核心**：连接 Array SSL / OpenConnect 或 OpenVPN 时自动扫描本机是否已有客户端，未找到则自动下载官方客户端并配置到 `%LocalAppData%\ProxyStarter\runtime\vpn\`（亦可在 VPN 页手动点击「检测 / 下载客户端」）
  - **真正与代理同时开启**：默认开启分流共存（Split-Tunnel），阻止 VPN 劫持 `0.0.0.0/0` 默认路由；仅将配置的内网域名与 CIDR 网段路由至 VPN，同时自动联动 Mihomo / sing-box 分流规则、内网 DNS（`nameserver-policy` / `dns-vpn`）、TUN 排除网段（`route-exclude-address`）与 Windows 系统代理绕过，避免 VPN 开启导致代理失效
  - 敏感凭据（密码 / IPsec PSK / WireGuard 私钥）均通过 Windows DPAPI（当前用户作用域）加密保存，不落盘明文
- **规则与分流（Rules）**
  - 支持 `Rule` / `Global` / `Direct` 三种路由模式
  - 支持自定义规则、订阅规则源与屏蔽网站（支持域名、IPv4/IPv6 CIDR），保存后自动热重载
- **连接与日志（Connections / Logs）**
  - 实时连接监控与单条/全部断开
  - 实时日志流 + 内核进程 stdout/stderr 错误捕获，支持关键词搜索、日志等级过滤、暂停与一键复制
- **安全与系统集成（Settings / Tray）**
  - 默认仅监听本机（`AllowLan = false`）并首次自动生成随机 `ApiSecret`
  - 独立的系统代理开关与崩溃恢复备份，支持 TUN 模式（自动引导管理员提权）
  - 托盘菜单支持快速启停、切换路由模式（Rule/Global/Direct）与搜索切换节点
  - 外观主题（Light / Dark / System）、Acrylic 透明度、中英双语、开机自启与 Velopack 更新

---

## 运行与开发环境

- **操作系统**：Windows 10 / 11
- **运行**：[.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)
- **开发/编译**：.NET 8 SDK + Visual Studio 2022 或 `dotnet` CLI

```bash
dotnet restore ProxyStarter.sln
dotnet build ProxyStarter.sln
dotnet test tests/ProxyStarter.Tests/ProxyStarter.Tests.csproj
dotnet run --project src/ProxyStarter.App/ProxyStarter.App.csproj
```

---

## 默认端口与数据位置

- Mixed / HTTP / SOCKS / API 默认端口：`7890` / `7891` / `7892` / `9090`
- 配置与订阅数据：`%AppData%\ProxyStarter`
- 日志目录：`%AppData%\ProxyStarter\logs`（自动 5MB 轮转）
- 通过应用下载的内核：`%LocalAppData%\ProxyStarter\runtime`

---

## 项目结构

```text
ProxyStarter.sln
src/
  ProxyStarter.App/
    Views/        # WPF 页面与托盘窗口
    ViewModels/   # MVVM 视图模型
    Services/     # 内核控制、配置生成、订阅解析、测速、监控与更新服务
    Models/       # 配置与数据模型
    Helpers/      # Windows Job Object、提权、DPI 与集合辅助类
    Resources/    # 中英双语资源与默认分流规则
tests/
  ProxyStarter.Tests/  # xUnit 单元测试
```
