# 后台按键助手（安全重构版 v2.0）

这是一个**重新实现**的 Windows 后台按键工具项目，不是对 `技能辅助.exe` 进行删壳或修改。

## 本版设计

- 拖动准星选择窗口，并记录窗口句柄、标题和进程 PID。
- 支持单键和组合键，例如 `F`、`R`、`Ctrl+A`、`Alt+1`、`Ctrl+Shift+F`。
- 支持“点按循环”和“持续按住”两种任务方式。
- 每条任务独立设置按下时长和循环间隔。
- 支持多任务、单条启动/停止、全部启动/停止。
- 支持全局启停快捷键，默认 `Ctrl+Alt+F8`。
- 保存本地任务配置；重新打开程序后，需要重新选择并绑定目标窗口。
- 显示 PostMessage 的 Windows 错误码。

## 安全边界

本项目不包含：
- XRed / Synaptics 下载器、远程控制或邮件外传代码；
- 键盘记录、全局键盘钩子 DLL；
- U 盘传播、autorun.inf 写入；
- Excel VBA 宏；
- 注册表自启动；
- 进程注入、驱动或反作弊绕过；
- 联网更新或远程命令功能。

全局快捷键使用 Windows `RegisterHotKey`，而不是全局键盘记录钩子。程序默认以当前用户权限运行（`asInvoker`），不会自动申请管理员权限。

## 重要兼容性说明

本程序通过 `PostMessage` 向指定 HWND 投递 `WM_KEYDOWN/WM_KEYUP` 消息。

Windows 文档明确指出：消息成功投递不代表目标程序一定处理；部分游戏使用 Raw Input、DirectInput 或自定义输入循环，可能不响应普通窗口消息。窗口最小化时，游戏也可能暂停处理输入。

本程序不会尝试绕过反作弊。请只在游戏规则允许的情况下使用。

如果游戏以管理员身份运行，而本程序没有相同或更高权限，Windows UIPI 可能阻止消息投递。只有在你确认目标程序可信且确实需要时，才手动以管理员身份运行本程序；不要关闭 Windows 安全功能。

## 生成 Windows EXE（不需要在自己的电脑安装 Python）

项目包含 `.github/workflows/build-safe.yml`，由 GitHub Actions 的 Windows 环境构建 .NET 8 自包含 EXE。

1. 在 GitHub 创建一个仓库（建议 Private）。
2. 上传本 ZIP 解压后的**全部内容**，保持 `.github/workflows/build-safe.yml` 目录结构。
3. 打开仓库的 **Actions**。
4. 选择 **Build Safe Backend Key Helper**。
5. 点击 **Run workflow**，选择 `main`，再点击运行。
6. 绿色成功后，进入本次运行记录底部的 **Artifacts**。
7. 下载 `后台按键助手_安全重构版_v2.0_Windows-x64`，解压得到 EXE 和 SHA256.txt。

构建产物是未进行代码签名的程序。请核对 SHA256，并保持 Defender 开启。

## 当前验证状态

- 源码和构建工作流已生成。
- 本对话运行环境没有 Windows/.NET 构建工具，因此**没有在这里实际编译 Windows EXE**。
- 尚未在你的目标游戏上进行窗口遮挡、最小化、组合键和多任务测试。
- 不能把本包称为已经通过 Windows 编译或杀毒认证的成品。

## 配置文件

本地配置保存在：

`%LOCALAPPDATA%\\SafeBackendKeyHelper\\tasks.json`

配置只记录任务参数和窗口标题，不会保存或恢复旧 HWND；重新启动后需要重新选择窗口。
