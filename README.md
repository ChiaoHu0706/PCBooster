# PCBooster 電腦清理與效能工具

清理垃圾檔案、調整 CPU／GPU 設定、管理開機啟動程式的圖形介面工具。免安裝，可以放在隨身碟帶著走。

Windows 和 Ubuntu 的清理位置與效能設定完全不同，所以分成兩個版本，頁面和分類方式一致，版號共用。

| 版本 | 檔案 | 適用系統 |
|---|---|---|
| Windows | `dist/PCBooster.exe` | Windows 10／11（64 位元） |
| Ubuntu | `ubuntu/pcbooster.py` | Ubuntu 桌面版 22.04／24.04（GNOME） |

## 執行方式

### Windows

直接開啟 `PCBooster.exe`。只需要這一個檔案，不必安裝，平常也不需要系統管理員權限。

開啟後右下角工作列會出現 PCBooster 圖示，兩根柱子分別是 CPU（藍）和 GPU（橘）使用率。左鍵點圖示會彈出使用量卡片，可從卡片開啟主視窗。**按視窗的關閉鈕只是縮到工作列，程式仍在執行**；要完全結束，請在圖示上按右鍵，選「結束 PCBooster」。

**開不起來時：** 這個程式沒有數位簽章，Windows 可能會擋下來。

- 出現「Windows 已保護您的電腦」（SmartScreen）：確認檔案來源是你自己後，按「其他資訊」再按「仍要執行」。
- 被「智慧型應用程式控制」（Smart App Control）擋下：這項防護沒有單一程式的例外清單。長期做法是用公司或個人的程式碼簽章憑證簽署 EXE，不建議為此關閉防護。

### Ubuntu

```bash
python3 pcbooster.py
```

使用 Ubuntu 桌面版內建的 Python 3 和 GTK 3。如果出現缺少元件的訊息，執行：

```bash
sudo apt install python3-gi gir1.2-gtk-3.0
```

總覽的折線圖需要 `python3-gi-cairo`（Ubuntu 24.04 沒有預先安裝）。沒有這個套件也能使用，只是改用長條顯示。

想從應用程式選單開啟，執行一次：

```bash
python3 pcbooster.py --install-shortcut
```

捷徑指向目前的檔案位置，檔案搬家後要重新執行。要移除捷徑，刪除 `~/.local/share/applications/local.pcbooster.App.desktop`。

請不要用 `sudo` 執行。需要權限時，程式會自己詢問密碼。

## 使用方法

| 頁面 | 可以做什麼 |
|---|---|
| 總覽 | 即時顯示 CPU、GPU、記憶體、磁碟狀況，列出可以改善的地方 |
| 垃圾清理 | 依類別勾選要清理的內容，先掃描、再確認、才刪除 |
| 效能調整 | 套用或還原 CPU／GPU 相關設定 |
| 開機啟動 | 停用或重新啟用自動啟動的程式 |
| 執行中程式 | 查看各程式的 CPU 與記憶體用量，結束不需要的程式 |
| 檔案分析 | 找出大型檔案與內容完全相同的重複檔案 |
| 軟體移除 | 移除用不到的軟體 |
| 硬體資訊 | 查看並複製硬體規格 |
| 系統維護 | 呼叫系統內建工具，做深度清理、修復與檢查 |

### 清理

1. 到「垃圾清理」按「掃描」。這一步不會刪除任何檔案。
2. 勾選要清理的類別或個別項目。
3. 按「清理勾選項目」，確認清單後才會刪除。

| 類別 | 內容 | 預設 |
|---|---|---|
| 系統暫存與錯誤報告 | 暫存檔、當機報告（Ubuntu 另有縮圖快取） | 勾選 |
| Windows 更新（僅 Windows） | 已下載的更新安裝檔，需要系統管理員授權 | 不勾選 |
| 瀏覽器 | Chrome、Edge、Brave、Firefox 的快取（Ubuntu 另有 Chromium） | 勾選 |
| 通訊軟體 | Discord、Slack 的快取 | 勾選 |
| 顯示卡快取 | 著色器快取 | 不勾選 |
| 開發工具 | npm、pip 等下載快取 | 不勾選 |
| 資源回收筒 | 回收筒內容 | 不勾選 |

