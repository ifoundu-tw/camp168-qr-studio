# 自動分類與分類框顏色契約

Helper 2.0.0.3，core ABI2及native DLL不變。本次沒有連線或修改真實桌面；2507項離線檢查通過，實機驗證由root執行。

## IPC與產品adapter

- `NativeDesktopSession.Auto()`送出`action:"auto"`，一次性操作，沒有常駐監控。
- `SetColor("native:ID", "#rrggbb")`送出`action:"color",groupId:ID,color:"#rrggbb"`。
- status.groups及NativeDesktopSnapshot.Groups暴露每框color；舊設定沒有color時使用`#253b63`。改名只改title。
- status與response含notice中文摘要；保留到下一個服務命令。摘要列出已分類／新增框／容量不足留原位／既有分類保留／略過系統或不可定位數量。
- 色碼只接受6位RGB，正規化小寫；轉換為core的COLORREF `0x00BBGGRR`，不是直接把RGB整數當COLORREF。

## 純規劃

AutoClassifier只接純資料。`Build`沒有Shell呼叫、檔案操作或UI。程式捷徑→資料夾→圖片→文件→影片→音樂→其他，依flag／副檔名分類，包含HEIC、WEBP、AI、PSD。

已歸框成員，以及anchor落在既有框內的圖示，均保留。系統namespace、無座標或原位置不在任何完整螢幕內的圖示不移動；最後一種由服務adapter排除，避免現有日誌無法還原離屏原點。

依monitor工作區、原框、原圖示格以及新框占用範圍配置非重疊rect。原圖示格也視為障礙，避免新框吸收這次未移動的圖示。每格需放得下完整cell；標題高度依native視窗DPI。最多32框、2048項，不提供溢出捲動。容量不足只建立放得下的框／圖示，剩餘原位不動。

## 提交與復原

1. 重新capture並保護既有成員；完整規劃後，存目前layout及其durable `auto-transaction.json`舊版副本。
2. BeginDrag取得PIDL集合；核對規劃與當前整套圖示／螢幕／座標原點／索引一致。
3. 可逆地發布新框ID及原圖示位置，等待native ACK。
4. CachedDrag先durable PREPARE，再以單次native exact batch跨新框移動所有選中圖示。共用ApplyNativeBatch只需首新框作anchor；core不限制所有targets屬於同一框。
5. 核對actual位置及每個新框成員，保存layout並刪交易副本，才回成功。

已知失敗只還原這次選中的、目前仍位於此次目標點的圖示。使用者另移位置不覆蓋，會記外部調整。rollback仍使用durable日誌與native batch；回復原框模型及舊layout後才清交易副本。

不明native完成或rollback未完成時，保留PREPARE及交易副本，沿既有Fail→native-stop/module gate→guardian還原。下次啟動先確認舊run恢復完成，再由交易副本還原舊layout；權限或資料錯誤阻止再次附掛，避免套用半完成的新layout。沒有藉分類搬移實體檔案。

## 離線驗證

AutoClassifierTests.cs使用獨立Main，編譯時明確`/main:AutoClassifierTests`。不建構ProbeHost、不連Shell。涵蓋分類大小寫、完整cell容量、負座標／多monitor、DPI標題、無空間／部分容量、32框及2048項、保留手動／系統圖示、輸入不變、顏色正規化／COLORREF與舊設定JSON相容性。測試檔不納入production build。
