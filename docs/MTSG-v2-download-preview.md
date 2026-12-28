# MS-SFTP 1.9：MTSG v2 分片下載

本功能於 MS-SFTP 1.9.0.0 整合；須配合宣告 chunkedDownload=true 的 MTSG v2 服務端。使用方法見 [MTSG 1.9](MTSG-1.9.md)。

- 大檔上／下載各最高 32 GiB（由 negotiated capability 及 TransferBudget 共同限制）。
- 獨立下載 Worker 設定，預設 8 MiB 區塊、最高 8 Worker；v1 Range 留在 helper，舊服務端仍單流、1 GiB。
- 服務端預先計算完整 SHA-256，綁定來源句柄、大小與修改時間；下載透過固定 session 讀取每片、精確長度與 SHA-256；提交前查詢同一 receipt。
- 本機先 reserve 預算、以安全句柄預配置暫存、並行拉取、固定偏移寫入。強制整檔比對 SHA-256（無需二次網路回讀），即使 UI Disabled 也不可略過。MOTW 與原有原子不覆寫提交不變。
- 暫時性傳輸錯誤查詢同一 session 後最多重試一次。明確 HTTP 拒絕、修改來源、摘要不符不得重新開 session 混合資料。失敗刪除已知未提交暫存（安全句柄）；提交結果不確定則保留。釋放服務端 session 不會刪除遠端原始檔案。
- 舊版 v1／只支援 v2 upload 的服務端維持原本下載流程。不會因 TLS、認證或網路錯誤而降級。
- 尚無重啟續傳、Relay v2、多路徑、Go Helper 持久 H3 連線。伺服端 source handle 不是 filesystem snapshot；最終摘要驗證為必要提交條件。
- 此版需重新編譯新版 Go Helper。專案擁有者已回報實機互通正常；發行仍須以 CI 各架構建置及新增 C#／Go 回歸結果為準。

驗收：go test ./...（MTSG server 與 tools/mtsg-quic）、./tests/Run-SecurityTests.ps1，另測 0 B、奇數長度分片、>1 GiB、4 GiB、取消、來源修改、錯誤摘要、目的同名、MOTW、舊 v1 fallback 及雙向 SHA-256。
