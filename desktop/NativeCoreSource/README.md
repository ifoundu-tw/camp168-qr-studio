# 原生桌面核心整合

Windows x64，作者 by yue。IPC ABI4，產品 host 2.0.0.8。右鍵單擊交回原 ListView 的 WM_CONTEXTMENU，右拖才開啟畫框選單，圖示點擊與鍵盤選單維持原路徑。

`build-host.ps1` 以 .NET Framework64 編譯 host，依來源摘要增量建置並更新 NativeCoreAssets/bundle.json。主 build.ps1 及 publish-local.ps1 都會先執行它。EXE、DLL 與 manifest 同時內嵌於單檔及可熱更新的 runtime，使用者不需另裝編譯器或手動複製 DLL。

啟用時核對大小與 SHA256，再展開至 `%LOCALAPPDATA%/Camp168QrStudio/DesktopOrganizer/Native/Bundles/<hash>`。主程式透過帶 session/requestId 的本機原子 JSON 指令連接隱藏 host，命令未收到回覆不重送。停用及熱更新先等核心卸載和還原收據；結果不明保留 lease 與日誌。

Guardian 持有每個 Explorer 的核心鎖，授予 host 後才改動旗標或位置，直到 host 結束及必要還原完成才釋放。主程式意外結束，host 會自動收尾；host 意外結束由 Guardian 接手。啟用失敗但未改動桌面會留下明確安全收據，允許重試。

layout.json 保存分類框幾何與受保護的位置。重新啟用只有圖示 ID、螢幕配置及停用後預期位置相符才重新套用，避免覆蓋使用者在停用期間移動的位置。便籤和舊清單仍使用原 state.json。

分類框保留固定尺寸及邏輯成員順序，超出內容由垂直捲軸與滾輪切換可見列。左右各預留25px，捲軸包含於右側25px內，不另扣內容寬；高DPI捲軸寬亦限制於此範圍。off-viewport 圖示僅以同一個 Desktop ListView 的 in-process IShellFolderView.RemoveObject 暫離檢視，檔案不搬移、不停放至螢幕外。cmd5 在 durable PREPARE 後批次 Add／定位／Remove 並核對 fresh PIDL 索引。核心先把所有暫離項目 Add 回最後已驗證位置，才允許卸載收據及 Guardian 還原原始位置。全域鎖定只限制框架位置、尺寸；捲動與圖示進出仍可操作。

ABI4 的 Header 為192 bytes、mapping為75968 bytes。原生 C/C++ 有修改時須先重建 DLL（包含 core_visibility.cpp 與 uuid library），再執行 build-host.ps1；不可僅重建 managed host 後宣稱 DLL 已更新。

自動分類先由純 planner 規劃檔案類型、容量與不重疊的工作區，保護既有分類及圖示格，略過系統圖示、不可定位與螢幕外原點。一次日誌 PREPARE 與原生批次提交所有新位置；auto-transaction.json 在完成持久化前保留舊 layout，結果不明轉交原有停止／Guardian 路徑，不猜測重送。每框 color 以 #RRGGBB 保存，再轉 COLORREF 給 renderer。

便籤使用 .NET Framework WPF 的逐像素透明視窗與真 TextBox，只對背景 brush 乘 alpha，文字維持 alpha255；大頭針在桌面 child 與 TOPMOST popup 間切換時重建原生視窗，保留同一個 TextBox、內容、選取及復原紀錄，不搶焦點。

跨頁邏輯多選拖出、框重疊完整遮蔽、混合 DPI 尚未支援。原生 Shell 拖曳 payload 仍以目前實際可見選取集合為準。沒有新增 OS 登入自動啟動註冊。

ABI4 收據區分完全未突變的 preflight 拒絕與可能已突變；只有前者可重新擷取來源並重試，其他仍走停止還原。

捲動 PREPARE 保留原始位置及最後已確認位置；確定未突變時恢復前一份日誌，成功時讀回原生核心確認的隱藏項目座標。停止先驗證核心卸載與圖示存在，再核對日誌；使用者另開自動排列或格線時保留當下排列，不反覆強制設定被 Shell 拒絕的位置。
