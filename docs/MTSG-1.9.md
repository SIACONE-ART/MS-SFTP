# MTSG — MS-SFTP 1.9

MTSG 是獨立服務端協定，並非 SFTP over QUIC。MS-SFTP 1.9.0.0 支援 MTSG v1 及 v2（直連 storage）；檔案傳輸強制 TLS 1.3 / HTTP/3，配對使用同一 HTTPS origin 的 TCP 連線。Windows 10 或原生 QUIC 不可用時使用同版本、同 CPU 架構的 Go Helper。

## 連線

1. 在 MTSG 啟動共享目錄的服務，確認 UDP 埠可達（簡單碼配對也需要 TCP 同埠）。
2. MS-SFTP 選擇 MTSG。簡單碼只能由支援配對的 MTSG 管理端產生，透過可信管道交付；管理端需核對及核准本次申請，核准挑戰有五分鐘期限。
3. 或手動輸入 HTTPS URL 的 Host、實際 Port、64 hex TLS SHA-256 Fingerprint 與 Data Token。請勿填 Admin Token。
4. 連線時探測能力及列出檔案；Log 顯示原生／Go QUIC 後端、上傳與下載可用版本及大小上限。

## 傳輸

使用「本機／遠端」或原有上下載按鈕。v2 上下載各最高 32 GiB，仍受伺服端宣告及本機磁碟／TransferBudget 限制。於進階設定分別調整上傳與下載 Worker（最高 8）；通常為 8 MiB 固定分片。舊 v1 服務端或只支援 v2 上傳的服務端，對不支援 v2 的方向維持單流 1 GiB，不因 TLS、認證、網路錯誤降級。

分片及整檔 SHA-256 強制驗證；下載取得服務端初始整檔摘要，無須整檔二次網路回讀。提交前重新確認來源身份，Windows 保留 MOTW 與無覆寫提交；上傳由服務端無覆寫方式提交。失敗或取消不會自動刪除來源。短暫錯誤在同一工作階段內最多重試一次；提交結果不明時要先檢查，不盲目重送。

- [v2 分片上傳](MTSG-v2-upload-preview.md)
- [v2 分片下載](MTSG-v2-download-preview.md)

## 目前限制

MTSG v2 僅支援直連 storage、單層可攜式檔名、單檔工作階段。不支援資料夾、覆寫、遠端 rename/delete、跨重啟續傳、v2 relay 或多路徑。Go Helper 仍以每個 request 獨立程序執行。MTSG 不使用 Proxy 或輔助 SFTP 端點，不修改 OS 網路設定。

MTSG Server 的發布版本及部署由服務端專案獨立管理。客戶端應根據實際能力探測而非服務端版本號判斷。