瀏覽器只清快取，不會動到書籤、密碼、登入狀態和瀏覽紀錄。瀏覽器或通訊軟體執行中時，該項目會停用，完全結束後再重新掃描即可。有些程式關閉視窗後仍在背景執行（例如 Edge、Discord），請從系統匣結束，或到「執行中程式」結束它。

**Windows 更新下載暫存**清的是 `C:\Windows\SoftwareDistribution\Download`，步驟如下：

1. 要求一次系統管理員授權。
2. 停止更新相關服務：更新排程（UsoSvc）、Windows Update（wuauserv）、背景傳輸（BITS）、傳遞最佳化（DoSvc）。
3. 確認四個服務都停了，才清空資料夾。只要有一個停不下來，就完全不刪除，並顯示是哪一個。
4. 恢復原本在執行的服務。清理不會改變自動更新的設定，要關閉請到「效能調整」。

更新紀錄（`DataStore`）不會刪除。還沒安裝的更新之後要重新下載。正在安裝更新，或有更新在等待重新開機時，這一項會停用。

Ubuntu 版只清空主資料夾的回收筒。隨身碟和其他磁碟有各自的回收筒，請在「檔案」裡清空。

### 效能調整

| 設定 | Windows | Ubuntu |
|---|---|---|
| 高效能電源計畫／模式 | 有 | 有 |
| 遊戲模式 | 有 | |
| 關閉 Xbox 遊戲列錄影 | 有 | |
| 視窗化遊戲最佳化 | Windows 11 | |
| 硬體加速 GPU 排程 | 有（需授權、重新開機） | |
| NVIDIA 最高效能模式 | | X11 工作階段 |
| 固定使用 NVIDIA 顯示卡 | | 雙顯示卡筆電（需授權、重新開機） |
| 關閉 Windows 自動更新（改為只通知） | 有（需授權；家用版不支援） | |
| 關閉透明效果 | 有 | |
| 關閉動畫 | 有 | 有 |

套用前會先記下原本的值，還原就會恢復。Windows 版用開關操作：打開就套用，關掉就還原。

「關閉 Windows 自動更新」不會停用更新服務，只是有更新時先通知你。請記得定期手動安裝，尤其是安全性更新。電腦不支援的項目會標示原因，不能套用。

## 外觀

| | Windows | Ubuntu |
|---|---|---|
| 風格 | iOS 風格：淺灰底、白色圓角卡片、膠囊按鈕、開關、彩色選單圖示 | Apple／macOS 風格 |
| 深色模式、高對比 | 不支援，固定淺色 | 跟隨系統設定 |

## 安全設計

- **暫存檔以最上層的檔案或資料夾為單位判斷**：預設超過 7 天沒有更動才清理。資料夾裡只要有一個近期更動過或使用中的檔案，就整個保留。
- **不跟隨連結**：遇到符號連結或掛接點一律略過，不會刪到資料夾以外的檔案。
- **刪除前重新掃描**：不使用畫面上可能過期的結果，刪不掉的檔案會略過並寫進清理紀錄。
- **大型檔案和重複檔案只移到資源回收筒**。重複檔案每組至少保留一份，移動前會再確認保留的那一份還在。
- **找重複檔案時會略過由程式管理的資料夾**：Windows 的 AppData、Program Files 等，Ubuntu 的 snap 和暫存資料夾，以及名稱以「.」開頭的資料夾。這些檔案內容相同，但各有用途。
- **系統層級的動作交給系統內建工具**，需要權限時逐次詢問，程式本身不以系統管理員身分執行。

### 資料存放位置

| 內容 | Windows | Ubuntu |
|---|---|---|
| 還原紀錄 | `%LOCALAPPDATA%\PCBooster\backup.json` | `~/.local/state/pcbooster/backup.json` |
| 清理紀錄 | `%LOCALAPPDATA%\PCBooster\logs` | `~/.local/state/pcbooster/logs` |

