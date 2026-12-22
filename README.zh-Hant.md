<div align="center">
  <img src="https://raw.githubusercontent.com/huanyuejue/Fluent-Steam-Lua/main/Assets/app.png" width="160" alt="Fluent Steam Lua 管理工具圖標">

  <h1>Fluent Steam Lua 管理工具</h1>

  <p><strong>基於 WPF + Fluent Design 開發的現代化輕量級 Steam Lua 入庫管理工具，目前僅適配 OpenSteamTool</strong></p>

  <p>
    <img src="https://img.shields.io/badge/.NET-8.0-512bd4?logo=dotnet&logoColor=white" alt=".NET 8">
    <img src="https://img.shields.io/badge/WPF-Fluent%20Design-512bd4" alt="WPF + Fluent Design">
    <img src="https://img.shields.io/badge/Windows-10%201809%2B%20%7C%2011-0078d6?logo=windows&logoColor=white" alt="Windows 10 1809+ / Windows 11">
    <a href="LICENSE"><img src="https://img.shields.io/badge/License-zlib-2ea44f" alt="zlib License"></a>
    <a href="https://deepwiki.com/huanyuejue/Fluent-Steam-Lua"><img src="https://deepwiki.com/badge.svg" alt="Ask DeepWiki"></a>
  </p>

  <p>
    <a href="https://t.me/FluentSL"><img src="https://img.shields.io/badge/Telegram-%E8%81%8A%E5%A4%A9%E5%8F%8D%E9%A5%8B%E7%BE%A4-26A5E4?logo=telegram&logoColor=white" alt="FSL 項目 TG 聊天反饋群"></a>
    <a href="https://qun.qq.com/universal-share/share?ac=1&authKey=MQ1TVyxN4lUMerzDnHMsl6bp7noFeScwL%2F6C7AhW12PJx9fBlfJt7k%2BJ9uo%2B1SGY&busi_data=eyJncm91cENvZGUiOiIxMDU0MjI4MTYyIiwidG9rZW4iOiJjOGZHRHJKemF4Qytwa1lyMUgxbHdKYnRRcjFqS0plWFBEb3VJVFFqWXc4NzBYUFlMNDlRcUludHJRZ3ovRW5yIiwidWluIjoiNjMwOTExODEzIn0%3D&data=Z5XGMODvXtiqhqhOreDKo3DW9BAsa1W-WfOUjRaP6twkkcvauHBJIJxmahQU2kaAwpyJB5wcxgVqlkIRpQRG1w&svctype=4&tempid=h5_group_info"><img src="https://img.shields.io/badge/QQ%E7%BE%A4-1054228162-1EBAFC?logo=qq&logoColor=white" alt="FSL 項目 QQ 聊天反饋群 1054228162"></a>
  </p>
  <p>
    <a href="README.md">
      <img src="https://flagcdn.com/w40/cn.png" width="22" alt="China flag">
      簡體中文
    </a>
    &nbsp;|&nbsp;
    <a href="README.zh-Hant.md">
      <img src="https://flagcdn.com/w40/tw.png" width="22" alt="Taiwan flag">
      <b>繁體中文</b>
    </a>
    &nbsp;|&nbsp;
    <a href="README.en.md">
      <img src="https://flagcdn.com/w40/us.png" width="22" alt="United States flag">
      English
    </a>
  </p>
</div>

## 預覽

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

#### 入庫管理
- 已入庫的遊戲自動讀取並展示封面和中文遊戲名（三種佈局展示自由切換）
- 搜索預覽併入庫新遊戲（支持 AppId / 遊戲名）
- 支持 Steam 鏈接批量入庫（粘貼多個鏈接，或直接拖到入庫頁）
- 支持 Steam 商店頁一鍵入庫（需在設置中開啟）
- 查詢當前遊戲清單的 DLC 入庫情況（支持一鍵補全 DLC）
- 從 Steam 正版賬號中提取已擁有遊戲的 Lua 清單、Bin 成就文件和 Manifest 清單
- 快速禁用或啟用 Lua 清單的遊戲入庫狀態，無需刪除 Lua 清單
- 支持固定遊戲清單版本到最新版本或當前已安裝版本
- 支持清單監聽自動獲取 manifest 來修補下載無網絡的問題
- 支持 480 聯機和 OnlineFix 聯機補丁一鍵搜索下載
- 支持向社區公共密鑰庫分享本地密鑰（SteamQD.CLI）

#### 授權
- 提取或導入 Denuvo 授權票據（appticket / eticket），有效期約 30 分鐘
- 支持清除指定 AppID 的殘留授權信息，並一鍵打開註冊表對應項

