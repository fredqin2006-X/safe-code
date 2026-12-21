# 第三方组件

Safe Code 自有源码采用 MIT 许可证。下列依赖保留其原有许可证，打包工具将依赖包内的 LICENSE / NOTICE 原文复制到便携包的 `licenses/`。

| 组件 | 用途 | 来源与许可 |
| --- | --- | --- |
| Claude Desktop 简体中文词库 1.4.28 | 支持外部词库的旧版 Claude Desktop 界面，原始 JSON 使用 gzip 压缩存放 | [javaht/claude-desktop-zh-cn 的固定版本](https://github.com/javaht/claude-desktop-zh-cn/blob/52168c19abeeca9b7de15cbd60b7bbd51349cb2b/resources/frontend-zh-CN.json)，MIT，Copyright © 2025 javaht |
| SSH.NET 2026.0.0 | SSH、SFTP、端口转发 | https://github.com/sshnet/SSH.NET ，MIT，Copyright © Renci 2010–2026 |
| BouncyCastle.Cryptography 2.7.0 | SSH 加密实现 | NuGet 包内原始许可证 |
| Microsoft.Extensions.Logging.Abstractions / DependencyInjection.Abstractions | 运行库依赖 | Microsoft，包内原始许可证 |
| Microsoft.Web.WebView2 1.0.4314.35 | Windows 应用界面宿主 | Microsoft，包内 LICENSE.txt（BSD 条款）与 NOTICE.txt |
| Microsoft.NETCore.App / WindowsDesktop.App 10.0 | 自包含运行时 | Microsoft / .NET contributors，运行时包内许可证及第三方说明 |

WebView2 Runtime 是 Microsoft 运行环境，不包含在源码仓库或便携包中。Windows 单 EXE 离线安装包附带微软官方签名的 Evergreen Standalone Installer，按微软 WebView2 再分发方式安装；其许可仍由 Microsoft 提供。远程桌面使用 Windows 自带的 Microsoft RDP Client Control，不重新分发 Windows 系统组件。

Ubuntu、XFCE、xrdp、Fcitx5、Google Chrome、Node.js、davfs2 和 nftables 在用户明确部署时从各自官方源安装，其许可证和账户条款由原厂提供。特别是 Google Chrome、Claude Code 的使用许可不由本项目的 MIT 许可证替代。

CloudCLI 1.37.13 从 npm 官方源安装。2026-12-22 的 Windows 定制版附带 CloudCLI 模型目录、续接、插话、停止和上下文补丁，按 AGPL-3.0-or-later 提供。[上游源码](https://github.com/siteboon/claudecodeui/tree/438cdbe6f30e29e7c877f4b5a97a09882f975d77) 对应 npm 的 gitHead。安装包 `licenses/` 和仓库 `third_party/` 包含 `cloudcli-AGPL-3.0.txt` 与 `cloudcli-1.37.13-source.patch`。在该提交上运行 `git apply` 应用源码补丁，安装锁定依赖，使用 `tsc -p server/tsconfig.json --sourceMap false` 和 `tsc-alias -p server/tsconfig.json` 构建。通过网络向其他用户提供修改版服务时，应一并向用户提供对应源代码的获取方式。

Net.Coffee 为可选 IP 情报来源，评分不是 Anthropic 官方结论。VPS 推荐入口保留 `sponsored` 链接属性，QQ 与 GitHub 入口不带该属性。

部署 Claude Code 时由目标 VPS 从 Anthropic 官方渠道下载对应架构的程序，并按官方清单校验 SHA-256。Claude Code 受 Anthropic 条款约束，用户通过原厂流程使用自己的账户或 API Key 授权。官方说明：https://code.claude.com/docs/en/legal-and-compliance

本机远程控制完整测试包附带 Microsoft PowerShell/Win32-OpenSSH 的未修改 OpenSSH-Win64.zip，版本 10.4.0.0p1-Preview，官方来源：https://github.com/PowerShell/Win32-OpenSSH/releases/tag/10.4.0.0p1-Preview 。OpenSSH 及所含组件按包内 LICENSE.txt / NOTICE.txt 分别授权，构建时同时提取到 licenses。启用前校验固定 SHA256，管理员安装时核验 Microsoft 数字签名；未运行其会覆盖系统服务的 install-sshd.ps1。

Codex 接入 Claude 测试组件基于用户提供的《Claude-Codex-VPS迁移包.zip》，保留其 MIT LICENSE.txt、Node.js THIRD_PARTY_LICENSES.txt 和 UPSTREAM.txt。包内声明的上游为 https://github.com/EthanSK/claude-in-codex ，提交 9ad1632ffeeed6b35d89b3476f337d22e15c8ddd（MIT）；Windows 适配器由提供者构建且未数字签名，并非本项目或 OpenAI / Anthropic 官方构建。原始 Windows EXE 固定 SHA256 c8b2353f14afeef2a04c759d0da64d4aca301127a9e0fcdb82a8032026acd070；服务器五个 mjs 文件保留原内容，见 third_party/claude-codex-vps/SOURCE.json。界面另留作者致谢位置，待用户补充，不替代许可证原作者信息。

macOS 开发包使用系统 AppKit / WKWebView、Keychain、OpenSSH 与 Terminal，不重新分发 Apple 系统组件；自包含 .NET macOS 运行时的 LICENSE.TXT / THIRD-PARTY-NOTICES.TXT 随包保留。Mac 包不含 Windows WebView2、Win32-OpenSSH 或用户附件的 Windows 模型适配器。Key 接入的本机通道附带 fatedier/frp 0.65.0 官方 darwin/arm64 `frpc`，上游地址：https://github.com/fatedier/frp/releases/tag/v0.65.0 ，Apache License 2.0；构建时核验官方归档 SHA256，并保留包内 LICENSE。

Claude 与 Codex 板块使用各自官方站点提供的原始客户端图标，分别来自 https://claude.ai/apple-touch-icon.png 与 https://chatgpt.com/codex 页面引用的 OpenAI 静态资源，仅用于标识对应客户端。图标及商标归 Anthropic / OpenAI 所有，不属于 Safe Code 的 MIT 授权范围，不表示官方合作或背书。来源及 SHA256 记录于 assets/client-logos.json。