還原紀錄只對這台電腦有意義，所以存在電腦裡，不會跟著隨身碟走。**按過「套用」之後，還原前請不要刪除這個資料夾。**

## 效果說明

- **清理檔案不會直接提高 CPU 或 GPU 的運算速度**，作用是釋放磁碟空間。系統磁碟快滿時，清理後系統會比較順。
- 對 CPU／GPU 比較有感的，是電源計畫、關閉背景程式、處理過熱降速，以及更新顯示卡驅動程式。
- 沒有放「記憶體加速」和「登錄檔清理」：前者會迫使程式重新載入資料，常常更慢；後者幾乎沒有效果，出錯時卻可能讓系統故障。
- 程式不會超頻，也不會更動電壓。

## 目前的測試狀況

| 項目 | 狀況 |
|---|---|
| Windows 版 | 在 Windows 11 上，136 項自動測試全部通過。「各程式 CPU 加總與總使用率相符」這項偶爾會失敗（取樣期間很快結束的程式不在清單裡），重跑即可 |
| `PCBooster.exe` | 在開發用的電腦上啟動過，按關閉鈕後留在工作列。工作列圖示、卡片和右鍵選單沒有實際點按過 |
| 關閉 Windows 自動更新 | 只跑過判斷邏輯的測試。貢獻者表示實際套用與還原過一次 |
| Windows 更新下載暫存 | 停止、確認、刪除、恢復的流程，用假的服務和資料夾測過；真正的資料夾只掃描過。還沒有取得授權實際清理過 |
| Windows 版的其他變更 | 套用效能設定、變更開機啟動項目、清空回收筒、把檔案移到回收筒、結束程式、移除軟體、開啟系統維護工具，都還沒有實際操作過 |
| Windows 10 | 外觀沒有看過 |
| Ubuntu 版 | 介面只做過程式碼檢查，還沒有執行過，自動測試也沒有跑 |

第一次使用時，建議先只掃描，看過結果再清理；效能設定一次套用一項。

## 開發

### 編譯 Windows 版

使用 Windows 內建的 .NET Framework 編譯器，不需要安裝開發工具：

```powershell
powershell -ExecutionPolicy RemoteSigned -File windows\build.ps1
```

加上 `-Test` 會另外編譯並執行測試，各頁面的截圖存在 `%TEMP%\PCBoosterTest`。測試程式同樣沒有簽章，在開啟智慧型應用程式控制的電腦上可能無法執行。

### 測試 Ubuntu 版

```bash
python3 -m unittest discover -s ubuntu/tests
```

在 Ubuntu 上檢查外觀時，可以用環境變數指定佈景主題：

```bash
GTK_THEME=Adwaita:dark python3 ubuntu/pcbooster.py
GTK_THEME=HighContrast python3 ubuntu/pcbooster.py
```

終端機出現「部分樣式沒有載入」，表示有 GTK 不接受的樣式。

### 調整外觀

- Windows：顏色和樣式直接寫在 `windows/src/MainWindow.xaml`、`TrayFlyout.xaml` 和 `App.cs`
- Ubuntu：集中在 `ubuntu/pcbooster.py` 的 `PALETTES` 和 `SHAPE`

### 檔案結構

```
VERSION                  版號（兩個版本共用）
RELEASE_NOTES.md         版本紀錄
docs/changes/            每個版本的 HTML 變更介紹
dist/PCBooster.exe       編譯好的 Windows 版
windows/src/             Windows 版原始碼（C#、WPF）
windows/src/Tray.cs      工作列圖示與使用量卡片
windows/src/UpdateCache.cs  Windows 更新下載暫存的清理
windows/tests/           Windows 版測試
ubuntu/pcbooster.py      Ubuntu 版（單一檔案）
ubuntu/tests/            Ubuntu 版測試
```

更新版號時，`VERSION` 和 `ubuntu/pcbooster.py` 裡的 `VERSION` 要一起改，Ubuntu 測試會檢查兩者是否一致。`windows/src/app.manifest` 裡的版號也要一起改（四段，例如 `1.3.0.0`），改完要重新編譯 `PCBooster.exe`。
