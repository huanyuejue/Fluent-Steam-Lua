<div align="center">
  <img src="https://raw.githubusercontent.com/huanyuejue/Fluent-Steam-Lua/main/Assets/app.png" width="160" alt="Fluent Steam Lua 管理工具图标">

  <h1>Fluent Steam Lua 管理工具</h1>

  <p><strong>基于 WPF + Fluent Design 开发的现代化轻量级 Steam Lua 入库管理工具，目前仅适配 OpenSteamTool</strong></p>

  <p>
    <img src="https://img.shields.io/badge/.NET-8.0-512bd4?logo=dotnet&logoColor=white" alt=".NET 8">
    <img src="https://img.shields.io/badge/WPF-Fluent%20Design-512bd4" alt="WPF + Fluent Design">
    <img src="https://img.shields.io/badge/Windows-10%201809%2B%20%7C%2011-0078d6?logo=windows&logoColor=white" alt="Windows 10 1809+ / Windows 11">
    <a href="LICENSE"><img src="https://img.shields.io/badge/License-zlib-2ea44f" alt="zlib License"></a>
    <a href="https://deepwiki.com/huanyuejue/Fluent-Steam-Lua"><img src="https://deepwiki.com/badge.svg" alt="Ask DeepWiki"></a>
  </p>

  <p>
    <a href="https://t.me/FluentSL"><img src="https://img.shields.io/badge/Telegram-%E8%81%8A%E5%A4%A9%E5%8F%8D%E9%A6%88%E7%BE%A4-26A5E4?logo=telegram&logoColor=white" alt="FSL 项目 TG 聊天反馈群"></a>
    <a href="https://qun.qq.com/universal-share/share?ac=1&authKey=MQ1TVyxN4lUMerzDnHMsl6bp7noFeScwL%2F6C7AhW12PJx9fBlfJt7k%2BJ9uo%2B1SGY&busi_data=eyJncm91cENvZGUiOiIxMDU0MjI4MTYyIiwidG9rZW4iOiJjOGZHRHJKemF4Qytwa1lyMUgxbHdKYnRRcjFqS0plWFBEb3VJVFFqWXc4NzBYUFlMNDlRcUludHJRZ3ovRW5yIiwidWluIjoiNjMwOTExODEzIn0%3D&data=Z5XGMODvXtiqhqhOreDKo3DW9BAsa1W-WfOUjRaP6twkkcvauHBJIJxmahQU2kaAwpyJB5wcxgVqlkIRpQRG1w&svctype=4&tempid=h5_group_info"><img src="https://img.shields.io/badge/QQ%E7%BE%A4-1054228162-1EBAFC?logo=qq&logoColor=white" alt="FSL 项目 QQ 聊天反馈群 1054228162"></a>
  </p>
  <p>
    <a href="README.md">
      <img src="https://flagcdn.com/w40/cn.png" width="22" alt="China flag">
      <b>简体中文</b>
    </a>
    &nbsp;|&nbsp;
    <a href="README.zh-Hant.md">
      <img src="https://flagcdn.com/w40/tw.png" width="22" alt="Taiwan flag">
      繁體中文
    </a>
    &nbsp;|&nbsp;
    <a href="README.en.md">
      <img src="https://flagcdn.com/w40/us.png" width="22" alt="United States flag">
      English
    </a>
  </p>
</div>

## 预览

<table>
  <tr>
    <td align="center">
      <img src="https://raw.githubusercontent.com/huanyuejue/Fluent-Steam-Lua/assets/screenshots/home.gif" width="400" />
    </td>
    <td align="center">
      <img src="https://raw.githubusercontent.com/huanyuejue/Fluent-Steam-Lua/assets/screenshots/ruku.gif" width="400" />
    </td>
  </tr>
  <tr>
    <td align="center">
      <img src="https://raw.githubusercontent.com/huanyuejue/Fluent-Steam-Lua/assets/screenshots/setting.gif" width="400" />
    </td>
    <td align="center">
      <img src="https://raw.githubusercontent.com/huanyuejue/Fluent-Steam-Lua/assets/screenshots/dlc.gif" width="400" />
    </td>
  </tr>
</table>

## 功能特性

#### 入库管理
- 已入库的游戏自动读取并展示封面和中文游戏名（三种布局展示自由切换）
- 搜索预览并入库新游戏（支持 AppId / 游戏名）
- 支持 Steam 链接批量入库（粘贴多个链接，或直接拖到入库页）
- 支持 Steam 商店页一键入库（需在设置中开启）
- 查询当前游戏清单的 DLC 入库情况（支持一键补全 DLC）
- 从 Steam 正版账号中提取已拥有游戏的 Lua 清单、Bin 成就文件和 Manifest 清单
- 快速禁用或启用 Lua 清单的游戏入库状态，无需删除 Lua 清单
- 支持固定游戏清单版本到最新版本或当前已安装版本
- 支持清单监听自动获取 manifest 来修补下载无网络的问题
- 支持 480 联机和 OnlineFix 联机补丁一键搜索下载
- 支持向社区公共密钥库分享本地密钥（SteamQD.CLI）