#### 修改器
- 搜索遊戲的修改器並下載管理（風靈月影修改器）
- 修改器支持綁定遊戲進程，以達到開啟遊戲自動啟動修改器
- 綁定後支持開啟修改器的同時自動激活修改器的指定功能項

#### 家庭共享
- 家庭共享同時玩：讓家庭庫裡借來的遊戲按自有許可運行，兩臺機器可以同時玩同一個共享遊戲
- 已啟用的遊戲運行時不會向 Steam 上報，不佔用家庭共享名額

#### 內核
- 個人維護的 OpenSteamTool 分支（fork）
- 支持快捷安裝 / 更新 / 卸載 / 禁用 / 啟用 OpenSteamTool 內核
- 支持一鍵獲取 opensteamtool.toml 配置文件
- 支持淨化環境：一鍵把 Steam 恢復到初始純淨狀態（保留遊戲與存檔）
- 支持自定義 Lua 清單文件的掃描存放位置
- 支持向好友廣播 Lua 入庫的遊戲的真實遊玩狀態
- 支持熱切換內核使用的上游 Manifest 清單庫

#### Steam
- 快捷啟動和重啟 Steam 程序
- 快捷切換登錄本地已有憑證的 Steam 賬號
- 一鍵管理當前庫裡已擁有遊戲的成就數據並保存雲端（解鎖 / 回鎖）

#### 雲存檔重定向
- 基於 [CloudRedirect](https://github.com/huanyuejue/CloudRedirect) 實現
- 將 Lua 入庫的遊戲的 Steam 雲存檔重定向到自選的存儲位置，修復雲存檔報錯問題
- 支持本地目錄、Steam 760 雲端、Google Drive、OneDrive、Cloudflare R2、S3 兼容存儲、WebDAV 七種存儲方式，可在界面隨時切換
- Steam 760 雲端：把雲存檔直接寫入目前登入帳號的 AppID 760 雲端儲存，以 `fsl/<AppID>/` 隔離，不需要第三方帳號；需要 CloudRedirect 2.7.0+ 且 Steam 執行並已登入，與 Steam 截圖共用 20 GB 容量，介面顯示 760 雲端用量/上限並支持查看檔案詳情
- 開關與存儲位置變更需重啟 Steam 生效，成就與時長跟隨雲端同步
- 目標目錄支持自定義路徑與一鍵重置默認，切換位置時自動遷移舊存檔
- 展示並管理已重定向的遊戲，支持一鍵打開路徑和清空存檔（遊戲恢復最初狀態）
- 支持刪除存檔：先完整備份並驗證數量，通過後才刪，備份可手動拷回恢復

#### 免Steam啟動遊戲
- 一鍵去除 SteamStub 並部署 Goldberg 模擬器，遊戲免 Steam 啟動且可正常彈成就完成體驗
- 支持還原破解；模擬器支持下載/更新（下載源跟隨接口設置的鏡像偏好，直連/鏡像自動切換）
- 內置 AppID 查詢：用遊戲目錄名搜索候選並回填
- Steam Web API Key 選填：填了可補全模擬器的成就與庫存信息，不填則跳過，不影響破解本身
- 注意：僅 SteamStub 遊戲有效，使用 Denuvo 加密的遊戲無效

#### 其他
- 文件變更自動監控並刷新緩存
- 基於 Fluent Design 的現代化 WPF 界面
- 主題支持 跟隨系統 / 深色模式 / 淺色模式
- 背景效果支持 亞克力 / 雲母 / 無
- 界面支持 簡體中文 / 繁體中文 / English，默認跟隨系統語言，設置內切換即時生效，無需重啟
- 支持自動檢測軟件更新與內核更新（可分別關閉）
- 啟動時按 IP 所在地區自動選擇鏡像加速源（中國大陸默認 gh-proxy.com，其它地區直連）
- 支持禁用 Steam 自動更新（在 Steam 目錄寫入 `steam.cfg`）
- 內置問題反饋通道

## 系統要求

- Windows 10 1809+ / Windows 11
- [.NET 8 Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)（發佈包不包含運行依賴，需自行安裝）

## 構建方法

前置要求：[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)，構建時自動拉取 CloudRedirect 原生 DLL（默認跟隨保留倉最新 Release，需聯網，帶 SHA256 校驗）。要復現舊構建可固定版本：`dotnet build -p:CloudRedirectVersion=v2.6.5`。

發佈為單文件可執行程序：

```cmd
dotnet publish SteamLuaManager.csproj -c Release -r win-x64 --self-contained false -p:DebugType=none -p:AppExeName="Fluent Steam Lua" -p:PublishSingleFile=true -o publish/single
```

發佈為散文件可執行程序：

```cmd
dotnet publish SteamLuaManager.csproj -c Release -r win-x64 --self-contained false -p:DebugType=none -o publish/loose
```
