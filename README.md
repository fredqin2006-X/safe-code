<p align="center">
  <img src="assets/safe-code-logo.png" alt="Safe Code Logo" width="900">
</p>

<p align="center">
  <b>一个安装包，把 Ubuntu VPS 配成顺手的开发环境</b>
</p>

<p align="center">
  <a href="https://github.com/Muchuaner/safe-code/releases/tag/Beta-0.4.4.2"><img src="https://img.shields.io/badge/下载-Beta--0.4.4.2-c2566f?style=for-the-badge" alt="下载 Beta-0.4.4.2"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%2F%2011-e07b2a?style=for-the-badge" alt="Windows 10 / 11">
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-6b4a3a?style=for-the-badge" alt="MIT License"></a>
</p>

<p align="center">
  <a href="https://qm.qq.com/q/1gvPmq8Vps"><img src="assets/qq-logo.png" width="24" height="24" align="absmiddle" alt=""> 加入QQ群(2000人)进群免费使用</a>
</p>

<p align="center">
  macOS 版支持 <strong>Apple Silicon（arm64）</strong> · <a href="docs/MACOS.md">Mac 使用说明</a>
</p>

## ✨ 功能

| | 功能 | 说明 |
|:--:|:---|:---|
| 🚀 | **一键部署** | 工作用户、中文环境、XFCE 桌面、Chrome、拼音输入法、Claude Code / Git / tmux、SSH 密钥，可单选或批量安装 |
| 🔄 | **断线不中断** | 安装任务在 VPS 上独立运行，重新连接后继续查看进度 |
| 🖥️ | **远程连接** | 一键打开远程桌面和 SSH 终端 |
| 📂 | **目录挂载** | 多组映射、大文件传输、断线守护、新建目录与紧凑托盘；自动联动 CloudCLI 项目 |
| 🔐 | **本机远程控制** | 经权限确认建立专用 SSH 通道，让服务器 AI 连接本机命令行；默认关闭 |
| 🧩 | **Codex接入** | 可选第三方适配器，提供独立供应商配置；默认关闭，真实模型兼容性尚未验收 |
| 🌐 | **CloudCLI** | 安装 CloudCLI，并通过 SSH 隧道一键打开网页 |
| 🛡️ | **IP 管理** | 只选择服务器检测到的 IP，独立应用并验证出口，失败自动回退 |
| 🧭 | **时区与语言** | 手动选择时区和系统语言 |
| ⬆️ | **在线更新** | 标题与底部醒目提示新版本，校验安装包后由你确认安装 |
| 🧰 | **故障诊断** | 默认关闭，主动开启后仅上报固定步骤与错误类型，不上传原始日志、凭据或路径 |

## 贡献者

- [yziyan123](https://github.com/yziyan123) 提供 Windows 远程桌面动态分辨率、全屏和固定分辨率下的等比缩放方案，见 [#4](https://github.com/Muchuaner/safe-code/pull/4) 和 [#8](https://github.com/Muchuaner/safe-code/pull/8)，也提交了[向远程桌面粘贴截图的改进](https://github.com/Muchuaner/safe-code/pull/17)。
- [SuperGh2233](https://github.com/SuperGh2233) 提供 macOS 远程桌面的 SSH 隧道复用、稳定入口、RDP 探活和客户端检测方案，见 [#5](https://github.com/Muchuaner/safe-code/pull/5)。
- [gordonlai0824-dev](https://github.com/gordonlai0824-dev) 提交了香港繁体中文版本及 macOS 构建流程，见 [#18](https://github.com/Muchuaner/safe-code/pull/18)。
- [fredqin2006-X](https://github.com/fredqin2006-X) 提供了 SDK 自动标题请求与原会话续聊的兼容方案，见 [#20](https://github.com/Muchuaner/safe-code/pull/20)。
- [yunjuyihao](https://github.com/yunjuyihao) 报告并提交了 Desktop 停止行为和 WebSocket 安装依赖的改进方案，见 [#22](https://github.com/Muchuaner/safe-code/pull/22)。
- [BELOFR](https://github.com/BELOFR) 提供了已启用网关补录 CloudCLI 网页授权的方案，见 [#24](https://github.com/Muchuaner/safe-code/pull/24)。
- [cupfox-coud](https://github.com/cupfox-coud) 提出将普通工具进度放入原生思考块，回答结束后可折叠查看，见 [#27](https://github.com/Muchuaner/safe-code/pull/27)。
- [MiKoChanCCC](https://github.com/MiKoChanCCC) 提供了工具活动、任务清单与结果预览的改进方案，见 [#28](https://github.com/Muchuaner/safe-code/pull/28)。

---

<p align="center">
  <a href="docs/WINDOWS.md">使用说明</a> · <a href="https://qm.qq.com/q/1gvPmq8Vps">QQ群（2000人）</a> · <a href="https://vps.safecode.dpdns.org/go">VPS 推荐</a>
</p>
