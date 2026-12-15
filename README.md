# 美工必備小工具 by yue

由 yue 製作的 Windows 單檔工具，包含條碼生成、改圖轉檔、批次重新命名與留言抽獎。

## 使用方式

1. 從 [GitHub Releases](https://github.com/ifoundu-tw/camp168-qr-studio/releases) 取得正式版 EXE。
2. 在 64 位元 Windows 10／11 上開啟 EXE。程式使用 [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)。
3. 頂端可切換四個工具。
   - **條碼生成**：批次製作 CAMP168 商品 QR Code，或製作一維及二維條碼，個別匯出 PNG 或 SVG。
   - **改圖轉檔**：加入 JPG、PNG、BMP、TIFF、PSD 或 AI，輸出 1000 × 1000 白底 JPG，每張嚴格小於 500,000 bytes。一般格式、可讀的 PSD 合成影像與部分含 PDF 內容的 AI 在本機轉檔；其餘 AI 或 PSD 由對應的 Adobe 軟體處理。
   - **重新命名**：拖曳調整順序，設定檔名和編號，複製或移動到選定資料夾。可保留原格式或轉 JPG／PNG。
   - **留言抽獎**　可選 Chrome、Meta 授權或粉專權杖。請先核對名單和條件，再抽出候選人。

## 留言抽獎

### 使用已登入的 Chrome

Facebook 預設進入「免金鑰」。請只處理已獲授權的活動資料並遵守平台規定。擴充功能只操作你點選的單篇貼文，不會代為登入、讀取瀏覽器密碼或更改留言的公開狀態。

- **第一次設定**　程式啟動時會自動準備及驗證擴充功能檔案。在「免金鑰」按「複製路徑並開啟 Chrome 設定」，啟用開發人員模式，按「載入未封裝項目」，在資料夾欄按 Ctrl+V，確認選取。一般 Chrome 仍需使用者完成首次載入。若已用舊資料夾安裝過擴充功能，請在管理頁移除舊的「美工必備小工具 · 留言抽獎」，再使用這次複製的資料夾載入新版。
- **連線檢查**　進入「留言抽獎」會自動接收並檢查 Chrome 擴充功能是否回應。擴充功能安裝、啟動、開啟彈窗及定期檢查時只向本機送出空白狀態請求。尚未收到回應時請先確認已開啟 Chrome 並啟用這個擴充功能。
- **自動讀取**　在 Chrome 開啟活動貼文，點選「留言抽獎」擴充功能。它會自動捲動、展開留言並顯示進度，確認筆數後按「傳送至美工必備小工具」。接收器只在本機 `127.0.0.1:18789` 等待一份名單。每次等候 150 秒，停留在免金鑰分頁時會自動續接。收到名單、切走、抽獎或手動停止時關閉。

同一留言編號的姓名與原留言連結必須相符。留言總數含回覆、部分資料不可見或 Facebook 改版時可能無法核對，這時會保留既有名單。若先載入金鑰名單，再讀取同一篇貼文，兩份名單的編號須完全相符才會合併。每個帳號一次以個人檔案網址判斷，姓名相同的不同帳號各有一次機會。請留意同一帳號如在頁面呈現不同網址，仍可能被視為不同帳號。

### 抽獎條件

「最少 TAG 人數」留空或填 0 表示不限。每則留言分別計算，重複標註及可辨識的本人不計。Facebook 擴充功能會計算留言中的個人檔案標註連結，沒有連結時以文字中的 @帳號判斷。金鑰匯入只有文字，可能漏掉未顯示 @ 的標註。先篩選留言，再依「抽獎機會」選擇是否對相同帳號去重。

Facebook 可分別勾選「須按讚」與「須分享」，預設皆不限制。匯入的留言沒有個人的按讚或分享證明。抽出候選人後，請自行核對勾選的項目。全部符合才可確認得獎，任一不符可遞補。若無法核實，請保留「待核對」。核對狀態、TAG 人數及條件會一併匯出。

### 使用 Meta 授權或粉專金鑰

切換到「金鑰」分頁可使用 Meta 授權、選擇粉專、以網址或貼文 ID 匯入。切換匯入方式時，已匯入的名單和抽獎條件都會保留。

首次設定填入 App ID、Config ID、App Secret，按「儲存並開啟 Facebook 授權」，完成授權後選擇粉專。若已有粉專 Page Access Token，可直接填入存取權杖欄。貼上活動網址後按「用網址匯入留言」。

用 `美工必備小工具.exe --draw` 可直接開啟抽獎分頁。要預演時按「載入示範留言」，使用相同的抽獎、核對、遞補和匯出流程。切換分頁保留進度，關閉小工具前請先匯出。發現姓名缺漏時可匯出不含個資的「姓名匯入檢查」報告。

Facebook 商家登入的回呼網址為 `http://localhost:8788/meta/callback`。首次設定依 Windows 使用者加密保存。此版本與原本的抽獎台共用同一份本機設定。解除連線可清除記憶體中的存取權杖。

抽獎前端放在 `desktop/draw/public`，授權及貼文讀取位於 `desktop/draw`，Chrome 擴充功能位於 `desktop/draw/chrome`。WebView2 使用獨立來源，透過主程式與內嵌的 Node.js 子程序通訊。正式版由 EXE 內嵌資源載入。

程式啟動時會向本儲存庫的 GitHub Releases 檢查正式版。新版需由使用者確認後才會下載及安裝。編碼、預覽、匯出和圖檔辨識皆在本機處理。

### 全套熱更新與抽獎背景診斷

一般模式也會將最近的授權狀態、Facebook 匯入統計和錯誤碼寫入 `%LOCALAPPDATA%\Camp168QrStudio\DrawDiagnostics\latest.json`。不記錄姓名、帳號 ID、網址、留言、金鑰或權杖。從原始碼目錄用下列指令讀取。加上 `--watch` 會持續顯示變化，按 Ctrl+C 結束。

```powershell
node .\desktop\draw\inspect.mjs --watch
```

同層放置 `開發原始碼\camp168-qr-studio`。執行 `.\美工必備小工具.exe --hot-reload` 或使用 `--draw-dev` 直接進入抽獎。僅在信任本機原始碼的情況下使用。開發機可在 `%LOCALAPPDATA%\Camp168QrStudio\HotReload\studio.path` 指定本機 EXE 完整路徑，使原捷徑預設啟用 HR。單檔發行或加上 `--embedded` 會使用內嵌資源。

四個分頁都支援熱更新。CSS 即時套用，HTML 及 JavaScript 在工具閒置時重新載入並恢復所選分頁。抽獎頁的介面與 Node 服務可獨立重新載入。處理中、已選檔案、表單有變動、登入中或名單仍保留時，相關更新會等待。主程式的 HR 狀態記錄在同一資料夾的 `status-行程編號.json`。

C# 主程式變更需要重新建置並重開。在本機開發設定中，`build.paths` 三行依次為 PowerShell 7 的 pwsh.exe、node.exe 完整路徑及同資料夾 WebView2.nupkg 的 SHA256。啟用後，程式會監看 desktop 下的 C# 及 build.ps1 變更，背景執行 `desktop\publish-local.ps1`。新版通過驗證後會等閒置再接手。若沒有設定原生建置工具，也可用 `pwsh -File .\desktop\publish-local.ps1 -WebView2Package <套件路徑>` 手動發佈本機版本，加 `-Watch` 另行監看。一次使用一種監看方式。

開發模式另可用 `node .\desktop\draw\inspect.mjs --view --watch`，從 `view.json` 讀取目前名單頁的列數、姓名數、可點姓名數與留言連結數。每頁最多 20 則。請依檢查時間判斷是否為目前的資料。這項功能不控制鍵盤或滑鼠，也不會啟動抽獎。

## 從原始碼建置

建置環境為 Windows、.NET Framework 4.8、PowerShell 7、Node.js 24.24.0 x64 和 [WebView2 1.0.2903.40 的 NuGet 套件](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.2903.40)。一般使用者不需另裝 Node.js。

```powershell
./desktop/build.ps1 -WebView2Package 'C:/path/to/microsoft.web.webview2.1.0.2903.40.nupkg' -OutputPath './美工必備小工具-測試.exe'
```

使用台灣日期和當日建置序號。建置時檢查輸出資料夾及安裝根目錄中同日的版本，從 1 起算。發行標籤格式為 `vYYYY.MM.DD.N`，檔名如 `CAMP168-QR-2026.12.15.2.exe`，月份與日期補零。請以實際 EXE 版號為準。

第三方元件的授權請參閱 [dist/vendor](dist/vendor)。