#### 授权
- 提取或导入 Denuvo 授权票据（appticket / eticket），有效期约 30 分钟
- 支持清除指定 AppID 的残留授权信息，并一键打开注册表对应项

#### 修改器
- 搜索游戏的修改器并下载管理（风灵月影修改器）
- 修改器支持绑定游戏进程，以达到开启游戏自动启动修改器
- 绑定后支持开启修改器的同时自动激活修改器的指定功能项

#### 家庭共享
- 家庭共享同时玩：让家庭库里借来的游戏按自有许可运行，两台机器可以同时玩同一个共享游戏
- 已启用的游戏运行时不会向 Steam 上报，不占用家庭共享名额

#### 内核
- 个人维护的 OpenSteamTool 分支（fork）
- 支持快捷安装 / 更新 / 卸载 / 禁用 / 启用 OpenSteamTool 内核
- 支持一键获取 opensteamtool.toml 配置文件
- 支持净化环境：一键把 Steam 恢复到初始纯净状态（保留游戏与存档）
- 支持自定义 Lua 清单文件的扫描存放位置
- 支持向好友广播 Lua 入库的游戏的真实游玩状态
- 支持热切换内核使用的上游 Manifest 清单库

#### Steam
- 快捷启动和重启 Steam 程序
- 快捷切换登录本地已有凭证的 Steam 账号
- 一键管理当前库里已拥有游戏的成就数据并保存云端（解锁 / 回锁）

#### 云存档重定向
- 基于 [CloudRedirect](https://github.com/huanyuejue/CloudRedirect) 实现
- 将 Lua 入库的游戏的 Steam 云存档重定向到自选的存储位置，修复云存档报错问题
- 支持本地目录、Steam 760 云端、Google Drive、OneDrive、Cloudflare R2、S3 兼容存储、WebDAV 七种存储方式，可在界面随时切换
- Steam 760 云端：把云存档直接写入当前登录账号的 AppID 760 云存储，按 `fsl/<AppID>/` 隔离，不需要第三方账号；需要 CloudRedirect 2.7.0+ 且 Steam 运行并已登录，与 Steam 截图共用 20 GB 容量，界面显示 760 云存储用量/上限并支持查看文件详情
- 开关与存储位置变更需重启 Steam 生效，成就与时长跟随云端同步
- 目标目录支持自定义路径与一键重置默认，切换位置时自动迁移旧存档
- 展示并管理已重定向的游戏，支持一键打开路径和清空存档（游戏恢复最初状态）
- 支持删除存档：先完整备份并验证数量，通过后才删，备份可手动拷回恢复

#### 免Steam启动游戏
- 一键去除 SteamStub 并部署 Goldberg 模拟器，游戏免 Steam 启动且可正常弹成就完成体验
- 支持还原破解；模拟器支持下载/更新（下载源跟随接口设置的镜像偏好，直连/镜像自动切换）
- 内置 AppID 查询：用游戏目录名搜索候选并回填
- Steam Web API Key 选填：填了可补全模拟器的成就与库存信息，不填则跳过，不影响破解本身
- 注意：仅 SteamStub 游戏有效，使用 Denuvo 加密的游戏无效

#### 其他
- 文件变更自动监控并刷新缓存
- 基于 Fluent Design 的现代化 WPF 界面
- 主题支持 跟随系统 / 深色模式 / 浅色模式
- 背景效果支持 亚克力 / 云母 / 无
- 界面支持 简体中文 / 繁體中文 / English，默认跟随系统语言，设置内切换即时生效，无需重启
- 支持自动检测软件更新与内核更新（可分别关闭）
- 启动时按 IP 所在地区自动选择镜像加速源（中国大陆默认 gh-proxy.com，其它地区直连）
- 支持禁用 Steam 自动更新（在 Steam 目录写入 `steam.cfg`）
- 内置问题反馈通道

## 系统要求

- Windows 10 1809+ / Windows 11
- [.NET 8 Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)（发布包不包含运行依赖，需自行安装）

## 构建方法

前置要求：[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)，构建时自动拉取 CloudRedirect 原生 DLL（默认跟随保留仓最新 Release，需联网，带 SHA256 校验）。要复现旧构建可固定版本：`dotnet build -p:CloudRedirectVersion=v2.6.5`。

发布为单文件可执行程序：

```cmd
dotnet publish SteamLuaManager.csproj -c Release -r win-x64 --self-contained false -p:DebugType=none -p:AppExeName="Fluent Steam Lua" -p:PublishSingleFile=true -o publish/single
```

发布为散文件可执行程序：

```cmd
dotnet publish SteamLuaManager.csproj -c Release -r win-x64 --self-contained false -p:DebugType=none -o publish/loose
```
