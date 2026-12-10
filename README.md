[![CI](https://github.com/SolidFaker/NextShare/actions/workflows/ci.yml/badge.svg)](https://github.com/SolidFaker/NextShare/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/SolidFaker/NextShare?label=release)](https://github.com/SolidFaker/NextShare/releases)
[![License](https://img.shields.io/github/license/SolidFaker/NextShare)](LICENSE)

# NextShare

在 **Windows** 与 **HarmonyOS** 之间共享一套键盘、鼠标和剪贴板：一套键鼠操作两台设备，鼠标滑过屏幕边界即可切到另一台；剪贴板里的文本与文件也能直接跨设备粘贴。

> 注意：本项目**不做屏幕共享**。只有输入与剪贴板。

## 功能

- **鼠标跨屏**：按虚拟屏幕排列滑过边界进入另一台设备，反向滑回即返回，光标从对应边界回到原位置
- **键鼠转发**：Windows 的键鼠可以控制鸿蒙端；按键若未映射会明确提示，而不是静默吞掉
- **文本剪贴板**：双向同步，连接建立时只同步文本，避免把上一轮收到的文件回传
- **文件剪贴板**：一端复制文件，另一端粘贴时按需拉取
  - 复制只发送清单（文件名与大小），不消耗带宽
  - Windows 端用系统原生的**虚拟文件剪贴板**（`CFSTR_FILEDESCRIPTORW` + `CFSTR_FILECONTENTS`），粘贴时才逐块拉取，本地不留副本
  - 数据块走独立二进制帧，不套 JSON、不做 base64
  - 拉取窗口按往返时延自适应，用户操作时自动收缩，给键鼠让路
- **文件管理**：接收到的文件可查看、复制到剪贴板、多选批量删除
- **华为分享**：手机用系统自带的「华为分享」直接发现这台电脑并发送文件，手机上无需安装任何 App
  - 兼容 HarmonyOS 的软总线发现：同一局域网内宣告为「接收方」，手机分享面板里会出现这台电脑
  - 接收端完成 iShare 会话握手（能力协商 → 公钥交换 → RSA 挑战换会话密钥），文件内容全程 AES-GCM 加密
  - 默认保存到系统「下载」目录，可自行更改

## 架构

```
windows/                      .NET 10 / WPF
  NextShare.Core              协议、TLS 会话、配对、文件传输（无 UI 依赖）
  NextShare.HuaweiShare       华为分享兼容接收：软总线发现、iShare 握手、DFile 文件接收
  NextShare.Windows           全局输入钩子、剪贴板监听、虚拟文件剪贴板、屏幕布局
  NextShare.App               WPF 界面
  NextShare.Tests             MSTest 单元测试
entry/                        HarmonyOS 应用（ArkTS，单个 HAP 模块）
  core/protocol               帧编解码：4 字节长度前缀 + JSON，或二进制文件块
  core/security               配对握手、PIN 派生、凭据续用
  core/network                会话层：序号校验、消息分发、文件落盘端口
  workers/SecureChannelWorker ThreadWorker：TLS、心跳、重连、输入注入
  cpp/                        NAPI：通过 OH_Input_* 做输入注入
```

### 华为分享

华为分享和 NextShare 自有的配对通道是**两条互不依赖的路**：前者不需要在手机上装应用，后者才提供键鼠与剪贴板。

- 发现：UDP `5684`，CoAP `POST /device_discover`，明文 JSON
  - 宣告里 `mode` 必须是 `10`（接收方）；写成 `1`（发现者）手机不会报错，但**永远不会**把它列出来
  - 能力位只需 `SHARE`（`1 << 8`），`bType=5` 为分享业务
- 会话：TCP，帧头 24 字节 `[魔数 0xBABEFACE][模块][序号 u64][命令][长度]`
  - 模块 `8` 走 JSON 控制面（打开、错误），模块 `9` 走 TLV 信封
  - 变长整数是「最高位标记最后一字节」的七位分组，与 protobuf 语义相反
  - 信封：`16 字节设备指纹 + 版本 + 协议 + 安全模式 + 附加数据 + 正文`；安全模式 `0` 明文、`2` AES-GCM、`3` RSA 包裹
  - AES-GCM 使用 16 字节 nonce，.NET 内置实现只接受 12 字节，因此自带一份 GCM（GHASH 按反射约定实现）
- 身份：RSA-2048，公钥派生设备标识；私钥只存本机


### 传输协议

- TLS 1.2 / 1.3，服务端使用自签名临时证书
- 帧格式：`[4 字节大端长度][载荷]`
  - 载荷首字节 `0x00` → 二进制文件块（传输号 + 文件序号 + 偏移 + 原始数据）
  - 其余 → UTF-8 JSON，必以 `{` 开头
- 每个 JSON 消息带 `session` 与会话内严格递增的 `seq`
- 端口：TLS/TCP `47653`，UDP 发现 `47654`

### 配对与凭据

- 首次配对用 6 位 PIN，校验值不直接传 PIN：
  `HMAC-SHA256(PBKDF2(pin, salt=SHA256("NextSharePIN-v2:"‖certDER), 100000, 32), certDER‖nonce)`
- 配对成功后保存凭据令牌，后续重连用 `HMAC-SHA256(token, "NextShareResume:"‖nonce)`，无需再输 PIN
- 凭据校验失败会**降级为 PIN 重配对**，不会被一次失败锁死

## 构建

### Windows

需要 .NET 10 SDK：

```powershell
dotnet build windows/NextShare.sln -c Release
dotnet test  windows/NextShare.Tests/NextShare.Tests.csproj -c Release
dotnet publish windows/NextShare.App/NextShare.App.csproj -c Release -r win-x64 --self-contained true -o publish
```

### HarmonyOS

需要 DevEco Studio（HarmonyOS SDK 6.0 / API 26）。

**签名配置不入库**：`build-profile.json5` 里的 `signingConfigs` 已被清空。本地构建前请在
DevEco Studio 中打开 Project Structure → Signing Configs，勾选自动生成签名，
它会把配置写回该文件（本机路径与口令不应提交）。

```powershell
hvigorw --mode module -p product=default assembleHap --no-daemon
# 产物：entry/build/default/outputs/default/entry-default-signed.hap
```

> 鸿蒙端的构建**没有**放进 CI：DevEco Studio 的 SDK 与签名材料无法在公开的
> GitHub 托管 runner 上获取。CI 只覆盖 Windows 端的构建、测试与打包，
> 鸿蒙 HAP 由本地构建后作为发布附件上传。

## 测试

- Windows：`dotnet test`，覆盖协议编解码、二进制分块、配对与续用、屏幕布局约束、文件传输
- 鸿蒙：`hvigorw test` 跑宿主单测（协议、会话、配对、HID 映射、文件落盘）
- 鸿蒙：`hvigorw onDeviceTest` 可在真机上跑真实 TLS 端到端用例

## 已知限制

- 首次配对是 TOFU（信任首次使用的证书），界面不提供指纹核对
- 剪贴板文件传输的最大单文件大小不再设限，但鸿蒙端仍需完整落盘后才能粘贴
- 传输中途会话断开时，未完成的粘贴需要重新执行（暂不支持跨会话断点续传）
- 键鼠与文件共用一个 TCP 连接，大文件传输时空口排队会给交互带来延迟
- 华为分享固定使用 UDP `5684`，**没有替代端口**：若该端口已被别的程序独占（华为电脑管家的
  「华为分享 / 多屏协同」最典型），或落在 Hyper-V / WSL / Docker 保留的端口段里，开启时会失败。
  程序会把占用者的进程名（或「端口被系统保留」的原因）显示在卡片上；这两种情况都**不是权限问题**，
  用管理员身份运行、关杀毒软件都不会有用——要么退出占用端口的程序，要么把端口从保留段里排除
- 华为分享暂不支持手机发文件夹；手机以 P2P / 热点直连方式发起时会被拒绝

## 许可

[MIT](LICENSE) © 2026 SolidFaker
