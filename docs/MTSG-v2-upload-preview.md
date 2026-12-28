# MS-SFTP — MTSG v2 分片上傳協定

本功能於 MS-SFTP 1.9.0.0 整合；使用方法見 [MTSG 1.9](MTSG-1.9.md)。需要配合支援 v2 upload API 的 MTSG 開發版服務端；舊版服務端回傳能力探測 HTTP 404 時繼續使用 v1，不會因為網路、憑證、認證錯誤或其他 HTTP 狀態而降級。

- MTSG 簡單碼與手動指紋 + Data Token 登入維持原樣；配對走 HTTPS/TCP，資料一律 HTTP/3。
- 連線時探測上傳能力，Log 顯示可用版本及上傳上限。上傳前重新探測；read-only 拒絕傳輸。
- v2 單檔上傳採用 64-bit 大小及偏移，依伺服端宣告上限，客戶端最多 32 GiB。預設分片 8 MiB，限制在伺服端協商的範圍內；最多 8 Worker，每個 Worker 一塊記憶體緩衝（通常總計 64 MiB，最壞 128 MiB）。
- 須符合本機 TransferBudget。固定來源句柄、先算整檔 SHA-256、每片 SHA-256，服務端重新驗證並提交；不受 UI SHA-256 Disabled 選項影響。
- 區塊傳輸未確認時查詢同一 session，僅在仍開啟時嘗試一次相同內容，伺服端必須回傳相同分片摘要。明確的 HTTP 拒絕、摘要不符或協定不符不會重試。
- commit 回應不明先查詢 session receipt；只有完整且同一 session、檔名、大小和 SHA-256 的 committed receipt 才算成功，禁止盲目重送 commit。若不能確認，保留來源和遠端結果。
- commit 前取消或失敗時盡力 DELETE 本次 session，不清理未知或已提交的目標。服務端逾時負責回收孤立 session。客戶端不自動刪除來源。
- 原生 QUIC 使用既有 HttpClient；Go Helper 仍為每個 request 獨立程序，已增加嚴格 v2 route allowlist；POST 只在兩個既有配對路徑使用 TCP。
- 保留已存在的 Go Helper v1 Range 請求、Content-Range 嚴格驗證及 --mtsg-live 測試。v2 下載見 MTSG-v2-download-preview.md。舊服務端仍限定 v1 1 GiB。Relay v2、持久續傳、多路徑、跨程式連線重用待後續。
- 發布前仍需完成 Windows x64/x86/arm64、原生 QUIC 與新版 Go Helper 的建置及回歸驗證。

## 測試

```powershell
./tests/Run-SecurityTests.ps1
Push-Location tools/mtsg-quic
go test ./...
Pop-Location
```

實機測試需包含 MTSG1 配對、v1 fallback、0 B、最後一片不足 8 MiB、真實 >1 GiB / 4 GiB 檔案、異序 Worker、取消、提交回應丟失及服務端摘要不符。使用新的檔名測試，不覆寫現有資料。
