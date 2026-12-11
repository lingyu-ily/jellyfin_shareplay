# Jellyfin SharePlay Plugin (`Jellyfin.Plugin.SharePlay`)

適用於 **Jellyfin 12.4.0 (.NET 10)** 的限時影片分享外掛。

## 功能特色

- **原生 Jellyfin Item 頁面完整播放**：收件人點開分享連結免登入即可直接進入 Jellyfin 原生影片詳情頁，享有完整原生播放器體驗（Direct Play 直連、FFmpeg／硬體加速 HLS 轉碼、畫質切換、多音軌、內外掛字幕與 ASS/PGS 渲染、章節與 Trickplay 預覽）。
- **詳情頁一鍵分享（支援電影、單集、整季與整個電視節目）**：授權使用者（預設僅管理員，可於後台切換開放給一般已登入使用者並自動排除訪客帳號）可在電影、影集單集、單一季（Season）、整個電視節目／影集（Series）、影片或 MV 詳情頁直接點選「分享」按鈕建立與管理限時連結。
- **完整分享安全控制**：
  - 限時有效（快捷預設與自訂時數，受管理員上限控管），到期或手動撤銷後即時中止播放與清理轉碼工作。
  - 選填觀看密碼保護（PBKDF2-SHA256 雜湊 + 滑動視窗防暴力破解限流）。
  - 選填最大觀看次數限制（同瀏覽器透過 HttpOnly Cookie 重整與在影集內切換集數皆不重複扣次）。
  - 預設拒絕（Default-Deny）後端中介層白名單：嚴格限制每筆觀看授權僅能播放指定分享範圍（單一影片、指定季或指定電視節目內之季與集數），全面封鎖其他項目的播放串流、檔案下載與任何寫入操作，且攔截 `UserData` 寫入避免多人觀看互相污染進度。
  - **可選唯讀瀏覽媒體庫（預設啟用，後台全域開關控制）**：開啟後，收件人除了觀看被分享的影片／節目外，也能唯讀瀏覽首頁、其他電影與節目列表、搜尋與各 Item 詳情頁；若點擊非授權項目的播放鍵，前後端將雙重攔截並跳出提示視窗，提供「回到分享影片／節目」、「前往登入」與「關閉」選項。關閉開關即可恢復嚴格單一分享範圍隔離模式。
- **Open Graph 預覽卡片**：將連結貼至 LINE / Discord / Telegram 時自動顯示片名、簡介與封面圖（設有觀看密碼時預設隱藏中繼資料與封面，可於後台切換）。
- **與 `GuestVisit` 並存相容**：採用獨立受管隱藏帳號（`jellyfin-shareplay`）與獨立注入標記，與 `Jellyfin.Plugin.GuestVisit` 同時安裝互不衝突。

---

## 透過 Jellyfin 外掛倉庫一鍵安裝（推薦）

1. 開啟 Jellyfin 管理控制台 → **外掛（Plugins）** → **儲存庫（Repositories）**。
2. 點選 **`+`** 新增倉庫：
   - **儲存庫名稱**：`SharePlay`
   - **儲存庫 URL**：
     ```text
     https://raw.githubusercontent.com/lingyu-ily/jellyfin_shareplay/main/manifest.json
     ```
3. 切換到 **目錄（Catalog）** 分頁，找到 **SharePlay** 並點擊 **安裝**。
4. 重新啟動 Jellyfin 伺服器。
5. 前往 **控制台 → 外掛 → SharePlay** 調整權限、有效時數上限、公開外部網址（反向代理時建議填寫）與管理所有已建立的分享連結。

---

## 透過 GitHub Desktop 發布與更新版本

### 首次發布到 GitHub
1. 開啟 **GitHub Desktop** → **File → Add local repository**，選擇此專案資料夾（`jellyfin_shareplay`）。
2. 確認目前分支為 `main` 且初始 Commit 已包含 `manifest.json` 與 `releases/jellyfin-shareplay_1.0.0.0.zip`。
3. 點選 **Publish repository**：
   - **Name**：`jellyfin_shareplay`
   - **務必取消勾選「Keep this code private」**（Jellyfin 伺服器需以公開 HTTP 讀取 `manifest.json` 與 `.zip`）。
4. 發布後即可在瀏覽器驗證 `https://raw.githubusercontent.com/lingyu-ily/jellyfin_shareplay/main/manifest.json`，並加入 Jellyfin 外掛倉庫。

### 日後更新外掛版本
1. 更新 `src/Jellyfin.Plugin.SharePlay/Jellyfin.Plugin.SharePlay.csproj` 中的 `<Version>`（與 `meta.json` 中的 `version`）。
2. 執行打包腳本自動編譯、建立新版 `.zip`、重算 MD5 並更新 `manifest.json`：
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\scripts\build-release.ps1 -Changelog "說明此版本變更內容"
   ```
3. 回到 **GitHub Desktop** Commit 並 Push 到 `main`，Jellyfin 就會自動偵測到外掛更新。

---

## 本地建置、測試與手動安裝

專案預設參考本機 `C:\Users\admin\Desktop\jellyfin-12.4` 原始碼，可透過 `-p:JellyfinSourceDir=<路徑>` 覆寫：

```powershell
dotnet build Jellyfin.Plugin.SharePlay.sln -c Release
dotnet test Jellyfin.Plugin.SharePlay.sln -c Release
node --test tests/Jellyfin.Plugin.SharePlay.Tests/shareplay.dom.test.mjs
```

手動安裝方式（不使用外掛倉庫）：
1. 將 Release 建置產出的 `dist/SharePlay/`（含 `Jellyfin.Plugin.SharePlay.dll` 與 `meta.json`）複製到 Jellyfin 資料目錄下的 `plugins/SharePlay/`。
2. 重新啟動 Jellyfin 伺服器。
